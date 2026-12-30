import CryptoKit
import Foundation

public struct SubmitProgress: Sendable {
    public var path: String
    public var doneBytes: Int64
    public var totalBytes: Int64
}

public struct SubmitOutcome: Sendable {
    public var submit: Submit?
    public var failures: [(path: String, message: String)]
    public var cancelled: Bool
}

/// Remembers content checks so a file that was only re-saved isn't read on every scan.
public final class HashCache: @unchecked Sendable {
    private var items: [String: (FileStat, String)] = [:]
    private let lock = NSLock()
    public init() {}
    func hash(_ path: String, _ stat: FileStat, _ make: () throws -> String) rethrows -> String {
        lock.lock(); let hit = items[path]; lock.unlock()
        if let hit, hit.0 == stat { return hit.1 }
        let h = try make()
        lock.lock(); items[path] = (stat, h); lock.unlock()
        return h
    }
}

/// Layout inside <destination>/<project>:
///   Current/       the latest submitted files, browsable as normal
///   Old versions/  replaced files
///   Deleted/       deleted files with all their versions, for 30 days
///   .depot/        history.json and half-finished copies
public struct Engine: Sendable {
    public let project: Project
    var source: URL { URL(fileURLWithPath: project.source) }
    var store: URL { project.storeURL }
    var current: URL { store.appendingPathComponent("Current") }
    var old: URL { store.appendingPathComponent("Old versions") }
    var bin: URL { store.appendingPathComponent("Deleted") }
    var meta: URL { store.appendingPathComponent(".depot") }
    var historyFile: URL { meta.appendingPathComponent("history.json") }

    let seen: SeenList?
    public init(_ project: Project, seen: SeenList? = nil) { self.project = project; self.seen = seen }

    // MARK: Checks

    static func isDir(_ p: String) -> Bool {
        var d: ObjCBool = false
        return FileManager.default.fileExists(atPath: p, isDirectory: &d) && d.boolValue
    }

    public static func overlaps(_ a: String, _ b: String) -> Bool {
        func norm(_ p: String) -> String {
            URL(fileURLWithPath: p).resolvingSymlinksInPath().standardizedFileURL.path.lowercased() + "/"
        }
        let x = norm(a), y = norm(b)
        return x.hasPrefix(y) || y.hasPrefix(x)
    }

    func checkFolders() throws {
        guard Self.isDir(project.source) else { throw DepotError.sourceMissing(project.source) }
        guard Self.isDir(project.destination) else { throw DepotError.destinationMissing(project.destination) }
        guard !Self.overlaps(project.source, store.path) else { throw DepotError.overlapping }
    }

    // MARK: History file

    public func loadManifest() throws -> Manifest {
        guard Self.isDir(project.destination) else { throw DepotError.destinationMissing(project.destination) }
        guard FileManager.default.fileExists(atPath: historyFile.path) else {
            if project.hasSubmitted || Self.isDir(current.path) { throw DepotError.historyMissing }
            return Manifest()
        }
        let dec = JSONDecoder(); dec.dateDecodingStrategy = .secondsSince1970
        guard let data = try? Data(contentsOf: historyFile), let m = try? dec.decode(Manifest.self, from: data)
        else { throw DepotError.historyUnreadable }
        guard m.format == 1 else { throw DepotError.newerFormat }
        return m
    }

    func save(_ m: Manifest) throws {
        let enc = JSONEncoder(); enc.dateEncodingStrategy = .secondsSince1970
        enc.outputFormatting = [.sortedKeys]
        try enc.encode(m).write(to: historyFile, options: .atomic)
    }

    // MARK: Scanning

    public func isIgnored(_ path: String) -> Bool {
        var prefix = ""
        for part in path.split(separator: "/") {
            prefix += prefix.isEmpty ? String(part) : "/" + part
            for pattern in project.ignore where !pattern.isEmpty {
                if fnmatch(pattern, String(part), FNM_CASEFOLD) == 0 || fnmatch(pattern, prefix, FNM_CASEFOLD) == 0 { return true }
            }
        }
        return false
    }

