import AppKit
import CoreServices
import DepotCore
import SwiftUI

/// Tells us when anything inside a folder changes.
final class FolderWatcher {
    private var stream: FSEventStreamRef?
    private let onChange: () -> Void
    init(_ path: String, onChange: @escaping () -> Void) {
        self.onChange = onChange
        var ctx = FSEventStreamContext()
        ctx.info = Unmanaged.passUnretained(self).toOpaque()
        stream = FSEventStreamCreate(nil, { _, info, _, _, _, _ in
            Unmanaged<FolderWatcher>.fromOpaque(info!).takeUnretainedValue().onChange()
        }, &ctx, [path] as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow), 1.5,
           FSEventStreamCreateFlags(kFSEventStreamCreateFlagNone))
        if let stream { FSEventStreamSetDispatchQueue(stream, .main); FSEventStreamStart(stream) }
    }
    deinit { if let stream { FSEventStreamStop(stream); FSEventStreamInvalidate(stream); FSEventStreamRelease(stream) } }
}

final class StopFlag: @unchecked Sendable {
    private let lock = NSLock(); private var v = false
    var isSet: Bool { lock.lock(); defer { lock.unlock() }; return v }
    func set() { lock.lock(); v = true; lock.unlock() }
}

/// Lets progress through about 15 times a second.
final class Gate: @unchecked Sendable {
    private let lock = NSLock(); private var last = Date.distantPast
    func open() -> Bool { lock.lock(); defer { lock.unlock() }; guard Date().timeIntervalSince(last) > 0.07 else { return false }; last = Date(); return true }
}

/// The note for the next submit, while it is being typed.
@MainActor final class Draft: ObservableObject { @Published var text = "" }

@MainActor final class ProjectState: ObservableObject, Identifiable {
    @Published var project: Project
    @Published var changes: [Change] = []
    @Published var manifest = Manifest()
    @Published var excluded: Set<String> = []
    /// Kept apart from the rest, so typing redraws only the note box and not every list of files.
    let draft = Draft()
    var note: String { get { draft.text } set { draft.text = newValue } }
    @Published var problem: String?
    @Published var scanning = false
    @Published var scanned = false
    @Published var progress: SubmitProgress?
    @Published var submitting = false
    @Published var banner: Banner?
    struct Banner: Equatable { var text: String; var detail: [String] = []; var isError = false; var busy = false }

    nonisolated let id: UUID
    private let cache = HashCache()
    private var watcher: FolderWatcher?
    private var rescan = false
    @Published private(set) var awayPaths: Set<String> = []
    @Published private(set) var markedPaths: Set<String> = []
    /// Files waiting for a yes before their local copies go to the Trash.
    @Published var removing: [String] = []
    /// The user wants to decide about missing files one by one.
    @Published var missingIsFine = false
    /// What is running now: Uploading, Copying, Downloading or Checking.
    @Published private(set) var verb = ""
    private let away: AwayList, marks: AwayList, seen: SeenList
    /// Submitted by another computer and never on this Mac.
    @Published private(set) var fresh: [String] = []
    /// Still here, but deleted by another computer.
    @Published private(set) var gone: [Change] = []
    /// Moved by another computer, and still in the old place here.
    @Published private(set) var moving: [Change] = []
    /// Who has which file checked out.
    @Published private(set) var holders: [String: Holder] = [:]
    @Published private(set) var checking = false
    /// Files waiting for a yes before they are taken over from another computer.
    @Published var taking: [String] = []
    /// Keep files checked out after submitting them.
    @Published var keepOut = false
    /// The ticks to go back to, when the submit menu was opened for a few chosen files.
    private var ticksBefore: Set<String>?
    /// Older versions that were already unticked once, so a submit doesn't put them back by accident.
    private var held: Set<String> = []
    private var pictured: Set<String> = []
    private var stop = StopFlag()
    private var task: Task<Void, Never>?
    private var engine: DriveEngine?
    private var lastSync = Date.distantPast
    private let account: DriveAccount, folder: URL
    var persist: () -> Void = {}

