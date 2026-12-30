import CryptoKit
import Foundation

/// A saved list of paths. Depot keeps two: files removed from the workspace, and files marked for delete.
/// If either is ever lost, its files just show as they are on the Mac and wait for a decision.
public final class AwayList: @unchecked Sendable {
    private let file: URL, lock = NSLock()
    private var set: Set<String>
    public init(_ file: URL) {
        self.file = file
        set = (try? JSONDecoder().decode(Set<String>.self, from: Data(contentsOf: file))) ?? []
    }
    public var paths: Set<String> { lock.lock(); defer { lock.unlock() }; return set }
    private func change(_ f: (inout Set<String>) -> Void) throws {
        lock.lock(); defer { lock.unlock() }
        var n = set; f(&n)
        guard n != set else { return }
        try JSONEncoder().encode(n).write(to: file, options: .atomic)
        set = n
    }
    public func insert(_ p: [String]) throws { try change { $0.formUnion(p) } }
    public func remove(_ p: [String]) throws { try change { $0.subtract(p) } }
}

/// The submitted version of each file that this computer last had. It tells a file that is new from another computer apart from one deleted here,
/// and an edit made here apart from a copy that is only out of date.
public final class SeenList: @unchecked Sendable {
    struct Base: Codable, Equatable { var hash: String; var size: Int64; var mtime: Int64 }
    private let file: URL, lock = NSLock()
    private var items: [String: Base], started: Bool
    public init(_ file: URL) {
        self.file = file
        let d = try? JSONDecoder().decode([String: Base].self, from: Data(contentsOf: file))
        items = d ?? [:]; started = d != nil
    }
    func all() -> [String: Base] { lock.lock(); defer { lock.unlock() }; return items }
    func change(_ f: (inout [String: Base]) -> Void) throws {
        lock.lock(); defer { lock.unlock() }
        var n = items; f(&n)
        guard n != items || !started else { return }
        try JSONEncoder().encode(n).write(to: file, options: .atomic)
        items = n; started = true
    }
    /// A project from before this list existed: this computer had everything in it.
    func start(_ m: Manifest, _ p: Project) throws {
        lock.lock(); let go = !started; lock.unlock()
        guard go else { return }
        try change { l in if p.hasSubmitted { for (k, r) in m.files where !r.deleted { l[k] = Base(hash: r.hash, size: r.size, mtime: r.mtime) } } }
    }
    func set(_ path: String, _ hash: String, _ st: FileStat) { try? change { $0[path] = Base(hash: hash, size: st.size, mtime: st.mtime) } }
    /// With this, a file another computer deleted counts as a new one.
    public func forget(_ paths: [String]) throws { try change { l in paths.forEach { l[$0] = nil } } }
}

public struct TransferOutcome: Sendable {
    public var done: [String] = []
    public var failures: [(path: String, message: String)] = []
    public var cancelled = false
}
struct Transfer { var queue: [String] = [], out = TransferOutcome(), fatal: DriveError? }

extension Engine {
    @Sendable public static func toTrash(_ u: URL) throws { try FileManager.default.trashItem(at: u, resultingItemURL: nil) }