    static func stat(_ path: String) throws -> (FileStat, mode_t) {
        var s = Darwin.stat()
        guard lstat(path, &s) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        return (FileStat(size: Int64(s.st_size),
                         mtime: Int64(s.st_mtimespec.tv_sec) * 1_000_000_000 + Int64(s.st_mtimespec.tv_nsec)), s.st_mode & S_IFMT)
    }

    /// Any unreadable folder fails the whole scan, so its files can never be mistaken for deleted ones.
    func scan() throws -> [String: FileStat] {
        var out: [String: FileStat] = [:]
        func walk(_ dir: String) throws {
            let abs = dir.isEmpty ? project.source : project.source + "/" + dir
            for name in try FileManager.default.contentsOfDirectory(atPath: abs) {
                let rel = dir.isEmpty ? name : dir + "/" + name
                if isIgnored(rel) { continue }
                let (st, mode) = try Self.stat(project.source + "/" + rel)
                if mode == S_IFDIR { try walk(rel) } else if mode == S_IFREG { out[rel] = st }
            }
        }
        try walk("")
        return out
    }

    public func changes(cache: HashCache = HashCache(), away: Set<String> = [], marked: Set<String> = []) throws -> Scan {
        try checkFolders()
        let m = try loadManifest()
        let out = try diff(m, cache: cache, away: away, marked: marked)
        // The drive could have been unplugged halfway through the scan.
        try checkFolders()
        return out
    }

    func diff(_ m: Manifest, cache: HashCache, away: Set<String>, marked: Set<String> = []) throws -> Scan {
        try seen?.start(m, project)
        let files = try scan(), had = seen?.all() ?? [:], follow = toFollow(m), leaving = Set(follow.values), away = away.union(m.follow(away))
        var out = Scan(changes: [], manifest: m), same: [String: SeenList.Base] = [:]
        for (path, st) in files {
            if leaving.contains(path) { continue }
            guard let rec = m.files[path], !rec.deleted else {
                let c = Change(path: path, kind: .added, size: st.size, modified: st.date, rev: 0)
                if m.files[path] != nil, had[path] != nil { out.gone.append(c) } else { out.changes.append(c) }
                continue
            }
            if marked.contains(path) { out.changes.append(Change(path: path, kind: .deleted, size: st.size, modified: st.date, marked: true, rev: rec.rev)); continue }
            let base = had[path], now = SeenList.Base(hash: rec.hash, size: st.size, mtime: st.mtime)
            if rec.size == st.size, rec.mtime == st.mtime { same[path] = now; continue }
            var behind = false
            if let base, base.hash != rec.hash, base.size == st.size, base.mtime == st.mtime { behind = true }
            else if rec.size == st.size || base?.size == st.size || rec.older.contains(where: { $0.size == st.size }) {
                let h = try cache.hash(path, st) { try Self.hash(source.appendingPathComponent(path)) }
                if h == rec.hash { same[path] = now; continue }
                behind = base.map { $0.hash != rec.hash && $0.hash == h } == true || rec.older.contains { $0.hash == h }
            }
            out.changes.append(Change(path: path, kind: .updated, size: st.size, modified: st.date, behind: behind, clash: !behind && seen != nil && base?.hash != rec.hash, rev: rec.rev))
        }
        for (path, rec) in m.files where !rec.deleted && files[path] == nil && !isIgnored(path) && (marked.contains(path) || !away.contains(path)) {
            if let a = follow[path], let st = files[a] { out.moving.append(Change(path: path, kind: .updated, size: st.size, modified: st.date, rev: rec.rev, from: a)); continue }
            if seen != nil, had[path] == nil, !marked.contains(path) { out.fresh.append(path); continue }
            out.changes.append(Change(path: path, kind: .deleted, size: rec.size, modified: Date(timeIntervalSince1970: Double(rec.mtime) / 1e9), marked: marked.contains(path), here: false, rev: rec.rev))
        }
        out.changes = try pairMoves(out.changes, m, had, cache)
        guard Self.isDir(project.source) else { throw DepotError.sourceMissing(project.source) }
        try seen?.change { l in
            l.merge(same) { $1 }
            for p in had.keys where files[p] == nil && m.files[p]?.deleted != false { l[p] = nil }
        }
        let order = { (a: String, b: String) in a.localizedStandardCompare(b) == .orderedAscending }
        out.changes.sort { order($0.path, $1.path) }; out.moving.sort { order($0.path, $1.path) }; out.gone.sort { order($0.path, $1.path) }; out.fresh.sort(by: order)
        return out
    }