    init(_ p: Project, account: DriveAccount, folder: URL) {
        project = p; id = p.id; self.account = account; self.folder = folder
        away = AwayList(folder.appendingPathComponent("away-\(p.id.uuidString).json")); awayPaths = away.paths
        marks = AwayList(folder.appendingPathComponent("marked-\(p.id.uuidString).json")); markedPaths = marks.paths
        seen = SeenList(folder.appendingPathComponent("seen-\(p.id.uuidString).json"))
        watch()
    }

    private var drive: DriveEngine {
        if let engine { return engine }
        let e = DriveEngine(project, api: account.api, stateFolder: folder, fleet: account.fleet, seen: seen); engine = e; return e
    }
    /// Call when the project's settings or the sign-in changed.
    func reset() { engine = nil; holders = [:]; lastSync = .distantPast }
    var place: String { project.isDrive ? "Google Drive, Depot/\(project.name)" : (project.storeURL.path as NSString).abbreviatingWithTildeInPath }
    func canRestore(_ path: String, _ rev: Int) -> Bool {
        project.isDrive ? DriveEngine.driveID(path, rev: rev, in: manifest) != nil : Engine(project).location(of: path, rev: rev, in: manifest) != nil
    }

    /// What Submit sends: the files ticked in the submit menu.
    var chosen: [Change] { changes.filter { !excluded.contains($0.path) && !isTaken($0.from ?? $0.path) && !isTaken($0.path) } }
    enum Menu: Identifiable {
        case submit, revert(Set<String>)
        var id: String { if case .submit = self { "submit" } else { "revert" } }
    }
    @Published var menu: Menu?
    var pictures: URL { folder.appendingPathComponent("pictures/\(project.id.uuidString)") }
    /// Short name for where submits go.
    var store: String { project.isDrive ? "Drive" : "submit folder" }
    /// Every submitted file is gone from the Mac: more likely a new or cleared folder than a real delete.
    var looksEmpty: Bool {
        guard !missingIsFine, problem == nil else { return false }
        let live = manifest.files.filter { !$0.value.deleted && !awayPaths.contains($0.key) }.count
        let missing = changes.filter { $0.kind == .deleted && !$0.marked }.count
        // New files next to ones kept only in Drive are just new files.
        guard missing > 0 || awayPaths.isEmpty else { return false }
        return live > 0 && missing + fresh.count >= live
    }
    var storedFiles: [String] { manifest.files.filter { !$0.value.deleted }.map(\.key) }
    /// The project folder itself was removed, but the place it was in still exists.
    var canRemakeFolder: Bool {
        let u = URL(fileURLWithPath: project.source)
        return !FileManager.default.fileExists(atPath: u.path) && FileManager.default.fileExists(atPath: u.deletingLastPathComponent().path)
    }
    func remakeFolder() {
        do { try FileManager.default.createDirectory(atPath: project.source, withIntermediateDirectories: false); watch(); checkNow() }
        catch { banner = Banner(text: error.localizedDescription, isError: true) }
    }
    /// The submit folder is one that Google's own app uploads.
    var inDrive: Bool { project.destination.contains("/CloudStorage/GoogleDrive") }

    func watch() {
        watcher = FolderWatcher(project.source) { [weak self] in MainActor.assumeIsolated { self?.refresh() } }
    }