    func checkSpace(_ need: Int64) throws {
        let v = try? source.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey, .volumeAvailableCapacityKey])
        // External drives report 0 for the first of these.
        let have = max(v?.volumeAvailableCapacityForImportantUsage ?? 0, Int64(v?.volumeAvailableCapacity ?? 0))
        if have > 0, have < need + 200_000_000 { throw DepotError.noSpace(need, have) }
    }

    /// Fetches into a hidden file, checks it, then puts it in place with its original date.
    /// Without `replace`, the only file it replaces is an earlier submitted version. Whatever it replaces goes to the Trash.
    func place(_ path: String, _ rec: FileRecord, replace: Bool = false, remove: (URL) throws -> Void, fetch: (URL) async throws -> Void) async throws {
        let to = source.appendingPathComponent(path)
        let tmp = to.deletingLastPathComponent().appendingPathComponent(".\(UUID().uuidString).tmp")
        var seen: FileStat?
        if FileManager.default.fileExists(atPath: to.path) {
            seen = try Self.stat(to.path).0
            let h = try Self.hash(to)
            if h == rec.hash { seen.map { self.seen?.set(path, h, $0) }; return }
            guard replace || rec.older.contains(where: { $0.hash == h }) else { throw DepotError.alreadyHere }
        }
        try Self.makeParent(to)
        defer { try? FileManager.default.removeItem(at: tmp) }
        try await fetch(tmp)
        guard try Self.hash(tmp) == rec.hash else { throw DepotError.copyMismatch }
        Self.setMtime(tmp, rec.mtime)
        if let seen, FileManager.default.fileExists(atPath: to.path) {
            guard try Self.stat(to.path).0 == seen else { throw DepotError.alreadyHere }
            try remove(to)
        }
        // moveItem refuses if something appeared there meanwhile.
        try FileManager.default.moveItem(at: tmp, to: to)
        if let st = try? Self.stat(to.path).0 { self.seen?.set(path, rec.hash, st) }
    }

    /// Reads the whole local file and confirms it is exactly what was submitted.
    func confirmLocal(_ path: String, _ rec: FileRecord) throws -> (stat: FileStat, sha: String, md5: String) {
        let u = source.appendingPathComponent(path), st = try Self.stat(u.path).0
        let f = try FileHandle(forReadingFrom: u); defer { try? f.close() }
        var a = SHA256(), b = Insecure.MD5()
        while try autoreleasepool(invoking: {
            guard let d = try f.read(upToCount: 4 << 20), !d.isEmpty else { return false }
            a.update(data: d); b.update(data: d); return true
        }) {}
        let sha = a.finalize().map { String(format: "%02x", $0) }.joined()
        guard st.size == rec.size, sha == rec.hash else { throw DepotError.notSubmitted }
        return (st, sha, b.finalize().map { String(format: "%02x", $0) }.joined())
    }

    /// Listed as away first, so stopping halfway can never look like a delete.
    func dropLocal(_ path: String, _ seen: FileStat, away: AwayList, remove: (URL) throws -> Void) throws {
        let u = source.appendingPathComponent(path)
        try away.insert([path])
        do {
            guard try Self.stat(u.path).0 == seen else { throw DepotError.notSubmitted }
            try remove(u)
        } catch { try? away.remove([path]); throw error }
    }

    // MARK: The same two actions when submits go to a folder

    /// With `replace` this is a revert: edits that aren't submitted go to the Trash.
    public func get(_ paths: [String], away: AwayList, replace: Bool = false, remove: (URL) throws -> Void = Engine.toTrash, progress: @escaping @Sendable (SubmitProgress) -> Void = { _ in }) async throws -> TransferOutcome {
        try checkFolders()
        let m = try loadManifest()
        let list = paths.filter { m.files[$0].map { !$0.deleted } ?? false }
        let follow = toFollow(m)
        let total = list.reduce(Int64(0)) { $0 + (follow[$1] == nil ? m.files[$1]!.size : 0) }
        try checkSpace(total)
        let meter = Meter(total: total, progress)
        var out = TransferOutcome()
        for p in list {
            if Task.isCancelled { out.cancelled = true; break }
            do {
                try checkFolders()
                let rec = m.files[p]!, from = current.appendingPathComponent(p)
                if let a = follow[p], try self.follow(a, p, rec) { out.done.append(p); continue }
                var got: Int64 = 0
                try await place(p, rec, replace: replace, remove: remove) { tmp in _ = try Self.verifiedCopy(from, tmp) { try Task.checkCancellation(); got += $0; meter.set(p, got) } }
                out.done.append(p)
            } catch is CancellationError { out.cancelled = true; break } catch { out.failures.append((p, error.localizedDescription)) }
        }
        try away.remove(out.done)
        return out
    }

    public func keepOnlyStored(_ paths: [String], away: AwayList, remove: (URL) throws -> Void = Engine.toTrash,
                               progress: @escaping @Sendable (SubmitProgress) -> Void = { _ in }) throws -> TransferOutcome {
        try checkFolders()
        let m = try loadManifest(), meter = Meter(total: paths.reduce(Int64(0)) { $0 + (m.files[$1]?.size ?? 0) }, progress)
        var out = TransferOutcome()
        for p in paths {
            if Task.isCancelled { out.cancelled = true; break }
            do {
                try checkFolders()
                guard let rec = m.files[p], !rec.deleted else { throw DepotError.notSubmitted }
                let sums = try confirmLocal(p, rec), stored = current.appendingPathComponent(p)
                guard FileManager.default.fileExists(atPath: stored.path), try Self.hash(stored) == rec.hash else { throw DepotError.storedCopyMissing }
                try dropLocal(p, sums.stat, away: away, remove: remove)
                meter.set(p, rec.size); out.done.append(p)
            } catch { out.failures.append((p, error.localizedDescription)) }
        }
        return out
    }
}