    // MARK: Copying

    static func hash(_ url: URL, _ tick: (Int64) throws -> Void = { _ in }) throws -> String {
        let f = try FileHandle(forReadingFrom: url); defer { try? f.close() }
        var h = SHA256()
        while try autoreleasepool(invoking: {
            guard let d = try f.read(upToCount: 4 << 20), !d.isEmpty else { return false }
            h.update(data: d); try tick(Int64(d.count)); return true
        }) {}
        return h.finalize().map { String(format: "%02x", $0) }.joined()
    }

    /// Copies, then reads the copy back to confirm it matches. Returns the content hash.
    static func verifiedCopy(_ from: URL, _ to: URL, tick: (Int64) throws -> Void) throws -> String {
        FileManager.default.createFile(atPath: to.path, contents: nil)
        let input = try FileHandle(forReadingFrom: from); defer { try? input.close() }
        let output = try FileHandle(forWritingTo: to); defer { try? output.close() }
        var h = SHA256()
        while try autoreleasepool(invoking: {
            guard let d = try input.read(upToCount: 4 << 20), !d.isEmpty else { return false }
            h.update(data: d); try output.write(contentsOf: d); try tick(Int64(d.count)); return true
        }) {}
        try output.synchronize()
        let digest = h.finalize().map { String(format: "%02x", $0) }.joined()
        guard try hash(to) == digest else { throw DepotError.copyMismatch }
        return digest
    }

    static func setMtime(_ url: URL, _ ns: Int64) {
        var t = [timespec(tv_sec: Int(ns / 1_000_000_000), tv_nsec: Int(ns % 1_000_000_000))]
        t.append(t[0])
        utimensat(AT_FDCWD, url.path, t, 0)
    }

    static func makeParent(_ url: URL) throws {
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
    }

    static func free(_ url: URL) -> URL {
        var u = url, n = 2
        let ext = url.pathExtension, base = url.deletingPathExtension()
        while FileManager.default.fileExists(atPath: u.path) {
            u = URL(fileURLWithPath: base.path + " \(n)" + (ext.isEmpty ? "" : "." + ext)); n += 1
        }
        return u
    }

    static func labelled(_ path: String, _ label: String) -> String {
        let p = path as NSString, ext = p.pathExtension
        return ext.isEmpty ? "\(path) (\(label))" : "\(p.deletingPathExtension) (\(label)).\(ext)"
    }

    // MARK: Submit