    func refresh() {
        if submitting { return }
        if scanning { rescan = true; return }
        scanning = true
        let cache = cache, hidden = away.paths, marked = marks.paths
        Task {
            let r: Result<Scan, Error>
            if project.isDrive {
                let e = drive
                do {
                    if account.status == .connected, Date().timeIntervalSince(lastSync) > 50 {
                        // Being offline or signed out is fine here: the last known history is used.
                        do { try await e.sync(); lastSync = Date() } catch let d as DriveError { account.note(d) }
                        await account.look()
                    }
                    let h = await account.fleet.holders(project.name); if h != holders { holders = h }
                    r = .success(try await e.changes(cache: cache, away: hidden, marked: marked))
                } catch { account.note(error); r = .failure(error) }
            } else {
                let engine = Engine(project, seen: seen)
                r = await Task.detached { Result { try engine.changes(cache: cache, away: hidden, marked: marked) } }.value
            }
            scanning = false
            if !submitting {
                switch r {
                case .success(let v):
                    changes = v.changes; manifest = v.manifest; fresh = v.fresh; gone = v.gone; moving = v.moving; problem = nil; scanned = true
                    // Files that came back some other way are no longer "in Drive only".
                    let back = away.paths.filter { FileManager.default.fileExists(atPath: project.source + "/" + $0) }
                    let live = { (p: String) in v.manifest.files[p].map { !$0.deleted } ?? false }
                    try? away.insert(v.manifest.follow(away.paths))   // still only in Drive, in its new place
                    try? away.remove(back + away.paths.filter { !live($0) }); awayPaths = away.paths
                    try? marks.remove(marks.paths.filter { !live($0) }); markedPaths = marks.paths
                    let wait = Set(v.changes.filter { $0.behind || $0.clash }.map(\.path))
                    excluded.formUnion(wait.subtracting(held)); held = wait
                    excluded.formIntersection(v.changes.map(\.path))
                    savePictures()
                case .failure(let e): changes = []; fresh = []; gone = []; moving = []; problem = e.localizedDescription
                }
            }
            if rescan { rescan = false; refresh() }
        }
    }

