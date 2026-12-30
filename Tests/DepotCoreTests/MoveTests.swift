import XCTest
@testable import DepotCore

/// Files moved or renamed, on two computers with the pretend Drive, and with a plain submit folder.
final class MoveTests: XCTestCase {
    typealias PC = FleetTests.PC
    var root: URL!, server: Process!, base: URL!, home: PC!, office: PC!
    override func setUp() async throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("depot-move-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        server = Process(); let out = Pipe()
        server.executableURL = URL(fileURLWithPath: "/usr/bin/python3")
        server.arguments = [URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().path + "/fake_drive.py"]
        server.standardOutput = out; try server.run()
        base = URL(string: "http://127.0.0.1:" + String(decoding: out.fileHandleForReading.availableData, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines))!
        home = PC("Home Mac", root, base); office = PC("Office PC", root, base)
        try await post("_fault", ["many": true])
    }
    override func tearDown() { server?.terminate(); try? FileManager.default.removeItem(at: root) }
    func post(_ path: String, _ f: [String: Any]) async throws {
        var r = URLRequest(url: base.appendingPathComponent(path)); r.httpMethod = "POST"; r.httpBody = try JSONSerialization.data(withJSONObject: f)
        _ = try await URLSession.shared.data(for: r)
    }
    struct Tree: Decodable { var live: [String]; var trashed: [String] }
    func tree() async throws -> Tree { try JSONDecoder().decode(Tree.self, from: try await URLSession.shared.data(from: base.appendingPathComponent("_tree")).0) }
    func current() async throws -> [String] { try await tree().live.compactMap { $0.hasPrefix("Depot/Shoot/Current/") ? String($0.dropFirst(20)) : nil } }
    func shift(_ pc: PC, _ a: String, _ b: String) throws { try Self.shift(pc.work, a, b) }
    static func shift(_ work: URL, _ a: String, _ b: String) throws {
        let to = work.appendingPathComponent(b); try FileManager.default.createDirectory(at: to.deletingLastPathComponent(), withIntermediateDirectories: true)
        guard rename(work.appendingPathComponent(a).path, to.path) == 0 else { throw POSIXError(.EIO) }
    }
    func there(_ pc: PC, _ p: String) -> Bool { FileManager.default.fileExists(atPath: pc.work.appendingPathComponent(p).path) }
    func say(_ s: Scan) -> [String] { s.changes.map { "\($0.kind) \($0.path)" + ($0.from.map { " < \($0)" } ?? "") } }
    /// Every upload would now fail, so anything that works didn't need one.
    func noUploads(_ on: Bool) async throws { try await post("_fault", ["full": on]) }

    func testMoveRenameAndHistory() async throws {
        try home.write("raw/a é.txt", "one"); try await home.submit(); try home.write("raw/a é.txt", "two"); try home.write("b.txt", "b"); try home.write("keep", "k"); try await home.submit()
        try shift(home, "raw/a é.txt", "days/1/a é.txt"); try shift(home, "b.txt", "bee.txt")
        let s = try await home.scan()
        XCTAssertEqual(say(s), ["updated bee.txt < b.txt", "updated days/1/a é.txt < raw/a é.txt"]); XCTAssertEqual(s.changes.map(\.renamed), [true, false])
        try await noUploads(true)
        let r = try await home.submit("tidy"); XCTAssertTrue(r.failures.isEmpty, "\(r.failures)")
        XCTAssertEqual(r.submit?.files, [SubmittedFile(path: "bee.txt", kind: .updated, rev: 1, size: 1, from: "b.txt"), SubmittedFile(path: "days/1/a é.txt", kind: .updated, rev: 2, size: 3, from: "raw/a é.txt")])
        eq(try await current(), ["bee.txt", "days/1/a é.txt", "keep"]); eq(try await tree().trashed, [])
        let after = try await home.look(); XCTAssertEqual(say(after), []); XCTAssertEqual(after.fresh, []); XCTAssertEqual(after.gone, [])
        // Old submits still find their versions, under the new name.
        XCTAssertNotNil(DriveEngine.driveID("raw/a é.txt", rev: 1, in: after.manifest)); XCTAssertNotNil(DriveEngine.driveID("days/1/a é.txt", rev: 1, in: after.manifest)); XCTAssertNil(DriveEngine.driveID("raw/a é.txt", rev: 3, in: after.manifest))
        let u = try await home.engine.restore("raw/a é.txt", rev: 1); XCTAssertEqual(u.lastPathComponent, "a é (restored v1).txt"); XCTAssertEqual(try String(contentsOf: u, encoding: .utf8), "one"); try FileManager.default.removeItem(at: u)
        try await noUploads(false)
        // Then it is a normal file again.
        try home.write("days/1/a é.txt", "three"); let n = try await home.submit(); XCTAssertEqual(n.submit?.files.map(\.rev), [3]); XCTAssertEqual(n.submit?.files.first?.from, nil)
        XCTAssertTrue(after.manifest.submits.last!.matches("raw/")); XCTAssertEqual(after.manifest.lastBy("b.txt"), "Home Mac")
    }