    /// A delete moves the submitted copy and its older versions to "Deleted". If the file is still on this Mac, it goes to the Trash.
    public func submit(_ chosen: [Change], note: String, by: String? = nil, now: Date = Date(), remove: (URL) throws -> Void = Engine.toTrash,
                       progress: (SubmitProgress) -> Void = { _ in },
                       isCancelled: () -> Bool = { false }) throws -> SubmitOutcome {
        try checkFolders()
        var m = try loadManifest()
        let fm = FileManager.default
        let incoming = meta.appendingPathComponent("incoming")
        for d in [current, old, incoming] { try fm.createDirectory(at: d, withIntermediateDirectories: true) }
        try save(m)

        let total = chosen.reduce(Int64(0)) { $0 + ($1.kind == .deleted ? 0 : $1.size) }
        var done: Int64 = 0
        var files: [SubmittedFile] = [], failures: [(String, String)] = [], cancelled = false, purge: [(String, URL)] = [], bury: [(String, URL)] = []
        let number = (m.submits.last?.number ?? 0) + 1
        var lastSave = Date()

        func record() -> Submit { Submit(number: number, date: now, note: note, files: files, by: by) }
        func checkpoint() throws {
            guard !files.isEmpty else { return }
            if m.submits.last?.number == number { m.submits.removeLast() }
            m.submits.append(record())
            try save(m)
            lastSave = Date()
        }

        for change in chosen {
            if isCancelled() { cancelled = true; break }
            // Stop if a drive disappears, rather than failing every remaining file.
            do { try checkFolders() } catch { failures.append((change.path, error.localizedDescription)); break }
            let start = done
            do {
                let src = source.appendingPathComponent(change.path)
                let dst = current.appendingPathComponent(change.path)
                if change.kind == .deleted {
                    guard change.marked || !fm.fileExists(atPath: src.path) else { throw DepotError.changedWhileCopying }
                    guard var rec = m.files[change.path], !rec.deleted else { continue }
                    try Self.checkRev(change, m)
                    if change.marked { purge.append((change.path, src)) }
                    bury += stored(change.path, rec).map { (change.path, $0) }
                    rec.deleted = true; rec.trashed = now
                    m.files[change.path] = rec
                    try? seen?.forget([change.path])
                    files.append(SubmittedFile(path: change.path, kind: .deleted, rev: rec.rev, size: rec.size))
                } else if let a = change.from, try isMoved(change, m, { n in
                    if isCancelled() { throw DepotError.cancelled }
                    done += n
                    progress(SubmitProgress(path: change.path, doneBytes: min(done, total), totalBytes: total))
                }), try moveStored(a, change.path, m.files[a]!.hash) {
                    if let r = m.files[change.path], r.trashed != nil { purge += stored(change.path, r).map { (change.path, inBin($0)) } }
                    let rec = m.move(a, change.path, now)
                    noteMoved(a, change.path, rec.hash)
                    files.append(SubmittedFile(path: change.path, kind: .updated, rev: rec.rev, size: rec.size, from: a))
                    done = start + change.size
                } else {
                    done = start
                    if change.from == nil { try Self.checkRev(change, m) }
                    let kind = change.from == nil ? change.kind : .added   // it turned out to be another file
                    let tmp = incoming.appendingPathComponent(UUID().uuidString)
                    defer { try? fm.removeItem(at: tmp) }   // only ever our own half-finished copy
                    let before = try Self.stat(src.path).0
                    let digest = try Self.verifiedCopy(src, tmp) { n in
                        if isCancelled() { throw DepotError.cancelled }
                        done += n
                        progress(SubmitProgress(path: change.path, doneBytes: min(done, total), totalBytes: total))
                    }
                    guard try Self.stat(src.path).0 == before else { throw DepotError.changedWhileCopying }
                    Self.setMtime(tmp, before.mtime)
                    try Self.makeParent(dst)
                    var rec = m.files[change.path]
                        ?? FileRecord(rev: 0, size: 0, mtime: 0, hash: "", date: now, deleted: true, older: [])
                    if !rec.deleted {
                        try archive(&rec, change.path, dst, now)
                        m.files[change.path] = rec   // still tracked if the next step fails
                    } else if rec.trashed != nil {   // a new file with an old name
                        purge += stored(change.path, rec).map { (change.path, inBin($0)) }
                        rec.older = []; rec.trashed = nil
                    }
                    if fm.fileExists(atPath: dst.path) {
                        // Something not put there by a recorded submit: keep it, out of the way.
                        let spare = Self.free(old.appendingPathComponent(Self.labelled(change.path, "unrecorded")))
                        try Self.makeParent(spare); try fm.moveItem(at: dst, to: spare)
                    }
                    try fm.moveItem(at: tmp, to: dst)
                    rec.rev += 1; rec.size = before.size; rec.mtime = before.mtime
                    rec.hash = digest; rec.date = now; rec.deleted = false
                    m.files[change.path] = rec
                    seen?.set(change.path, digest, before)
                    files.append(SubmittedFile(path: change.path, kind: kind, rev: rec.rev, size: rec.size))
                    done = start + change.size
                }
                if Date().timeIntervalSince(lastSave) > 2 { try checkpoint() }
            } catch DepotError.cancelled {
                cancelled = true; break
            } catch {
                done = start + (change.kind == .deleted ? 0 : change.size)
                failures.append((change.path, error.localizedDescription))
            }
        }
        try checkpoint()
        // Trim old versions only after the new state is safely written.
        if !files.isEmpty {
            for (path, u) in bury where fm.fileExists(atPath: u.path) {
                do { try move(toBin: u) } catch { failures.append((path, error.localizedDescription)) }
            }
            for (path, u) in purge where fm.fileExists(atPath: u.path) {
                do { try remove(u) } catch { failures.append((path, error.localizedDescription)) }
            }
            for f in files { trim(&m, f.path) }
            emptyBin(&m, now, remove)
            try save(m)
        }
        return SubmitOutcome(submit: files.isEmpty ? nil : record(), failures: failures, cancelled: cancelled)
    }