    func submit() {
        let files = chosen, text = note.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !files.isEmpty, !submitting else { return }
        submitting = true; banner = nil; stop = StopFlag(); verb = files.allSatisfy { $0.from != nil } ? "Moving" : files.contains { $0.from != nil } ? "Submitting" : project.isDrive ? "Uploading" : "Copying"
        let engine = Engine(project, seen: seen), stop = stop, drive = project.isDrive ? drive : nil, keepOut = keepOut, by = Hub.shared.computer
        let awake = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled], reason: "Submitting files")
        task = Task {
            let gate = Gate()
            let r: Result<SubmitOutcome, Error>
            if let drive {
                do {
                    r = .success(try await drive.submit(files, note: text, keepOut: keepOut, progress: { [weak self] p in
                        guard gate.open() else { return }
                        Task { @MainActor in if self?.submitting == true { self?.progress = p } }
                    }))
                } catch { account.note(error); r = .failure(error is CancellationError ? DepotError.cancelled : error) }
                account.check()
            } else { r = await Task.detached {
                Result {
                    try engine.submit(files, note: text, by: by, progress: { [weak self] p in
                        guard gate.open() else { return }
                        Task { @MainActor in if self?.submitting == true { self?.progress = p } }
                    }, isCancelled: { stop.isSet })
                }
            }.value }
            ProcessInfo.processInfo.endActivity(awake)
            submitting = false; progress = nil; task = nil; missingIsFine = false
            switch r {
            case .failure(let e): banner = Banner(text: e.localizedDescription, isError: true)
            case .success(let o):
                if let s = o.submit {
                    if !project.hasSubmitted {
                        project.hasSubmitted = true
                        if project.isDrive { project.driveAccount = account.email }
                        self.engine = nil; persist()
                    }
                    if o.failures.isEmpty && !o.cancelled { note = "" }
                    let n = s.files.count == 1 ? "1 file" : "\(s.files.count) files"
                    if o.failures.isEmpty && !o.cancelled {
                        banner = Banner(text: "Submit #\(s.number) done, \(n)." + (files.allSatisfy { $0.from != nil } ? " Nothing had to be uploaded." : project.isDrive ? " Uploaded and checked." : inDrive ? " Google Drive is uploading in the background." : ""))
                    } else {
                        banner = Banner(text: (o.cancelled ? "Stopped. " : "") + "\(n) submitted. The rest are still listed below.",
                                        detail: o.failures.map { "\($0.path): \($0.message)" }, isError: !o.failures.isEmpty)
                    }
                } else if o.cancelled { banner = Banner(text: "Stopped. Nothing was submitted.")
                } else if !o.failures.isEmpty {
                    banner = Banner(text: "Nothing was submitted.", detail: o.failures.map { "\($0.path): \($0.message)" }, isError: true)
                }
            }
            refresh()
        }
    }

    /// Keeps a small picture of each submitted version, so an edited file can be compared with it later.
    private func savePictures() {
        let changed = Set(changes.map(\.path) + fresh + moving.map(\.path)), folder = pictures, source = project.source
        let list = manifest.files.filter { !$0.value.deleted && !changed.contains($0.key) && !awayPaths.contains($0.key) && Pictures.isVisual($0.key) && !pictured.contains("\($0.key)|\($0.value.rev)") }
            .prefix(200).map { SubmittedFile(path: $0.key, kind: .updated, rev: $0.value.rev, size: $0.value.size) }
            .filter { pictured.insert("\($0.path)|\($0.rev)"); return !FileManager.default.fileExists(atPath: Pictures.saved(folder, $0.path, $0.rev).path) }
        if !list.isEmpty { Task.detached(priority: .utility) { await Pictures.save(list, source: source, to: folder) } }
    }

    // MARK: Get Latest, Remove from Workspace, Mark for Delete

    func get(_ paths: [String]) {
        run("Downloading", paths) { [away] drive, engine, show in
            if let drive { return try await drive.get(paths, away: away, progress: show) }
            return try await Task.detached { try await engine.get(paths, away: away, progress: show) }.value
        } done: { "Latest version of \(fileCount($0)) is on your Mac." }
    }
    func keepOnlyStored(_ paths: [String]) {
        let store = store
        run("Checking", paths) { [away] drive, engine, show in
            if let drive { return try await drive.keepOnlyInDrive(paths, away: away, progress: show) }
            return try await Task.detached { try engine.keepOnlyStored(paths, away: away, progress: show) }.value
        } done: { "\(fileCount($0)) removed from this Mac and kept in \(store). Empty the Trash to free the space." }
    }
    func canBringBack(_ path: String) -> Bool { manifest.files[path]?.canBringBack == true }
    /// Undoes a submitted delete, in the submit location and on this Mac.
    func bringBack(_ paths: [String]) {
        let store = store
        run("Bringing back", paths) { [away] drive, engine, show in
            if let drive { return try await drive.bringBack(paths, away: away, progress: show) }
            return try await Task.detached { try await engine.bringBack(paths, away: away, progress: show) }.value
        } done: { "\(fileCount($0)) brought back to \(store) and your Mac." }
    }
    /// Puts files back to their last submitted version. Edited files go to the Trash.
    func revert(_ paths: [String]) {
        guard !submitting else { return }
        do { try marks.remove(paths); markedPaths = marks.paths } catch { banner = Banner(text: error.localizedDescription, isError: true); return }
        let moves = changes.filter { $0.from != nil && paths.contains($0.path) }, rest = paths.filter { p in !moves.contains { $0.path == p } }
        run("Reverting", paths) { [away] drive, engine, show in
            let back = await Task.detached { engine.moveBack(moves) }.value
            guard !rest.isEmpty else { return back }
            var out = drive != nil ? try await drive!.get(rest, away: away, replace: true, progress: show)
                : try await Task.detached { try await engine.get(rest, away: away, replace: true, progress: show) }.value
            out.done += back.done; out.failures += back.failures; return out
        } done: { rest.isEmpty ? "\(fileCount($0)) back in the old place." : "\(fileCount($0)) back to the last submitted version." }
    }
    /// Nothing is deleted until the next submit.
    func mark(_ paths: [String]) {
        do { try marks.insert(paths); excluded.subtract(paths); markedPaths = marks.paths; refresh() }
        catch { banner = Banner(text: error.localizedDescription, isError: true) }
    }
    /// Files already missing need no confirming: there is no local copy to remove.
    func removeFromWorkspace(_ rows: [FileRow]) {
        let missing = rows.filter { $0.state == .missing || $0.state == .new }.map(\.path)
        if !missing.isEmpty { markStoredOnly(missing) }
        removing = rows.filter { $0.state == .same }.map(\.path)
    }
    /// For files already missing from the Mac: stop treating them as deleted.
    func markStoredOnly(_ paths: [String]) {
        do { try away.insert(paths); awayPaths = away.paths; refresh() } catch { banner = Banner(text: error.localizedDescription, isError: true) }
    }
    private func run(_ verb: String, _ paths: [String],
                     _ work: @escaping (DriveEngine?, Engine, @escaping @Sendable (SubmitProgress) -> Void) async throws -> TransferOutcome,
                     done: @escaping (Int) -> String) {
        guard !paths.isEmpty, !submitting else { return }
        submitting = true; banner = nil; self.verb = verb
        let engine = Engine(project, seen: seen), drive = project.isDrive ? drive : nil, gate = Gate()
        let awake = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled], reason: verb)
        task = Task {
            do {
                let o = try await work(drive, engine) { [weak self] p in
                    guard gate.open() else { return }
                    Task { @MainActor in if self?.submitting == true { self?.progress = p } }
                }
                let text = o.done.isEmpty ? (o.cancelled ? "Stopped." : "Nothing was changed.") : (o.cancelled ? "Stopped. " : "") + done(o.done.count)
                banner = Banner(text: text, detail: o.failures.map { "\($0.path): \($0.message)" }, isError: !o.failures.isEmpty)
            } catch { account.note(error); banner = Banner(text: error is CancellationError ? "Stopped." : error.localizedDescription, isError: !(error is CancellationError)) }
            ProcessInfo.processInfo.endActivity(awake)
            awayPaths = away.paths; submitting = false; progress = nil; task = nil
            refresh()
        }
    }

    // MARK: Other computers

    func isTaken(_ path: String) -> Bool { holders[path]?.mine == false }
    /// "Office PC", when all of these came from one computer.
    func source(of paths: [String]) -> String? {
        var left = Set(paths), names: Set<String?> = []
        for s in manifest.submits.reversed() where !left.isEmpty {
            let hit = s.files.filter { left.contains($0.path) }
            if !hit.isEmpty { names.insert(s.by); left.subtract(hit.map(\.path)) }
        }
        return names.count == 1 ? names.first! : nil
    }
    func checkOut(_ paths: [String], takeOver: Bool = false) {
        fleet(takeOver ? "Taking over \(fileCount(paths.count))…" : "Checking out \(fileCount(paths.count))…", paths) { fleet, name in
            let no = try await fleet.checkOut(paths, in: name, takeOver: takeOver)
            guard let first = no.values.first else { return nil }
            return no.count == 1 ? "\(first) already has “\((no.keys.first! as NSString).lastPathComponent)” checked out." : "\(fileCount(no.count)) are already checked out on another computer."
        }
    }
    func undoCheckOut(_ paths: [String]) { fleet("Undoing check out…", paths) { try await $0.undoCheckOut(paths, in: $1); return nil } }
    private func fleet(_ text: String, _ paths: [String], _ work: @escaping (Fleet, String) async throws -> String?) {
        guard project.isDrive, !paths.isEmpty, !checking else { return }
        let f = account.fleet, name = project.name
        checking = true; banner = Banner(text: text, busy: true)
        Task {
            do { let m = try await work(f, name); banner = m.map { Banner(text: $0, isError: true) } }
            catch { account.note(error); banner = Banner(text: error.localizedDescription, isError: true) }
            holders = await f.holders(name); checking = false
        }
    }
    /// Opens the submit menu for some files only, or for every change.
    func openSubmit(_ paths: [String] = []) {
        if !paths.isEmpty { ticksBefore = excluded; excluded = Set(changes.map(\.path)).subtracting(paths) }
        menu = .submit
    }
    func submitClosed() { if let t = ticksBefore { excluded = t; ticksBefore = nil } }
    /// For files another computer deleted.
    func trashGone(_ paths: [String]) {
        for p in paths {
            do { try Engine.toTrash(URL(fileURLWithPath: project.source).appendingPathComponent(p)) } catch { banner = Banner(text: error.localizedDescription, isError: true) }
        }
        refresh()
    }
    func keepGone(_ paths: [String]) {
        do { try seen.forget(paths); refresh() } catch { banner = Banner(text: error.localizedDescription, isError: true) }
    }

    func checkNow() { lastSync = .distantPast; Task { if project.isDrive { await account.look(now: true) }; refresh() } }
    func cancel() { stop.set(); task?.cancel() }

    func restore(_ path: String, rev: Int, at: String? = nil) {
        let engine = Engine(project), drive = project.isDrive ? drive : nil
        if drive != nil { banner = Banner(text: "Downloading “\((path as NSString).lastPathComponent)”…", busy: true) }
        Task {
            let r: Result<URL, Error>
            if let drive { do { r = .success(try await drive.restore(path, rev: rev, at: at)) } catch { account.note(error); r = .failure(error) } }
            else { r = await Task.detached { Result { try engine.restore(path, rev: rev, at: at) } }.value }
            switch r {
            case .success(let u):
                banner = Banner(text: "Restored as “\(u.lastPathComponent)”.")
                NSWorkspace.shared.activateFileViewerSelecting([u])
            case .failure(let e): banner = Banner(text: e.localizedDescription, isError: true)
            }
        }
    }
}

