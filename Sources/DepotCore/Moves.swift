import Foundation

/// Where a file went from this path, so its older versions can still be found under the old name.
/// Versions up to `rev` are now at `to`, numbered `add` higher.
public struct Moved: Codable, Hashable, Sendable {
    public var to: String, rev: Int, add: Int
}

func folder(_ path: String) -> String { (path as NSString).deletingLastPathComponent }
func leaf(_ path: String) -> String { (path as NSString).lastPathComponent }

extension Change {
    /// Same folder, new name.
    public var renamed: Bool { from.map { folder($0) == folder(path) } ?? false }
}
extension SubmittedFile {
    public var renamed: Bool { from.map { folder($0) == folder(path) } ?? false }
}

extension Manifest {
    func isLive(_ p: String) -> Bool { files[p].map { !$0.deleted } ?? false }

    /// Where a file that was here is now. Nil when it was not moved, or is gone.
    public func now(_ path: String) -> String? {
        var p = path
        for _ in 0..<100 {
            guard let r = files[p] else { return nil }
            if !r.deleted { return p == path ? nil : p }
            guard r.trashed == nil, let m = r.moved, r.rev == m.rev else { return nil }
            p = m.to
        }
        return nil
    }

    /// Where a version that was submitted as `path` is kept now.
    public func trace(_ path: String, _ rev: Int) -> (path: String, rev: Int)? {
        var p = path, n = rev
        for _ in 0..<100 {
            guard let r = files[p] else { return nil }
            if r.trashed == nil, (r.rev == n && !r.deleted) || r.older.contains(where: { $0.rev == n }) { return (p, n) }
            guard let m = r.moved, n <= m.rev else { return nil }
            p = m.to; n += m.add
        }
        return nil
    }

    /// Records a move. The version number stays, unless other files had this path before: then it goes on from theirs, so no number ever means two things.
    mutating func move(_ a: String, _ b: String, _ now: Date) -> FileRecord {
        var r = files[a]!; let old = files[b], from = r
        var add = old?.rev ?? 0, p = b
        if from.moved == nil, old?.moved?.rev == old?.rev { for _ in 0..<100 { guard let m = files[p]?.moved, m.add == 0 else { break }; p = m.to; if p == a { add = 0; break } } }
        r.rev += add; r.moved = add == 0 ? nil : old?.moved
        for i in r.older.indices { r.older[i].rev += add }
        files[b] = r
        files[a] = FileRecord(rev: from.rev, size: from.size, mtime: from.mtime, hash: from.hash, date: now, deleted: true, older: [], moved: Moved(to: b, rev: from.rev, add: add))
        return r
    }

    /// Files kept only in Drive stay so when another computer moves them.
    public func follow(_ away: Set<String>) -> [String] { away.compactMap { isLive($0) ? nil : now($0) } }
}

extension Engine {
    /// The same file under two spellings, on a disk that ignores capitals.
    static func isSameFile(_ a: String, _ b: String) -> Bool {
        var x = Darwin.stat(), y = Darwin.stat()
        return lstat(a, &x) == 0 && lstat(b, &y) == 0 && x.st_dev == y.st_dev && x.st_ino == y.st_ino
    }
    static func isThere(_ p: String) -> Bool { FileManager.default.fileExists(atPath: p) }

    /// Finds files that are gone from one place and in another with the same contents.
    /// The same size and date is enough for the list, when only one file fits. Everything is read and compared before it is submitted.
    func pairMoves(_ list: [Change], _ m: Manifest, _ had: [String: SeenList.Base], _ cache: HashCache) throws -> [Change] {
        let gone = list.filter { $0.kind == .deleted && !$0.marked && !$0.here }
        guard !gone.isEmpty else { return list }
        let bySize = Dictionary(grouping: gone, by: \.size), new = list.filter { $0.kind == .added && bySize[$0.size] != nil }
        guard !new.isEmpty else { return list }
        struct Print: Hashable { var size: Int64, mtime: Int64 }
        let stats = try Dictionary(uniqueKeysWithValues: new.map { ($0.path, try Self.stat(source.path + "/" + $0.path).0) })
        var olds: [Print: [String]] = [:], news: [Print: [String]] = [:]
        for g in gone { for t in Set([m.files[g.path]!.mtime, had[g.path].flatMap { $0.hash == m.files[g.path]!.hash ? $0.mtime : nil } ?? m.files[g.path]!.mtime]) { olds[Print(size: g.size, mtime: t), default: []].append(g.path) } }
        for (p, s) in stats { news[Print(size: s.size, mtime: s.mtime), default: []].append(p) }
        var left = Set(gone.map(\.path)), pairs: [String: String] = [:]
        func pair(_ b: String, _ a: String) { pairs[b] = a; left.remove(a) }

        var read: [Change] = []
        for c in new {
            let k = Print(size: c.size, mtime: stats[c.path]!.mtime)
            if c.size > 0, let a = olds[k], a.count == 1, news[k]!.count == 1, left.contains(a[0]) { pair(c.path, a[0]) } else { read.append(c) }
        }
        var waiting: [String: [String]] = [:]
        for c in read where bySize[c.size]!.contains(where: { left.contains($0.path) }) {
            // A file that can't be read now is simply a new one.
            guard let h = try? cache.hash(c.path, stats[c.path]!, { try Self.hash(source.appendingPathComponent(c.path)) }) else { continue }
            waiting[h, default: []].append(c.path)
        }
        let byHash = Dictionary(grouping: left, by: { m.files[$0]!.hash })
        for (h, bs) in waiting {
            // Several files with the same contents: the same name wins, then the same folder, then alphabetical order.
            var bs = bs.sorted(), olds = (byHash[h] ?? []).sorted()
            func take(_ fits: (String, String) -> Bool) {
                for b in bs { if let i = olds.firstIndex(where: { fits($0, b) }) { pair(b, olds.remove(at: i)); bs.removeAll { $0 == b } } }
            }
            take { leaf($0) == leaf($1) }
            if m.files[olds.first ?? ""]?.size ?? 0 > 0 { take { folder($0) == folder($1) }; take { _, _ in true } }   // empty files are all the same
        }
        guard !pairs.isEmpty else { return list }
        let used = Set(pairs.values)
        return list.compactMap { c in
            if used.contains(c.path), c.kind == .deleted { return nil }
            guard let a = pairs[c.path] else { return c }
            var c = c; c.kind = .updated; c.from = a; c.rev = m.files[a]!.rev; return c
        }
    }