    /// Moves the submitted copy along. False when there is none to move.
    private func moveStored(_ a: String, _ b: String, _ hash: String) throws -> Bool {
        let x = current.appendingPathComponent(a), y = current.appendingPathComponent(b), fm = FileManager.default
        guard fm.fileExists(atPath: x.path) else { return try fm.fileExists(atPath: y.path) && Self.hash(y) == hash }   // moved just before a crash
        try Self.makeParent(y)
        if fm.fileExists(atPath: y.path), !Self.isSameFile(x.path, y.path) {
            let spare = Self.free(old.appendingPathComponent(Self.labelled(b, "unrecorded")))
            try Self.makeParent(spare); try fm.moveItem(at: y, to: spare)
        }
        guard rename(x.path, y.path) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        return true
    }

    /// Someone else may have submitted the same file since the list was made.
    static func checkRev(_ c: Change, _ m: Manifest) throws {
        let rec = m.files[c.path], now = rec.map { $0.deleted ? 0 : $0.rev } ?? 0
        guard c.rev < 0 || c.rev == now else { throw DepotError.newerInDrive(m.lastBy(c.path)) }
    }

    /// Every submitted copy of a file, latest first.
    private func stored(_ path: String, _ rec: FileRecord) -> [URL] {
        [current.appendingPathComponent(path)] + rec.older.map { old.appendingPathComponent($0.archived) }
    }
    private func inBin(_ u: URL) -> URL { bin.appendingPathComponent(String(u.path.dropFirst(store.path.count + 1))) }
    private func move(toBin u: URL) throws {
        let to = inBin(u), fm = FileManager.default
        try Self.makeParent(to)
        if fm.fileExists(atPath: to.path) { try fm.moveItem(at: to, to: Self.free(to)) }   // from an earlier delete of the same name
        try fm.moveItem(at: u, to: to)
    }
    /// After 30 days a deleted file and all its versions go to the Trash. Anything that can't be moved is tried again next time.
    private func emptyBin(_ m: inout Manifest, _ now: Date, _ remove: (URL) throws -> Void) {
        for (path, rec) in m.files where rec.deleted && rec.trashed != nil && rec.daysLeft(now) == 0 {
            var ok = true
            for u in stored(path, rec).map(inBin) where FileManager.default.fileExists(atPath: u.path) {
                do { try remove(u) } catch { ok = false }
            }
            if ok { m.files[path]!.older = []; m.files[path]!.trashed = nil }
        }
    }

