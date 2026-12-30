import CryptoKit
import Foundation

/// Submits straight to Google Drive: Depot/<project>/{Current, Old versions, Depot history.json}.
/// Files are tracked by Drive ID, so they're still found if someone moves or renames them there.
public actor DriveEngine {
    private struct Job: Codable, Equatable { var id: String; var trash: Bool; var name: String; var from: String; var folder: String }
    /// Kept on this Mac, so a crash or lost connection can be picked up later.
    private struct Local: Codable {
        var manifest = Manifest()
        var synced = false
        var stamp: String?          // checksum of the history in Drive that `manifest` is based on
        var sent: String?           // checksum of the last one this Mac tried to send, in case the answer got lost
        var dirty = false           // `manifest` has submits not yet written to Drive
        var sessions: [String: UploadSession] = [:]
        var inflight: Set<String> = []
        var jobs: [Job] = []        // tidying still to do in Drive
    }
    static let historyName = "Depot history.json"

    private let project: Project, api: DriveAPI, file: URL, local: Engine, fleet: Fleet?
    private var submitting = false
    private var state = Local()
    private var folders: [String: String] = [:]
    private var busy: Set<String> = []
    private var historyID: String?
    private var ids: [String] = [], folderIDs: [String] = [], asking = false
    private var fresh: Set<String> = []                // folders made in this submit, so nothing is in them yet
    private var saved = Date.distantPast, noted: [String: SeenList.Base?] = [:]
    private var run = Run()

    public init(_ p: Project, api: DriveAPI, stateFolder: URL, fleet: Fleet? = nil, seen: SeenList? = nil) {
        project = p; self.api = api; self.fleet = fleet; local = Engine(p, seen: seen)
        file = stateFolder.appendingPathComponent("drive-\(p.id.uuidString).json")
        if let d = try? Data(contentsOf: file), let s = try? JSONDecoder().decode(Local.self, from: d) { state = s }
    }
    private func keep() throws { try JSONEncoder().encode(state).write(to: file, options: .atomic) }
    /// Saves at most once a second while many small files finish: writing the whole state after each would take longer than sending it.
    /// A file finished since the last save is still in the saved `inflight`, so after a crash that copy is trashed and it's sent again.
    private func settle(_ now: Bool = false) throws {
        guard now || Date().timeIntervalSince(saved) > 1 else { return }
        saved = Date()
        try keep()
        // Only after the state: the other way round, a crash in between would make an edit look out of date.
        if !noted.isEmpty { let n = noted; noted = [:]; try? local.seen?.change { l in for (p, b) in n { l[p] = b } } }
    }
    private func checkSource() throws { guard Engine.isDir(project.source) else { throw DepotError.sourceMissing(project.source) } }

    // MARK: Folders and history

    private func lookup(_ path: [String]) async throws -> String? {
        var parent = "root"
        for p in path { guard let f = try await api.find(p, in: parent, folder: true) else { return nil }; parent = f.id }
        return parent
    }
    /// Finds or makes a folder. Uploads asking for the same one take turns, so it's only made once.
    private func folder(_ path: [String]) async throws -> String {
        var parent = "root", key = ""
        for name in path {
            key += "/" + name
            while folders[key] == nil, busy.contains(key) { try await Task.sleep(for: .milliseconds(20)) }
            if let id = folders[key] { parent = id; continue }
            busy.insert(key)
            defer { busy.remove(key) }
            let id: String
            if !fresh.contains(parent), let f = try await api.find(name, in: parent, folder: true) { id = f.id } else {
                if folderIDs.isEmpty { let more = try await api.newIDs(50); folderIDs += more }
                id = try await api.create(name, in: parent, folder: true, id: folderIDs.removeLast()); fresh.insert(id)
            }
            folders[key] = id
            parent = id
        }
        return parent
    }
    private var home: [String] { ["Depot", project.name] }
    private func split(_ path: String) -> (dir: [String], name: String) {
        var p = path.split(separator: "/").map(String.init); let n = p.removeLast(); return (p, n)
    }

    /// Reads the history from Drive if it changed there, or finishes writing ours if it didn't.
    public func sync() async throws { if !submitting { try await sync(own: false) } }
    private func sync(own: Bool) async throws {
        guard let h = try await lookup(home), let f = try await api.find(Self.historyName, in: h, folder: false) else {
            if project.hasSubmitted || !state.manifest.submits.isEmpty { throw DepotError.historyMissing }
            if let h = try await lookup(home), try await api.find("Current", in: h, folder: true) != nil { throw DepotError.historyMissing }
            state.synced = true; try keep(); return
        }
        guard own || !submitting else { return }
        historyID = f.id
        if state.synced, let sent = state.sent, f.md5Checksum == sent { state.stamp = sent }
        if !state.synced || f.md5Checksum != state.stamp {
            let d = try await api.read(f.id)
            guard own || !submitting else { return }
            if d.isEmpty, !project.hasSubmitted { state.manifest = Manifest() } else {
                let dec = JSONDecoder(); dec.dateDecodingStrategy = .secondsSince1970
                guard let m = try? dec.decode(Manifest.self, from: d) else { throw DepotError.historyUnreadable }
                guard m.format == 1 else { throw DepotError.newerFormat }
                if state.dirty { unsee(state.manifest, m) }
                state.manifest = m
            }
            state.stamp = f.md5Checksum; state.dirty = false; state.synced = true
            try keep()
        } else if state.dirty {
            if own { try await push() } else { try await inTurn { try await self.push() } }
        }
    }
    /// Only one computer at a time may change the project in Drive.
    private func inTurn<T>(release: (T) -> [String] = { _ in [] }, moved: (T) -> [String: String] = { _ in [:] }, _ work: () async throws -> T) async throws -> T {
        try await fleet?.lock(project.name)
        submitting = true; defer { submitting = false }
        let fleet = fleet, beat = Task { while !Task.isCancelled { try await Task.sleep(for: .seconds(60)); await fleet?.renew() } }
        defer { beat.cancel() }
        do { let r = try await work(); await fleet?.unlock(project.name, release: release(r), moved: moved(r)); return r }
        catch { await fleet?.unlock(project.name, release: []); throw error }
    }
    private var known: Set<String> { Set(state.manifest.files.values.flatMap { [$0.driveID] + $0.older.map(\.driveID) }.compactMap { $0 }) }

    /// Another computer's history replaced one that never reached Drive, so files recorded only there were not submitted after all.
    private func unsee(_ old: Manifest, _ new: Manifest) {
        try? local.seen?.change { l in
            for (a, r) in old.files { if let b = r.moved?.to, r.deleted, new.files[a]?.deleted == false, new.files[b]?.deleted != false, l[a] == nil, let was = l[b] { l[a] = was; l[b] = nil } }
            for (p, r) in old.files where l[p]?.hash == r.hash && new.files[p]?.hash != r.hash && new.files[p]?.older.contains(where: { $0.hash == r.hash }) != true {
                l[p] = r.older.last.map { SeenList.Base(hash: $0.hash, size: -1, mtime: 0) }
            }
        }
    }

    private func push() async throws {
        let enc = JSONEncoder(); enc.dateEncodingStrategy = .secondsSince1970; enc.outputFormatting = [.sortedKeys]
        let count = state.manifest.files.count, last = state.manifest.submits.last
        let d = try enc.encode(state.manifest)
        let sent = Set(state.manifest.files.values.compactMap(\.driveID))
        if let id = historyID {
            // Never write over a history that another computer changed after we read it.
            let now = try await api.info(id)?.md5Checksum
            guard now == state.stamp || now == state.sent else { throw DepotError.historyMoved }
        } else { historyID = try await api.create(Self.historyName, in: try await folder(home), folder: false) }
        state.sent = Insecure.MD5.hash(data: d).map { String(format: "%02x", $0) }.joined(); try keep()
        state.stamp = try await api.replace(historyID!, with: d).md5Checksum
        state.inflight.subtract(sent)
        // Another file may have finished while this was being sent.
        if state.manifest.files.count == count && state.manifest.submits.last == last { state.dirty = false }
        try keep()
    }

    // MARK: Changes

    /// Works offline from the last known history once a project has been synced.
    public func changes(cache: HashCache = HashCache(), away: Set<String> = [], marked: Set<String> = []) async throws -> Scan {
        try checkSource()
        if !state.synced { try await sync() }
        let m = state.manifest, e = local
        return try await Task.detached { try e.diff(m, cache: cache, away: away, marked: marked) }.value
    }

    // MARK: Submit

    private struct Uploaded: Sendable { var id: String; var hash: String; var stat: FileStat; var parent: String }

    /// A delete sends the submitted copy and its older versions to Drive's bin, which Google empties after 30 days. If the file is still on this Mac, it goes to the Trash.
    public func submit(_ chosen: [Change], note: String, keepOut: Bool = false, now: Date = Date(), parallel: Int = 24, remove: (URL) throws -> Void = Engine.toTrash,
                       progress: @escaping @Sendable (SubmitProgress) -> Void = { _ in }) async throws -> SubmitOutcome {
        try checkSource()
        let who = try await api.account().email
        if let want = project.driveAccount, want.lowercased() != who.lowercased() { throw DriveError.wrongAccount(expected: want, actual: who) }
        return try await inTurn { r in keepOut ? [] : r.submit?.files.flatMap { [$0.path] + ($0.from.map { [$0] } ?? []) } ?? [] } moved: { r in keepOut ? Dictionary((r.submit?.files ?? []).compactMap { f in f.from.map { ($0, f.path) } }) { a, _ in a } : [:] } _: {
            try await self.send(chosen, note, now, parallel, remove, progress)
        }
    }
    private func send(_ chosen: [Change], _ note: String, _ now: Date, _ parallel: Int, _ remove: (URL) throws -> Void,
                      _ progress: @escaping @Sendable (SubmitProgress) -> Void) async throws -> SubmitOutcome {
        folders = [:]; fresh = []; ids = []; historyID = nil; api.limited = false
        try await sync(own: true)
        // Leftovers from an interrupted submit that never made it into the history.
        let known = known
        let resumable = Set(state.sessions.values.map(\.id))
        try await each(Array(state.inflight.subtracting(known).subtracting(resumable))) { _ = try await self.api.trash($0) }
        state.inflight.formIntersection(resumable); try keep()
        try await tidy()
        if historyID == nil { try await push() }

        let total = chosen.reduce(Int64(0)) { $0 + ($1.kind == .deleted ? 0 : $1.size) }
        let meter = Meter(total: total, progress)
        let isBig = { (c: Change) in c.kind != .deleted && c.size > self.api.small }
        run = Run(big: chosen.reversed().filter(isBig), small: chosen.reversed().filter { !isBig($0) }, number: (state.manifest.submits.last?.number ?? 0) + 1, note: note, now: now,
                  by: await fleet?.name, taken: await fleet?.holders(project.name).filter { !$0.value.mine }.mapValues(\.name) ?? [:])
        await withTaskGroup(of: Void.self) { group in
            for i in 0..<max(1, parallel) { group.addTask { await self.work(meter, i) } }
            await group.waitForAll()
        }
        if Task.isCancelled { run.stopped = true }
        if let f = run.fatal { run.failures.append(("Google Drive", f.localizedDescription)) }

        // Runs even after Stop, so what did upload is recorded.
        let done = run.files.map(\.path)
        let saving = Task { try await self.finish(done) }
        if case .failure(let e) = await saving.result, run.fatal == nil {
            guard e as? DepotError != .historyMoved else { throw e }
            run.failures.append(("History", "The files are in Drive. The history will finish saving next time."))
        }
        // Only now that the delete is recorded. If one can't be removed it shows up as a new file.
        let marked = Set(chosen.filter(\.marked).map(\.path))
        for f in run.files where f.kind == .deleted && marked.contains(f.path) {
            let u = URL(fileURLWithPath: project.source).appendingPathComponent(f.path)
            guard FileManager.default.fileExists(atPath: u.path) else { continue }
            do { try remove(u) } catch { run.failures.append((f.path, error.localizedDescription)) }
        }
        return SubmitOutcome(submit: run.files.isEmpty ? nil : state.manifest.submits.last, failures: run.failures,
                             cancelled: run.stopped && run.fatal == nil)
    }

    /// The submit in progress, shared by its workers.
    private struct Run {
        var big: [Change] = [], small: [Change] = [], number = 0, note = "", now = Date(), by: String?, taken: [String: String] = [:]
        var files: [SubmittedFile] = [], failures: [(String, String)] = []
        var fatal: DriveError?, stopped = false, lastPush = Date()
    }

    /// Small files spend their time waiting for Google's answer, so many go at once. Four big ones already fill the line.
    /// If Google asks to slow down, only the first four carry on.
    private func work(_ meter: Meter, _ n: Int) async {
        while run.fatal == nil, !run.stopped, !Task.isCancelled, n < 4 || !api.limited, let c = (n < 4 ? run.big.popLast() : nil) ?? run.small.popLast() {
            do {
                guard let f = try await one(c, run.now, meter) else { continue }
                run.files.append(f)
                if state.manifest.submits.last?.number == run.number { state.manifest.submits.removeLast() }
                state.manifest.submits.append(Submit(number: run.number, date: run.now, note: run.note, files: run.files.sorted { $0.path < $1.path }, by: run.by))
                state.dirty = true
                do { try settle(c.from != nil) } catch { run.failures.append((c.path, error.localizedDescription)); run.stopped = true }
            } catch {
                if error is CancellationError || Task.isCancelled { run.stopped = true }
                else if let d = error as? DriveError, d.stopsSubmit { if run.fatal == nil { run.fatal = d } }
                else { run.failures.append((c.path, error.localizedDescription)) }
            }
            // Often enough that others see progress, but not so often that a long history slows the files down.
            if Date().timeIntervalSince(run.lastPush) > max(20, Double(state.manifest.files.count) / 200), state.dirty {
                run.lastPush = Date()
                do { try await push() } catch { if error as? DepotError == .historyMoved { run.stopped = true } }
            }
        }
    }

    private func finish(_ paths: [String]) async throws {
        for p in paths {
            guard var rec = state.manifest.files[p] else { continue }
            while rec.older.count > max(1, project.keepVersions) {
                let r = rec.older.removeFirst()
                if let id = r.driveID { state.jobs.append(Job(id: id, trash: true, name: "", from: "", folder: "")) }
            }
            state.manifest.files[p] = rec
        }
        state.inflight.subtract(ids); ids = []
        try settle(true)
        if state.dirty { try await push() }
        try await tidy()
    }

    /// Moves replaced files to "Old versions" and trims past the limit (to Drive's trash).
    private func tidy() async throws {
        // The history may have been replaced by a newer one from another Mac: never trash what it still uses.
        let used = Set(state.manifest.files.values.filter { $0.trashed == nil }.flatMap { [$0.driveID] + $0.older.map(\.driveID) }.compactMap { $0 })
        let live = Set(state.manifest.files.values.filter { !$0.deleted }.compactMap(\.driveID))
        while !state.jobs.isEmpty {
            // Several at once, but never two for the same file: those must stay in order.
            var seen: Set<String> = [], batch: [Job] = []
            for j in state.jobs.prefix(64) where seen.insert(j.id).inserted { batch.append(j) }
            try await each(batch) { try await self.tidy($0, used, live) }
            try keep()
        }
    }
    private func tidy(_ j: Job, _ used: Set<String>, _ live: Set<String>) async throws {
        if j.trash { if !used.contains(j.id) { try await api.trash(j.id) } }
        else if !live.contains(j.id) { try await api.move(j.id, from: j.from, to: try await folder(j.folder.split(separator: "/", omittingEmptySubsequences: true).map(String.init)), name: j.name) }
        state.jobs.removeAll { $0 == j }
    }
    /// Eight at a time, or one at a time once Google asks to slow down.
    private func each<T: Sendable>(_ list: [T], _ work: @escaping @Sendable (T) async throws -> Void) async throws {
        try await withThrowingTaskGroup(of: Void.self) { g in
            var running = 0
            for x in list {
                while running >= (api.limited ? 1 : 8) { try await g.next(); running -= 1 }
                g.addTask { try await work(x) }; running += 1
            }
            try await g.waitForAll()
        }
    }

    private func takeID() async throws -> String {
        while ids.isEmpty {
            if asking { try await Task.sleep(for: .milliseconds(20)); continue }
            asking = true; defer { asking = false }
            let more = try await api.newIDs(100)
            // All noted at once, before any is used, so a crash never leaves a stray file in Drive.
            state.inflight.formUnion(more); try keep(); ids += more
        }
        return ids.removeLast()
    }

    private func one(_ c: Change, _ now: Date, _ meter: Meter) async throws -> SubmittedFile? {
        try Task.checkCancellation()
        try checkSource()
        if let n = run.taken[c.path] { throw DepotError.checkedOut(n) }
        let src = URL(fileURLWithPath: project.source).appendingPathComponent(c.path)
        if c.kind == .deleted {
            guard c.marked || !FileManager.default.fileExists(atPath: src.path) else { throw DepotError.changedWhileCopying }
            guard var rec = state.manifest.files[c.path], !rec.deleted else { return nil }
            try Engine.checkRev(c, state.manifest)
            for id in ([rec.driveID] + rec.older.map(\.driveID)).compactMap({ $0 }) {
                state.jobs.append(Job(id: id, trash: true, name: "", from: "", folder: ""))
            }
            rec.deleted = true; rec.trashed = now
            state.manifest.files[c.path] = rec
            noted[c.path] = .some(nil)
            return SubmittedFile(path: c.path, kind: .deleted, rev: rec.rev, size: rec.size)
        }
        var kind = c.kind
        if let a = c.from {
            if let n = run.taken[a] { throw DepotError.checkedOut(n) }
            if let f = try await relocate(c, a, now, meter) { return f }
            kind = .added   // it turned out to be another file
        } else { try Engine.checkRev(c, state.manifest) }
        let up = try await send(c.path, src, meter)
        // From here to the return nothing waits, so it's recorded all at once.
        var rec = state.manifest.files[c.path] ?? FileRecord(rev: 0, size: 0, mtime: 0, hash: "", date: now, deleted: true, older: [])
        if rec.trashed != nil { rec.older = []; rec.trashed = nil }   // a new file with an old name
        if !rec.deleted { retire(&rec, c.path, parent: up.parent) }
        rec.rev += 1; rec.size = up.stat.size; rec.mtime = up.stat.mtime; rec.hash = up.hash
        rec.date = now; rec.deleted = false; rec.driveID = up.id
        state.manifest.files[c.path] = rec
        state.sessions[c.path] = nil   // stays in `inflight` until the history in Drive has it
        noted[c.path] = SeenList.Base(hash: up.hash, size: up.stat.size, mtime: up.stat.mtime)
        return SubmittedFile(path: c.path, kind: kind, rev: rec.rev, size: rec.size)
    }

    /// Moves a file inside Drive, after checking that it really is the same one. Nothing is uploaded. Nil when it has to be uploaded after all.
    private func relocate(_ c: Change, _ a: String, _ now: Date, _ meter: Meter) async throws -> SubmittedFile? {
        let e = local, m = state.manifest
        let check = Task.detached {
            var n: Int64 = 0
            return try e.isMoved(c, m) { try Task.checkCancellation(); n += $0; meter.set(c.path, n) }
        }
        guard try await withTaskCancellationHandler(operation: { try await check.value }, onCancel: { check.cancel() }), let id = state.manifest.files[a]?.driveID,
              let f = try await api.info(id), f.trashed != true else { meter.set(c.path, 0); return nil }
        let to = split(c.path), parent = try await folder(home + ["Current"] + to.dir)
        guard try await api.move(id, from: (f.parents ?? []).joined(separator: ","), to: parent, name: to.name) else { meter.set(c.path, 0); return nil }
        // Nothing waits from here on, so it's recorded all at once.
        let rec = state.manifest.move(a, c.path, now)
        local.noteMoved(a, c.path, rec.hash)
        meter.set(c.path, c.size)
        return SubmittedFile(path: c.path, kind: .updated, rev: rec.rev, size: rec.size, from: a)
    }

    private func retire(_ rec: inout FileRecord, _ path: String, parent: String) {
        guard let id = rec.driveID else { return }
        let old = Engine.labelled(path, "v\(rec.rev)"), s = split(old)
        rec.older.append(Revision(rev: rec.rev, date: rec.date, size: rec.size, hash: rec.hash, archived: old, driveID: id))
        state.jobs.append(Job(id: id, trash: false, name: s.name, from: parent, folder: (home + ["Old versions"] + s.dir).joined(separator: "/")))
    }

    private func send(_ path: String, _ src: URL, _ meter: Meter) async throws -> Uploaded {
        let before = try Engine.stat(src.path).0, s = split(path)
        let parent = try await folder(home + ["Current"] + s.dir)
        if before.size <= api.small, state.sessions[path] == nil {
            let id = try await takeID()
            do {
                let (f, hash) = try await api.uploadSmall(src, id: id, name: s.name, parent: parent, stat: before) { meter.set(path, $0) }
                guard try Engine.stat(src.path).0 == before else { throw DepotError.changedWhileCopying }
                return Uploaded(id: f.id, hash: hash, stat: before, parent: parent)
            } catch let e where e as? DriveError == .checksum || e as? DepotError == .changedWhileCopying {
                _ = try? await api.trash(id)   // stays in `inflight`, so the bad copy is trashed next time even if this fails
                throw e
            }
        }
        for _ in 0..<3 {
            var session = state.sessions[path], resuming = true
            if session == nil || session!.size != before.size || session!.mtime != before.mtime || session!.parent != parent {
                let id = try await takeID()
                session = try await api.startUpload(id: id, name: s.name, parent: parent, stat: before)
                state.sessions[path] = session; try keep(); resuming = false
            }
            do {
                guard let (f, hash) = try await api.upload(src, session!, resuming: resuming, sent: { meter.set(path, $0) }) else {
                    state.sessions[path] = nil; try keep(); continue   // too old to resume: start this file again
                }
                guard try Engine.stat(src.path).0 == before else { throw DepotError.changedWhileCopying }
                return Uploaded(id: f.id, hash: hash, stat: before, parent: parent)
            } catch let e where e as? DriveError == .checksum || e as? DepotError == .changedWhileCopying {
                state.sessions[path] = nil   // stays in `inflight`, so the bad copy is trashed next time even if this fails
                try keep()
                if (try? await api.trash(session!.id)) != nil { state.inflight.remove(session!.id); try keep() }
                throw e
            }
        }
        throw DriveError.offline
    }

    // MARK: Get and keep in Drive only

    private var transfer = Transfer(), follow: [String: String] = [:]

    /// Downloads the latest submitted version. Only a revert (`replace`) replaces edits that aren't submitted: they go to the Trash.
    public func get(_ paths: [String], away: AwayList, parallel: Int = 3, replace: Bool = false, remove: @escaping @Sendable (URL) throws -> Void = Engine.toTrash,
                    progress: @escaping @Sendable (SubmitProgress) -> Void = { _ in }) async throws -> TransferOutcome {
        try checkSource()
        let list = paths.filter { state.manifest.files[$0].map { !$0.deleted } ?? false }
        follow = local.toFollow(state.manifest)
        let total = list.reduce(Int64(0)) { $0 + (follow[$1] == nil ? state.manifest.files[$1]!.size : 0) }
        try local.checkSpace(total)
        let meter = Meter(total: total, progress)
        transfer = Transfer(queue: list.reversed())
        await withTaskGroup(of: Void.self) { g in
            for _ in 0..<max(1, parallel) { g.addTask { await self.fetch(meter, replace, remove) } }
            await g.waitForAll()
        }
        try away.remove(transfer.out.done)
        return finishTransfer()
    }
    private func fetch(_ meter: Meter, _ replace: Bool, _ remove: @Sendable (URL) throws -> Void) async {
        while transfer.fatal == nil, !Task.isCancelled, let p = transfer.queue.popLast(), let rec = state.manifest.files[p] {
            await attempt(p) {
                try self.checkSource()
                if let a = self.follow[p], try self.local.follow(a, p, rec) { return }
                guard let id = rec.driveID else { throw DepotError.versionGone }
                try await self.local.place(p, rec, replace: replace, remove: remove) { tmp in try await self.api.download(id, to: tmp) { meter.set(p, $0) } }
                meter.set(p, rec.size)
            }
        }
    }
    private func attempt(_ p: String, _ work: () async throws -> Void) async {
        do { try await work(); transfer.out.done.append(p) }
        catch is CancellationError { transfer.out.cancelled = true }
        catch let e as DriveError where e.stopsSubmit { if transfer.fatal == nil { transfer.fatal = e } }
        catch { if Task.isCancelled { transfer.out.cancelled = true } else { transfer.out.failures.append((p, error.localizedDescription)) } }
    }
    private func finishTransfer() -> TransferOutcome {
        if Task.isCancelled { transfer.out.cancelled = true }
        if let f = transfer.fatal { transfer.out.failures.append(("Google Drive", f.localizedDescription)); transfer.out.cancelled = false }
        return transfer.out
    }

    /// Undoes a delete: takes the file and its older versions out of Drive's bin, then downloads the latest one.
    public func bringBack(_ paths: [String], away: AwayList, now: Date = Date(), remove: @escaping @Sendable (URL) throws -> Void = Engine.toTrash,
                          progress: @escaping @Sendable (SubmitProgress) -> Void = { _ in }) async throws -> TransferOutcome {
        try checkSource()
        let who = try await api.account().email
        if let want = project.driveAccount, want.lowercased() != who.lowercased() { throw DriveError.wrongAccount(expected: want, actual: who) }
        var (out, back) = try await inTurn { try await self.undelete(paths, now) }
        guard !back.isEmpty else { return out }
        let got = try await get(back, away: away, remove: remove, progress: progress)
        back = got.done
        out.done = back; out.failures += got.failures; out.cancelled = out.cancelled || got.cancelled
        return out
    }
    private func undelete(_ paths: [String], _ now: Date) async throws -> (TransferOutcome, [String]) {
        folders = [:]; fresh = []; historyID = nil
        try await sync(own: true); try await tidy()
        var back: [SubmittedFile] = []
        transfer = Transfer()
        for p in paths where transfer.fatal == nil && !Task.isCancelled {
            await attempt(p) {
                guard var rec = self.state.manifest.files[p], rec.canBringBack, let id = rec.driveID else { throw DepotError.versionGone }
                guard try await self.api.untrash(id) else {
                    // The bin was emptied by hand: stop offering it.
                    rec.older = []; rec.driveID = nil; rec.trashed = nil
                    self.state.manifest.files[p] = rec; self.state.dirty = true; try self.keep()
                    throw DepotError.binEmptied
                }
                var kept: [Revision] = []
                for r in rec.older { if let i = r.driveID, try await self.api.untrash(i) { kept.append(r) } }
                rec.older = kept; rec.deleted = false; rec.trashed = nil
                self.state.manifest.files[p] = rec
                back.append(SubmittedFile(path: p, kind: .added, rev: rec.rev, size: rec.size))
                self.state.dirty = true; try self.keep()
            }
        }
        let first = finishTransfer()
        guard !back.isEmpty else { return (first, []) }
        state.manifest.submits.append(Submit(number: (state.manifest.submits.last?.number ?? 0) + 1, date: now, note: "Brought back \(back.count == 1 ? "a deleted file" : "\(back.count) deleted files")", files: back, by: await fleet?.name))
        try keep()
        // The files are safe in Drive by now, so a history that can't be sent yet is sent next time.
        _ = await Task { try await self.push() }.result
        return (first, back.map(\.path))
    }

    /// Removes local copies, but only of files whose exact contents are confirmed to be in Drive right now.
    public func keepOnlyInDrive(_ paths: [String], away: AwayList, remove: @escaping @Sendable (URL) throws -> Void = Engine.toTrash,
                                progress: @escaping @Sendable (SubmitProgress) -> Void = { _ in }) async throws -> TransferOutcome {
        try checkSource()
        let who = try await api.account().email
        if let want = project.driveAccount, want.lowercased() != who.lowercased() { throw DriveError.wrongAccount(expected: want, actual: who) }
        let meter = Meter(total: paths.reduce(Int64(0)) { $0 + (state.manifest.files[$1]?.size ?? 0) }, progress)
        transfer = Transfer()
        for p in paths where transfer.fatal == nil && !Task.isCancelled {
            await attempt(p) {
                guard let rec = self.state.manifest.files[p], !rec.deleted, let id = rec.driveID else { throw DepotError.notSubmitted }
                guard let f = try await self.api.info(id), f.trashed != true else { throw DepotError.storedCopyMissing }
                let engine = self.local
                try await Task.detached {
                    let sums = try engine.confirmLocal(p, rec)
                    guard f.sha256Checksum.map({ $0 == sums.sha }) ?? f.md5Checksum.map({ $0 == sums.md5 }) ?? false else { throw DepotError.storedCopyMissing }
                    try engine.dropLocal(p, sums.stat, away: away, remove: remove)
                }.value
                meter.set(p, rec.size)
            }
        }
        return finishTransfer()
    }

    // MARK: Restore

    public static func driveID(_ path: String, rev: Int, in m: Manifest) -> String? {
        guard let (path, rev) = m.trace(path, rev), let rec = m.files[path] else { return nil }
        if rec.rev == rev && !rec.deleted { return rec.driveID }
        return rec.older.last { $0.rev == rev }?.driveID
    }

    /// Never replaces a file that is already there.
    public func restore(_ path: String, rev: Int, at: String? = nil) async throws -> URL {
        try checkSource()
        guard let (path, rev) = state.manifest.trace(path, rev) else { throw DepotError.versionGone }
        guard let rec = state.manifest.files[path], let id = Self.driveID(path, rev: rev, in: state.manifest) else { throw DepotError.versionGone }
        let want = rec.older.last { $0.rev == rev }?.hash ?? rec.hash
        var to = URL(fileURLWithPath: project.source).appendingPathComponent(at ?? path)
        try Engine.makeParent(to)
        let tmp = to.deletingLastPathComponent().appendingPathComponent(".\(UUID().uuidString).tmp")
        defer { try? FileManager.default.removeItem(at: tmp) }
        try await api.download(id, to: tmp)
        guard try Engine.hash(tmp) == want else { throw DepotError.copyMismatch }
        if FileManager.default.fileExists(atPath: to.path) {
            to = Engine.free(URL(fileURLWithPath: project.source).appendingPathComponent(Engine.labelled(at ?? path, "restored v\(rev)")))
        }
        try FileManager.default.moveItem(at: tmp, to: to)
        return to
    }
}

/// Adds up progress from several uploads.
final class Meter: @unchecked Sendable {
    private var sent: [String: Int64] = [:], sum: Int64 = 0
    private let lock = NSLock(), total: Int64, report: @Sendable (SubmitProgress) -> Void
    init(total: Int64, _ r: @escaping @Sendable (SubmitProgress) -> Void) { self.total = total; report = r }
    func set(_ path: String, _ n: Int64) {
        lock.lock(); sum += n - (sent[path] ?? 0); sent[path] = n; let s = sum; lock.unlock()
        report(SubmitProgress(path: path, doneBytes: max(0, min(s, total)), totalBytes: total))
    }
}