@MainActor final class AppModel: ObservableObject {
    @Published var projects: [ProjectState] = []
    @Published var selection: UUID?
    @Published var editing: Project?
    @Published var loadError: String?
    let account: DriveAccount, id: String
    private let file: URL, folder: URL

    init(_ id: String, folder base: URL, key: ClientKey? = nil) {
        self.id = id
        try? FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        folder = base; account = DriveAccount(id, folder: base, key: key)
        file = base.appendingPathComponent("projects.json")
        if FileManager.default.fileExists(atPath: file.path) {
            do {
                projects = try JSONDecoder().decode([Project].self, from: Data(contentsOf: file)).map(make)
            } catch { loadError = "Your project list couldn’t be read, so it was left alone: \(file.path)" }
        }
        selection = projects.first?.id
        account.changed = { [weak self] in self?.projects.forEach { $0.reset(); $0.refresh() } }
        refreshAll()
    }

    private func make(_ p: Project) -> ProjectState {
        let s = ProjectState(p, account: account, folder: folder); s.persist = { [weak self] in self?.save() }; return s
    }
    var selected: ProjectState? { projects.first { $0.id == selection } }
    func refreshAll() { projects.forEach { $0.refresh() } }

    func save() {
        guard loadError == nil else { return }
        do { try JSONEncoder().encode(projects.map(\.project)).write(to: file, options: .atomic) }
        catch { NSAlert(error: error).runModal() }
    }

    func commit(_ p: Project) {
        if let s = projects.first(where: { $0.id == p.id }) {
            s.project = p; s.reset(); s.watch(); s.refresh()
        } else {
            let s = make(p); projects.append(s); selection = p.id; s.refresh()
        }
        save()
    }

    /// Only forgets the project. Files on the Mac and in Drive are untouched.
    func forget(_ id: UUID) {
        projects.removeAll { $0.id == id }
        if selection == id { selection = projects.first?.id }
        save()
    }

    static var blank: Project { var p = Project(name: "", source: "", destination: ""); p.useDrive = true; return p }
}