    /// Undoes a delete, then copies the latest version to the project folder.
    public func bringBack(_ paths: [String], away: AwayList, now: Date = Date(), progress: @escaping @Sendable (SubmitProgress) -> Void = { _ in }) async throws -> TransferOutcome {
        try checkFolders()
        var m = try loadManifest(), back: [SubmittedFile] = [], out = TransferOutcome()
        let fm = FileManager.default
        for p in paths {
            do {
                guard var rec = m.files[p], rec.canBringBack else { throw DepotError.versionGone }
                func dig(_ u: URL) throws -> Bool {
                    if fm.fileExists(atPath: u.path) { return true }
                    guard fm.fileExists(atPath: inBin(u).path) else { return false }
                    try Self.makeParent(u); try fm.moveItem(at: inBin(u), to: u); return true
                }
                guard try dig(current.appendingPathComponent(p)) else {
                    // Removed from the bin by hand: stop offering it.
                    m.files[p]!.older = []; m.files[p]!.trashed = nil; try save(m)
                    throw DepotError.binEmptied
                }
                rec.older = try rec.older.filter { try dig(old.appendingPathComponent($0.archived)) }
                rec.deleted = false; rec.trashed = nil; m.files[p] = rec
                back.append(SubmittedFile(path: p, kind: .added, rev: rec.rev, size: rec.size))
            } catch { out.failures.append((p, error.localizedDescription)) }
        }
        guard !back.isEmpty else { return out }
        m.submits.append(Submit(number: (m.submits.last?.number ?? 0) + 1, date: now, note: "Brought back \(back.count == 1 ? "a deleted file" : "\(back.count) deleted files")", files: back))
        try save(m)
        var got = try await get(back.map(\.path), away: away, progress: progress)
        got.failures = out.failures + got.failures
        return got
    }

    private func archive(_ rec: inout FileRecord, _ path: String, _ dst: URL, _ now: Date) throws {
        // Missing means someone removed it from Drive by hand: there is nothing left to keep.
        guard FileManager.default.fileExists(atPath: dst.path) else { return }
        let target = Self.free(old.appendingPathComponent(Self.labelled(path, "v\(rec.rev)")))
        try Self.makeParent(target)
        try FileManager.default.moveItem(at: dst, to: target)
        let rel = String(target.path.dropFirst(old.path.count + 1))
        rec.older.append(Revision(rev: rec.rev, date: rec.date, size: rec.size, hash: rec.hash, archived: rel))
    }

    /// Versions over the limit go to the Trash. If that isn't possible they stay where they are.
    private func trim(_ m: inout Manifest, _ path: String) {
        guard var rec = m.files[path] else { return }
        while rec.older.count > max(1, project.keepVersions) {
            let url = old.appendingPathComponent(rec.older[0].archived)
            if FileManager.default.fileExists(atPath: url.path) {
                do { try FileManager.default.trashItem(at: url, resultingItemURL: nil) } catch { break }
            }
            rec.older.removeFirst()
        }
        m.files[path] = rec
    }

    // MARK: Restore

    public func location(of path: String, rev: Int, in m: Manifest) -> URL? {
        guard let (path, rev) = m.trace(path, rev), let rec = m.files[path] else { return nil }
        let live = current.appendingPathComponent(path)
        if rec.rev == rev && !rec.deleted && FileManager.default.fileExists(atPath: live.path) { return live }
        return rec.older.last { $0.rev == rev }.map { old.appendingPathComponent($0.archived) }
    }

    /// Puts a version back in the project folder. Never replaces a file that is already there.
    /// `at` is where the file is now, when it was moved but not submitted yet.
    public func restore(_ path: String, rev: Int, at: String? = nil) throws -> URL {
        try checkFolders()
        let m = try loadManifest()
        guard let (path, rev) = m.trace(path, rev) else { throw DepotError.versionGone }
        guard let from = location(of: path, rev: rev, in: m), FileManager.default.fileExists(atPath: from.path)
        else { throw DepotError.versionGone }
        var to = source.appendingPathComponent(at ?? path)
        if FileManager.default.fileExists(atPath: to.path) {
            to = Self.free(source.appendingPathComponent(Self.labelled(at ?? path, "restored v\(rev)")))
        }
        try Self.makeParent(to)
        let tmp = to.deletingLastPathComponent().appendingPathComponent(".\(UUID().uuidString).tmp")
        defer { try? FileManager.default.removeItem(at: tmp) }
        let digest = try Self.verifiedCopy(from, tmp) { _ in }
        let rec = m.files[path]!
        let expected = rec.older.last { $0.rev == rev }?.hash ?? rec.hash
        guard digest == expected else { throw DepotError.copyMismatch }
        try FileManager.default.moveItem(at: tmp, to: to)
        return to
    }
}