    func testOtherComputerFollows() async throws {
        for i in 1...5 { try home.write("shoot/day/\(i).raw", "photo \(i)") }; try home.write("edit", "first"); try await home.submit()
        eq(try await office.get(try await office.look().fresh).done.count, 6)
        for i in 1...5 { try shift(home, "shoot/day/\(i).raw", "2026/shoot/\(i).raw") }; try shift(home, "edit", "cut"); try await home.submit()
        try office.write("edit", "office edits")
        try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: 90)], ofItemAtPath: office.work.appendingPathComponent("shoot/day/2.raw").path)
        var s = try await office.look()
        XCTAssertEqual(say(s), []); XCTAssertEqual(s.fresh, []); XCTAssertEqual(s.gone, []); XCTAssertEqual(s.moving.map(\.path), (1...5).map { "2026/shoot/\($0).raw" } + ["cut"]); XCTAssertEqual(s.moving.last?.from, "edit")
        let r = try await office.get(s.moving.map(\.path)); XCTAssertEqual(r.done.count, 6); XCTAssertTrue(r.failures.isEmpty)
        XCTAssertEqual(office.read("2026/shoot/3.raw"), "photo 3"); XCTAssertEqual(office.read("cut"), "office edits"); XCTAssertFalse(there(office, "shoot"), "no empty folders left")
        s = try await office.scan(); XCTAssertEqual(say(s), ["updated cut"]); XCTAssertEqual(s.changes[0].clash, false); XCTAssertEqual(s.moving, []); XCTAssertEqual(s.fresh, [])
        eq(try await office.submit().submit?.files.map(\.rev), [2])
    }

    func testMovedThenChangedElsewhere() async throws {
        try home.write("a", "one"); try home.write("b", "b"); try await home.submit(); try await office.engine.sync(); try await office.get(["a", "b"])
        try shift(home, "a", "x/a"); try await home.submit(); try shift(home, "x/a", "y/a2"); try await home.submit(); try home.write("y/a2", "two!"); try await home.submit()
        var s = try await office.look(); XCTAssertEqual(s.moving.map(\.path), ["y/a2"]); XCTAssertEqual(s.moving[0].from, "a")
        eq(try await office.get(["y/a2"]).done, ["y/a2"]); XCTAssertEqual(office.read("y/a2"), "two!"); XCTAssertFalse(there(office, "a"))
        s = try await office.scan(); XCTAssertEqual(say(s), []); XCTAssertEqual(s.moving, [])
        // Moved, then deleted.
        try shift(home, "b", "c"); try await home.submit(); try home.delete("c"); try await home.submit()
        s = try await office.look(); XCTAssertEqual(s.gone.map(\.path), ["b"]); XCTAssertEqual(s.moving, []); XCTAssertEqual(say(s), [])
    }

    func testFilesKeptOnlyInDriveStaySo() async throws {
        try home.write("a", "one"); try await home.submit(); try await office.engine.sync(); try await office.get(["a"])
        eq(try await office.engine.keepOnlyInDrive(["a"], away: office.away, remove: { try FileManager.default.removeItem(at: $0) }).done, ["a"])
        try shift(home, "a", "z"); try await home.submit()
        let s = try await office.look(); XCTAssertEqual(s.fresh, []); XCTAssertEqual(say(s), []); XCTAssertEqual(s.manifest.follow(office.away.paths), ["z"])
    }

    func testEditedAndMovedIsANewFile() async throws {
        try home.write("a", "one"); try await home.submit(); try shift(home, "a", "b"); try home.write("b", "two")
        eq(say(try await home.scan()), ["deleted a", "added b"])
        // Edited between the list and the submit, without a trace in size or date.
        try home.write("b", "one"); let list = try await home.scan().changes; XCTAssertEqual(list.map(\.from), ["a"])
        try home.write("b", "two"); let r = try await home.engine.submit(list, note: "")
        XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); XCTAssertEqual(r.submit?.files, [SubmittedFile(path: "b", kind: .added, rev: 1, size: 3)])
        eq(say(try await home.scan()), ["deleted a"])
    }

    func testCopiesTwinsAndEmptyFiles() async throws {
        for (p, t) in [("one/x", "same"), ("two/x", "same"), ("p1", "twin"), ("p2", "twin"), ("e1", ""), ("e2", ""), ("stay", "stay")] { try home.write(p, t) }; try await home.submit()
        try shift(home, "one/x", "new/one x"); try shift(home, "two/x", "new/x"); try shift(home, "p1", "q/p2"); try shift(home, "p2", "q/p1"); try shift(home, "e1", "q/e1"); try shift(home, "e2", "f"); try home.write("copy", "stay")
        eq(Set(say(try await home.scan())), ["updated new/one x < one/x", "updated new/x < two/x", "updated q/p2 < p1", "updated q/p1 < p2", "updated q/e1 < e1", "added f", "deleted e2", "added copy"], "the dates tell twins apart")
        for p in ["new/one x", "new/x", "q/p1", "q/p2"] { try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: 60)], ofItemAtPath: home.work.appendingPathComponent(p).path) }
        let s = try await home.scan()
        eq(Set(say(s)), ["updated new/x < one/x", "updated new/one x < two/x", "updated q/p2 < p2", "updated q/p1 < p1", "updated q/e1 < e1", "added f", "deleted e2", "added copy"])
        let r = try await home.submit(); XCTAssertTrue(r.failures.isEmpty); eq(say(try await home.scan()), [])
        eq(try await current().sorted(), ["copy", "f", "new/one x", "new/x", "q/e1", "q/p1", "q/p2", "stay"])
    }

    func testSwapChainAndCapitals() async throws {
        try home.write("a", "aaa"); try home.write("b", "bbb"); try home.write("Shot.png", "s"); try await home.submit(); try await office.engine.sync(); try await office.get(["a", "b", "Shot.png"])
        try shift(home, "a", "t"); try shift(home, "b", "a"); try shift(home, "t", "b"); try shift(home, "Shot.png", "shot.png")
        eq(say(try await home.scan()), ["updated a", "updated b", "updated shot.png < Shot.png"])
        let r = try await home.submit(); XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); eq(try await current().sorted(), ["a", "b", "shot.png"]); eq(say(try await home.scan()), [])
        let s = try await office.look(); XCTAssertEqual(s.moving.map(\.path), ["shot.png"]); eq(try await office.get(["shot.png"]).done, ["shot.png"])
        XCTAssertTrue(try FileManager.default.contentsOfDirectory(atPath: office.work.path).contains("shot.png")); eq(try await office.scan().changes.map(\.behind), [true, true])
    }

    func testFolderCapitals() async throws {
        for p in ["Raw/One/a", "Raw/One/b", "Raw/c"] { try home.write(p, p) }; try await home.submit(); eq(try await office.get(try await office.look().fresh).done.count, 3)
        guard Engine.isThere(home.work.path + "/raw") else { return }   // a disk where capitals count
        XCTAssertEqual(rename(home.work.path + "/Raw", home.work.path + "/raw"), 0); XCTAssertEqual(rename(home.work.path + "/raw/One", home.work.path + "/raw/one"), 0)
        eq(say(try await home.scan()), ["updated raw/c < Raw/c", "updated raw/one/a < Raw/One/a", "updated raw/one/b < Raw/One/b"]); try await home.submit()
        eq(try await current().sorted(), ["raw/c", "raw/one/a", "raw/one/b"])
        eq(try await office.get(try await office.look().moving.map(\.path)).failures.count, 0); let s = try await office.scan()
        XCTAssertEqual(say(s), []); XCTAssertEqual(s.moving, []); XCTAssertEqual(s.fresh, []); eq(try FileManager.default.contentsOfDirectory(atPath: office.work.path), ["raw"]); eq(try FileManager.default.contentsOfDirectory(atPath: office.work.path + "/raw").sorted(), ["c", "one"])
    }

    func testBackAndForthAndReusedNames() async throws {
        try home.write("a", "a1"); try await home.submit(); try home.write("a", "a2"); try await home.submit()
        for (x, y) in [("a", "b"), ("b", "a"), ("a", "b"), ("b", "c"), ("c", "a")] { try shift(home, x, y); let r = try await home.submit(); XCTAssertEqual(r.submit?.files, [SubmittedFile(path: y, kind: .updated, rev: 2, size: 2, from: x)]) }
        // A new file takes an old name, and then something is moved over that name.
        try home.write("b", "new b"); let r = try await home.submit(); XCTAssertEqual(r.submit?.files.map(\.rev), [3])
        var m = try await home.scan().manifest; XCTAssertEqual(m.trace("b", 1)?.path, "a"); XCTAssertEqual(m.trace("b", 3)?.path, "b"); XCTAssertNil(m.trace("b", 4))
        try home.delete("b"); try await home.submit(); try shift(home, "a", "b")
        let n = try await home.submit(); XCTAssertEqual(n.submit?.files.map(\.rev), [5], "goes on after the numbers used there")
        m = try await home.scan().manifest; XCTAssertEqual(m.trace("a", 1)?.rev, 4); XCTAssertNil(m.trace("b", 3), "that file was deleted"); XCTAssertEqual(m.trace("a", 2)?.path, "b")
        let u = try await home.engine.restore("a", rev: 1); XCTAssertEqual(try String(contentsOf: u, encoding: .utf8), "a1")
    }

    func testCheckOutsAndConflicts() async throws {
        try home.write("a", "1"); try home.write("b", "2"); try await home.submit(); try await office.engine.sync(); try await office.get(["a", "b"]); try await office.fleet.refresh()
        eq(try await office.fleet.checkOut(["a"], in: "Shoot"), [:]); eq(try await home.fleet.checkOut(["b"], in: "Shoot"), [:])
        try shift(home, "a", "x/a"); try shift(home, "b", "x/b")
        let r = try await home.submit(keepOut: true); XCTAssertEqual(r.failures.map(\.message), [DepotError.checkedOut("Office PC").localizedDescription]); XCTAssertEqual(r.submit?.files.map(\.path), ["x/b"])
        eq(try await office.holders(), ["a": "me", "x/b": "Home Mac"]); eq(try await current(), ["a", "x/b"])
        // Office submits a newer version. Home's list is out of date, so it must not go through.
        let list = try await home.scan().changes; try office.write("a", "newer"); try await office.submit()
        let late = try await home.engine.submit(list, note: ""); XCTAssertNil(late.submit); XCTAssertEqual(late.failures.map(\.message), [DepotError.newerInDrive("Office PC").localizedDescription])
    }

    func testMoveBack() async throws {
        try home.write("d/a", "1"); try await home.submit(); try shift(home, "d/a", "e/b")
        let c = try await home.scan().changes, e = Engine(home.p, seen: home.seen)
        try home.write("d/a", "in the way"); XCTAssertEqual(e.moveBack(c).failures.count, 1); XCTAssertEqual(home.read("e/b"), "1"); try home.delete("d/a")
        XCTAssertEqual(e.moveBack(c).done, ["e/b"]); eq(say(try await home.scan()), []); XCTAssertEqual(home.read("d/a"), "1")
    }

    func testUploadsWhenTheFileInDriveIsGone() async throws {
        try home.write("a", "1"); try await home.submit(); let id = try await home.scan().manifest.files["a"]!.driveID!; _ = try await home.api.trash(id)
        try shift(home, "a", "b"); let r = try await home.submit(); XCTAssertTrue(r.failures.isEmpty); XCTAssertEqual(r.submit?.files.map(\.kind), [.added]); eq(try await current(), ["b"])
    }

    func testServerTroubleAndLostHistory() async throws {
        for i in 0..<12 { try home.write("in/\(i)", "file \(i)") }; try await home.submit(); try await office.engine.sync(); try await office.get((0..<12).map { "in/\($0)" })
        for i in 0..<12 { try shift(home, "in/\(i)", "out/\(i)") }
        try await post("_fault", ["err503": 3, "rate": 2]); let r = try await home.submit(); XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); XCTAssertEqual(r.submit?.files.count, 12); eq(try await current().count, 12)
        // The history never got out, and another computer submitted meanwhile: the moves are listed again.
        let u = home.state.appendingPathComponent("drive-\(home.p.id.uuidString).json")
        try shift(home, "out/1", "again/1"); let before = try Data(contentsOf: u); try await home.submit()
        try office.write("other", "o"); try await office.engine.sync(); _ = before
        eq(try await office.look().moving.count, 12); eq(try await office.get(try await office.look().moving.map(\.path)).failures.count, 0); eq(try await office.scan().moving.count, 0); XCTAssertEqual(office.read("again/1"), "file 1")
    }

    func testHistoryReplacedAfterAMove() async throws {
        try home.write("a", "1"); try await home.submit(); try shift(home, "a", "b")
        // As if the move was recorded here but its history lost the race.
        let old = try await home.scan().manifest, list = try await home.scan().changes
        var s = try JSONSerialization.jsonObject(with: Data(contentsOf: home.state.appendingPathComponent("drive-\(home.p.id.uuidString).json"))) as! [String: Any]
        try await office.engine.sync(); try office.write("o", "o"); try await office.submit()
        var m = old; _ = m.move("a", "b", Date()); m.submits.append(Submit(number: 2, date: Date(), note: "lost", files: [SubmittedFile(path: "b", kind: .updated, rev: 1, size: 1, from: "a")])); Engine(home.p, seen: home.seen).noteMoved("a", "b", m.files["b"]!.hash)
        let enc = JSONEncoder(); s["manifest"] = try JSONSerialization.jsonObject(with: enc.encode(m)); s["dirty"] = true
        try JSONSerialization.data(withJSONObject: s).write(to: home.state.appendingPathComponent("drive-\(home.p.id.uuidString).json"))
        home.engine = DriveEngine(home.p, api: home.api, stateFolder: home.state, fleet: home.fleet, seen: home.seen)
        let now = try await home.look(); XCTAssertEqual(say(now), ["updated b < a"]); XCTAssertEqual(now.changes, list); XCTAssertEqual(now.fresh, ["o"])
        let r = try await home.submit(); XCTAssertTrue(r.failures.isEmpty); XCTAssertEqual(r.submit?.number, 3)
    }

    /// Depot 0.2.1 doesn't know about moves. It has to see a delete and a new file, and still read everything.
    func testOlderDepotCanReadIt() async throws {
        try home.write("a", "1"); try await home.submit(); try shift(home, "a", "b"); try await home.submit()
        struct OldFile: Decodable { var path: String, kind: OldKind, rev: Int, size: Int64 }; enum OldKind: String, Decodable { case added, updated, deleted }
        struct OldRecord: Decodable { var rev: Int, deleted: Bool, driveID: String?, trashed: Double?, older: [Revision] }; struct OldSubmit: Decodable { var number: Int, files: [OldFile] }
        struct Old: Decodable { var format: Int, files: [String: OldRecord], submits: [OldSubmit] }
        let o = try JSONDecoder().decode(Old.self, from: JSONEncoder().encode(try await home.scan().manifest))
        XCTAssertEqual(o.format, 1); XCTAssertEqual(o.files["a"]?.deleted, true); XCTAssertNil(o.files["a"]?.driveID); XCTAssertNil(o.files["a"]?.trashed); XCTAssertEqual(o.files["b"]?.deleted, false); XCTAssertEqual(o.submits.last?.files.map(\.kind), [.updated])
    }

    // MARK: A plain submit folder

    func testWithASubmitFolder() async throws {
        let work = root.appendingPathComponent("w"), store = root.appendingPathComponent("s"), fm = FileManager.default
        for u in [work, store] { try fm.createDirectory(at: u, withIntermediateDirectories: true) }
        var p = Project(name: "P", source: work.path, destination: store.path, keepVersions: 2); p.hasSubmitted = false
        let seen = SeenList(root.appendingPathComponent("seen")), e = Engine(p, seen: seen)
        func write(_ n: String, _ s: String) throws { let u = work.appendingPathComponent(n); try fm.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true); try Data(s.utf8).write(to: u) }
        func stored(_ n: String) -> String? { try? String(contentsOf: store.appendingPathComponent("P/" + n), encoding: .utf8) }
        func send() throws -> SubmitOutcome { let r = try e.submit(try e.changes().changes, note: "", remove: { try fm.removeItem(at: $0) }); XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); return r }
        try write("a/x", "one"); try write("Cap", "c"); _ = try send(); try write("a/x", "two"); _ = try send()
        try Self.shift(work, "a/x", "b/y"); try Self.shift(work, "Cap", "cap"); XCTAssertEqual(say(try e.changes()), ["updated b/y < a/x", "updated cap < Cap"])
        // Something is already in the way in the submit folder.
        try fm.createDirectory(at: store.appendingPathComponent("P/Current/b"), withIntermediateDirectories: true); try Data("stray".utf8).write(to: store.appendingPathComponent("P/Current/b/y"))
        let r = try send(); XCTAssertEqual(r.submit?.files.map(\.from), ["a/x", "Cap"]); XCTAssertEqual(r.submit?.files.map(\.rev), [2, 1])
        XCTAssertEqual(stored("Current/b/y"), "two"); XCTAssertNil(stored("Current/a/x")); XCTAssertEqual(stored("Old versions/b/y (unrecorded)"), "stray"); XCTAssertTrue(try fm.contentsOfDirectory(atPath: store.path + "/P/Current").contains("cap"))
        XCTAssertEqual(say(try e.changes()), []); let u = try e.restore("a/x", rev: 1); XCTAssertEqual(try String(contentsOf: u, encoding: .utf8), "one"); XCTAssertEqual(u.lastPathComponent, "y (restored v1)"); try fm.removeItem(at: u)
        // Stopped after the move there, before it was written down.
        try Self.shift(work, "b/y", "z"); try fm.moveItem(at: store.appendingPathComponent("P/Current/b/y"), to: store.appendingPathComponent("P/Current/z")); let again = try send()
        XCTAssertEqual(again.submit?.files, [SubmittedFile(path: "z", kind: .updated, rev: 2, size: 3, from: "b/y")]); XCTAssertEqual(try e.loadManifest().files["z"]?.older.count, 1)
        // Over a name whose deleted file is still waiting in "Deleted".
        try write("old", "old"); _ = try send(); try fm.removeItem(at: work.appendingPathComponent("old")); _ = try send(); try Self.shift(work, "z", "old"); let over = try send()
        XCTAssertEqual(over.submit?.files.map(\.rev), [3]); XCTAssertEqual(stored("Current/old"), "two"); XCTAssertNil(stored("Deleted/Current/old"))
    }

    /// A big shoot moved to another folder is recognised without reading it all again.
    func testManyFiles() async throws {
        for i in 0..<3000 { try home.write("card/\(i / 300)/\(i).arw", "photo \(i)") }
        let e = Engine(home.p, seen: home.seen); var m = Manifest()
        for (p, st) in try e.scan() { m.files[p] = FileRecord(rev: 1, size: st.size, mtime: st.mtime, hash: try Engine.hash(home.work.appendingPathComponent(p)), date: Date(), deleted: false, older: []) }
        home.p.hasSubmitted = true; try shift(home, "card", "2026/wedding/raw")
        let t = Date(), s = try Engine(home.p, seen: home.seen).diff(m, cache: HashCache(), away: [])
        XCTAssertEqual(s.changes.count, 3000); XCTAssertTrue(s.changes.allSatisfy { $0.from.map { leaf($0) } == leaf($0.path) }); XCTAssertLessThan(Date().timeIntervalSince(t), 5)
    }
}