    /// Files another computer moved, whose copy is still in the old place here. New place first.
    func toFollow(_ m: Manifest) -> [String: String] {
        guard let had = seen?.all() else { return [:] }
        var out: [String: String] = [:]
        for a in had.keys.sorted() where m.files[a]?.deleted == true {
            if let b = m.now(a), had[b] == nil, out[b] == nil, Self.isThere(source.path + "/" + a), !Self.isThere(source.path + "/" + b) || Self.isSameFile(source.path + "/" + a, source.path + "/" + b) { out[b] = a }
        }
        return out
    }

    /// Moves a file inside the project folder. Never replaces anything. `tidy` also removes folders this leaves empty.
    func moveLocal(_ a: String, _ b: String, tidy: Bool) throws {
        let x = source.appendingPathComponent(a), y = source.appendingPathComponent(b), fm = FileManager.default
        guard !Self.isThere(y.path) || Self.isSameFile(x.path, y.path) else { throw DepotError.placeTaken }
        // A folder renamed only in its capitals is still the same folder on most Macs, so it needs its own rename.
        var p = source.path, q = p
        for (i, j) in zip(folder(a).split(separator: "/"), folder(b).split(separator: "/")) {
            p += "/" + i; q += "/" + j
            if i == j { continue }
            guard i.lowercased() == j.lowercased(), Self.isSameFile(p, q) else { break }
            _ = rename(p, q); p = q
        }
        try Self.makeParent(y)
        guard rename(x.path, y.path) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        guard tidy else { return }
        var d = folder(a)
        while !d.isEmpty, let c = try? fm.contentsOfDirectory(atPath: source.path + "/" + d), c.isEmpty, rmdir(source.path + "/" + d) == 0 { d = folder(d) }
    }

    /// Moves this computer's copy to where another one moved it. An edited file keeps its edits.
    /// True when that is all there is to do, false when the file in the new place still has to be brought up to date.
    func follow(_ a: String, _ b: String, _ rec: FileRecord) throws -> Bool {
        let was = seen?.all()[a]
        try moveLocal(a, b, tidy: true)
        try seen?.change { $0[a] = nil; $0[b] = was }
        guard let was else { return false }
        if was.hash == rec.hash { return true }
        let st = try Self.stat(source.path + "/" + b).0
        if st.size == was.size, st.mtime == was.mtime { return false }
        return try Self.hash(source.appendingPathComponent(b)) != was.hash
    }

    /// Undoes moves that weren't submitted: each file goes back to its old folder and name.
    public func moveBack(_ list: [Change]) -> TransferOutcome {
        var out = TransferOutcome()
        for c in list {
            guard let a = c.from else { continue }
            do { try moveLocal(c.path, a, tidy: false); out.done.append(c.path) } catch { out.failures.append((c.path, error.localizedDescription)) }
        }
        return out
    }

    /// Whether a file listed as moved really is the submitted one. False: treat it as a new file.
    func isMoved(_ c: Change, _ m: Manifest, _ tick: (Int64) throws -> Void) throws -> Bool {
        guard let a = c.from, let rec = m.files[a], !rec.deleted, c.rev < 0 || rec.rev == c.rev else { throw DepotError.newerInDrive(m.lastBy(c.from ?? c.path)) }
        guard !m.isLive(c.path) else { throw DepotError.newerInDrive(m.lastBy(c.path)) }
        let x = source.path + "/" + a, y = source.path + "/" + c.path
        guard !Self.isThere(x) || Self.isSameFile(x, y) else { return false }
        let st = try Self.stat(y).0
        guard st.size == rec.size else { return false }
        let h = try Self.hash(URL(fileURLWithPath: y), tick)
        guard try Self.stat(y).0 == st else { throw DepotError.changedWhileCopying }
        return h == rec.hash
    }
    func noteMoved(_ a: String, _ b: String, _ hash: String) {
        guard let st = try? Self.stat(source.path + "/" + b).0 else { return }
        try? seen?.change { $0[a] = nil; $0[b] = SeenList.Base(hash: hash, size: st.size, mtime: st.mtime) }
    }
}
