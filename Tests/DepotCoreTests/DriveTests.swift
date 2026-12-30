import XCTest
@testable import DepotCore

final class DriveTests: XCTestCase {
    var root: URL!, p: Project!, server: Process!, base: URL!, api: DriveAPI!, engine: DriveEngine!
    let key = try! ClientKey(file: Data(#"{"installed":{"client_id":"i","client_secret":"s"}}"#.utf8))
    var fm: FileManager { .default }

    override func setUp() async throws {
        root = fm.temporaryDirectory.appendingPathComponent("depot-drive-" + UUID().uuidString)
        for d in ["work", "state"] { try fm.createDirectory(at: root.appendingPathComponent(d), withIntermediateDirectories: true) }
        try startServer()
        p = Project(name: "Bob's Shot", source: root.path + "/work", destination: "", keepVersions: 2); p.useDrive = true
        open()
    }
    override func tearDown() { server?.terminate(); try? fm.removeItem(at: root) }

    func startServer() throws {
        server = Process(); let out = Pipe()
        server.executableURL = URL(fileURLWithPath: "/usr/bin/python3")
        server.arguments = [URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().path + "/fake_drive.py"]
        server.standardOutput = out; try server.run()
        base = URL(string: "http://127.0.0.1:" + String(decoding: out.fileHandleForReading.availableData, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines))!
    }
    /// Like quitting and reopening the app.
    func open(_ state: String = "state") {
        let e = GoogleEndpoints(test: base)
        api = DriveAPI(tokens: TokenSource(key: key, refreshToken: "r", endpoints: e), endpoints: e, chunk: 256 << 10, retryUnit: 0.01)
        engine = DriveEngine(p, api: api, stateFolder: root.appendingPathComponent(state))
    }
    func fault(_ f: [String: Any]) async throws {
        var r = URLRequest(url: base.appendingPathComponent("_fault")); r.httpMethod = "POST"; r.httpBody = try JSONSerialization.data(withJSONObject: f)
        _ = try await URLSession.shared.data(for: r)
    }
    struct Tree: Decodable { var live: [String]; var trashed: [String]; var folders: [String]; var small: Int }
    func tree() async throws -> Tree { try JSONDecoder().decode(Tree.self, from: try await URLSession.shared.data(from: base.appendingPathComponent("_tree")).0) }
    func live() async throws -> [String] {
        let t = try await tree().live, pre = "Depot/Bob's Shot/"
        return t.map { $0.hasPrefix(pre) ? String($0.dropFirst(pre.count)) : "OUTSIDE " + $0 }.filter { $0 != "Depot history.json" && !$0.hasPrefix("OUTSIDE Depot/Computer ") }
    }
    @nonobjc func write(_ path: String, _ d: Data) throws {
        let u = root.appendingPathComponent("work/" + path)
        try fm.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true); try d.write(to: u, options: .atomic)
    }
    @nonobjc func write(_ path: String, _ s: String) throws { try write(path, Data(s.utf8)) }
    func read(_ path: String) -> String? { try? String(contentsOf: root.appendingPathComponent("work/" + path), encoding: .utf8) }
    func big(_ n: Int, _ seed: UInt8 = 1) -> Data { Data((0..<n).map { UInt8(truncatingIfNeeded: $0 &* 31 ^ $0 >> 9) &+ seed }) }
    func kinds() async throws -> [String: ChangeKind] { Dictionary(uniqueKeysWithValues: try await engine.changes().changes.map { ($0.path, $0.kind) }) }
    @discardableResult func submitAll(_ note: String = "", clean: Bool = true, line: UInt = #line) async throws -> SubmitOutcome {
        let r = try await engine.submit(try await engine.changes().changes.map { var c = $0; if c.kind == .deleted { c.marked = true }; return c }, note: note, remove: hardRemove)
        if clean { XCTAssertTrue(r.failures.isEmpty, "\(r.failures)", line: line) }
        return r
    }

    func testFullRoundTrip() async throws {
        try write("a.blend", "one"); try write("tex/wood é's.png", "w"); try write("gone.txt", "g"); try write("empty.txt", "")
        eq(try await kinds().count, 4)
        eq(try await tree().live, [], "nothing reaches Drive before Submit")
        try await submitAll("first")
        eq(try await live(), ["Current/a.blend", "Current/empty.txt", "Current/gone.txt", "Current/tex/wood é's.png"])
        eq(try await kinds(), [:])
        try write("a.blend", "two"); try fm.removeItem(at: root.appendingPathComponent("work/gone.txt"))
        eq(try await kinds(), ["a.blend": .updated, "gone.txt": .deleted])
        try await submitAll("second")
        eq(try await live(), ["Current/a.blend", "Current/empty.txt", "Current/tex/wood é's.png", "Old versions/a (v1).blend"])
        let copy = try await engine.restore("a.blend", rev: 1)
        XCTAssertEqual(copy.lastPathComponent, "a (restored v1).blend")
        XCTAssertEqual(read("a (restored v1).blend"), "one"); XCTAssertEqual(read("a.blend"), "two")
        eq(try await engine.changes().manifest.submits.map(\.note), ["first", "second"])
    }

    func testVersionLimitUsesDriveTrash() async throws {
        for i in 1...5 { try write("a.txt", "version number \(i)"); try await submitAll() }
        eq(try await live(), ["Current/a.txt", "Old versions/a (v3).txt", "Old versions/a (v4).txt"])
        eq(try await tree().trashed, ["a (v1).txt", "a (v2).txt"])
    }

    func testDroppedLinesAndServerErrors() async throws {
        let d = big(1_500_000)
        try write("big.bin", d); try write("small", "s")
        try await fault(["drop": 3, "err503": 3, "rate": 2])
        try await submitAll()
        try fm.removeItem(at: root.appendingPathComponent("work/big.bin"))
        _ = try await engine.restore("big.bin", rev: 1)
        XCTAssertEqual(try Data(contentsOf: root.appendingPathComponent("work/big.bin")), d)
    }

    func testLostFinalReplyMakesNoDuplicate() async throws {
        try write("a", "x"); try await fault(["lose_reply": 1])
        try await submitAll()
        eq(try await live(), ["Current/a"])
    }

    func testExpiredAccessTokenRenews() async throws {
        try write("a", "1"); try await submitAll()
        // Someone else renewing makes ours stale.
        _ = try await TokenSource(key: key, refreshToken: "r", endpoints: GoogleEndpoints(test: base)).token()
        try write("a", "22"); try await submitAll()
        eq(try await kinds(), [:])
    }

    func testWeeklySignOutKeepsEverything() async throws {
        try write("a", "1"); try await submitAll()
        try write("a", "22"); try write("b", "3")
        open(); try await fault(["revoked": true])
        eq(try await kinds(), ["a": .updated, "b": .added], "changes still show while signed out")
        do { try await submitAll(); XCTFail() } catch { XCTAssertEqual(error as? DriveError, .signInExpired) }
        try await fault(["revoked": false]); open()
        try await submitAll()
        eq(try await live(), ["Current/a", "Current/b", "Old versions/a (v1)"])
    }

    func testCorruptUploadIsRejected() async throws {
        try write("a", "good"); try await submitAll(); try write("a", "better")
        try await fault(["corrupt": 1])
        let r = try await submitAll(clean: false)
        XCTAssertNil(r.submit); XCTAssertEqual(r.failures.count, 1)
        eq(try await live(), ["Current/a"]); eq(try await kinds(), ["a": .updated])
        try await submitAll(); eq(try await live(), ["Current/a", "Old versions/a (v1)"])
    }

    func testFullDriveStops() async throws {
        for i in 0..<12 { try write("f\(i)", "x\(i)") }
        try await fault(["full": true])
        let r = try await submitAll(clean: false)
        XCTAssertNil(r.submit); XCTAssertEqual(r.failures.map(\.message), [DriveError.storageFull.localizedDescription])
        eq(try await kinds().count, 12)
    }

    func testStopThenReopenResumes() async throws {
        try write("big.bin", big(4_000_000)); try write("a", "1")
        try await submitAll2(stopAfter: 1_000_000)
        try await fault(["slow": 0])
        open()
        let first = First()
        let left = try await engine.changes().changes.filter { $0.path == "big.bin" }
        XCTAssertEqual(left.count, 1)
        let r = try await engine.submit(left, note: "", progress: { first.note($0.doneBytes) })
        XCTAssertTrue(r.failures.isEmpty); XCTAssertGreaterThan(first.value ?? 0, 500_000, "carried on instead of starting over")
        eq(try await live().filter { $0.contains("big") }, ["Current/big.bin"])
    }
    final class Box2: @unchecked Sendable { var value = 0 }
    final class First: @unchecked Sendable { var value: Int64?; func note(_ n: Int64) { if value == nil { value = n } } }
    func submitAll2(stopAfter n: Int64) async throws {
        try await fault(["slow": 0.03])
        let list = try await engine.changes().changes, engine = engine!, box = Box()
        let t = Task { try await engine.submit(list, note: "", progress: { if $0.doneBytes >= n { box.task?.cancel() } }) }
        box.task = t
        let r = try await t.value
        XCTAssertTrue(r.cancelled); XCTAssertEqual(r.failures.count, 0)
        XCTAssertEqual(r.submit?.files.map(\.path) ?? [], ["a"], "finished files are recorded even after Stop")
    }
    final class Box: @unchecked Sendable { var task: Task<SubmitOutcome, Error>? }

    func testOldUploadSessionStartsAgain() async throws {
        try write("a.bin", big(900_000)); try await fault(["gone": 1])
        try await submitAll(); eq(try await live(), ["Current/a.bin"])
    }

    func testOfflineMidwayThenRetry() async throws {
        try write("a", "1"); try await submitAll(); try write("a", "22")
        server.terminate(); server.waitUntilExit()
        eq(try await kinds(), ["a": .updated])
        do { try await submitAll(); XCTFail() } catch { XCTAssertEqual(error as? DriveError, .offline) }
        eq(try await kinds(), ["a": .updated])
    }

    func testSecondMacAndMissingHistory() async throws {
        try write("a", "1"); try await submitAll("mac 1")
        p.hasSubmitted = true
        try fm.createDirectory(at: root.appendingPathComponent("state2"), withIntermediateDirectories: true); open("state2")
        eq(try await kinds(), [:], "a new Mac reads the history from Drive")
        try write("a", "22"); try await submitAll("mac 2")
        open("state"); try await engine.sync()
        eq(try await engine.changes().manifest.submits.map(\.note), ["mac 1", "mac 2"])
        // Same project, but a Drive with nothing in it.
        server.terminate(); try startServer(); open("state")
        do { try await engine.sync(); XCTFail() } catch { XCTAssertEqual(error as? DepotError, .historyMissing) }
    }

    func testWrongAccountRefused() async throws {
        try write("a", "1"); p.driveAccount = "big@example.com"; open()
        try await fault(["email": "youtube@example.com"])
        do { try await submitAll(); XCTFail() } catch { XCTAssertEqual(error as? DriveError, .wrongAccount(expected: "big@example.com", actual: "youtube@example.com")) }
        eq(try await tree().live, [])
    }

    func testManyFilesInSharedFolders() async throws {
        for i in 0..<120 { try write("f\(i % 5)/deep/file\(i).txt", "c\(i)") }
        try await submitAll()
        eq(try await live().count, 120)
        let f = try await tree().folders
        XCTAssertEqual(f.count, Set(f).count, "no folder was made twice")
    }

    func testSmallFilesGoInOneRequest() async throws {
        for i in 0..<40 { try write("s\(i % 4)/f\(i)", "c\(i)") }
        try write("empty", ""); try write("edge", big(256 << 10)); try write("over", big((256 << 10) + 1))
        try await submitAll()
        eq(try await live().count, 43); eq(try await tree().small, 42, "only the big one went in pieces"); eq(try await kinds(), [:])
        try fm.removeItem(at: root.appendingPathComponent("work/edge")); _ = try await engine.restore("edge", rev: 1)
        XCTAssertEqual(try Data(contentsOf: root.appendingPathComponent("work/edge")), big(256 << 10))
    }

    func testManySmallFilesThroughTrouble() async throws {
        for i in 0..<150 { try write("f\(i)", "c\(i)") }
        try await fault(["crowd": 10, "err503": 3, "drop": 5, "lose_reply": 6])
        let r = try await submitAll()
        XCTAssertEqual(r.submit?.files.count, 150); XCTAssertTrue(api.limited, "noticed that Google asked to slow down")
        let l = try await live(); XCTAssertEqual(l.count, 150); XCTAssertEqual(Set(l).count, 150); eq(try await kinds(), [:])
        eq(try await tree().trashed, [])
    }

    func testCrashWhileSmallFilesFinish() async throws {
        for i in 0..<150 { try write("f\(i)", "content \(i)") }
        try await fault(["slow": 0.1])
        let list = try await engine.changes().changes, n = Counter(), from = root.appendingPathComponent("state"), to = root.appendingPathComponent("crash"), url = base.appendingPathComponent("_fault")
        // The state folder as it is partway through, as if the power went off then. Nothing after that reaches Drive's history.
        _ = try? await engine.submit(list, note: "x", progress: { p in
            guard n.up() == 200 else { return }
            try? FileManager.default.copyItem(at: from, to: to)
            var r = URLRequest(url: url); r.httpMethod = "POST"; r.httpBody = Data(#"{"err503": 1000000}"#.utf8); URLSession.shared.dataTask(with: r).resume()
        })
        try await fault(["slow": 0, "err503": 0]); open("crash")
        let had = try await engine.changes().manifest.files.count
        XCTAssertTrue(had > 0 && had < 150, "\(had) files were remembered")
        let up = try await live().count; XCTAssertGreaterThan(up, had, "some reached Drive but weren't remembered")
        try await submitAll("after")
        let l = try await live(); XCTAssertEqual(l.count, 150); XCTAssertEqual(Set(l).count, 150, "no strays or doubles")
        eq(try await kinds(), [:]); eq(try await engine.changes().manifest.submits.flatMap(\.files).count, 150)
        open("crash"); eq(try await kinds(), [:])
    }
    final class Counter: @unchecked Sendable { private var n = 0; private let lock = NSLock(); func up() -> Int { lock.withLock { n += 1; return n } } }

    func testManyUpdatesKeepTheRightOldVersions() async throws {
        for v in 1...4 { for i in 0..<40 { try write("d\(i % 3)/f\(i)", String(repeating: "v\(v)", count: v)) }; try await submitAll() }
        let l = try await live(); XCTAssertEqual(l.filter { $0.hasPrefix("Current") }.count, 40)
        XCTAssertEqual(l.filter { $0.hasSuffix("(v2)") }.count, 40); XCTAssertEqual(l.filter { $0.hasSuffix("(v3)") }.count, 40); XCTAssertEqual(l.count, 120)
        eq(try await tree().trashed.count, 40)
    }

    // MARK: Get and keep in Drive only

    var away: AwayList { AwayList(root.appendingPathComponent("state/away.json")) }
    let hardRemove: @Sendable (URL) throws -> Void = { try FileManager.default.removeItem(at: $0) }

    func testKeepInDriveOnlyThenGetBack() async throws {
        let d = big(700_000)
        try write("big.bin", d); try write("tex/a.txt", "a"); try await submitAll()
        let before = try fm.attributesOfItem(atPath: p.source + "/big.bin")[.modificationDate] as? Date
        let r = try await engine.keepOnlyInDrive(["big.bin", "tex/a.txt"], away: away, remove: hardRemove)
        XCTAssertEqual(r.done, ["big.bin", "tex/a.txt"]); XCTAssertNil(read("tex/a.txt"))
        eq(try await engine.changes(away: away.paths).changes, [], "not shown as deleted")
        eq(try await live(), ["Current/big.bin", "Current/tex/a.txt"])
        try fm.removeItem(atPath: p.source + "/tex")
        let last = First()
        let g = try await engine.get(["big.bin", "tex/a.txt"], away: away, progress: { last.value = $0.doneBytes })
        XCTAssertEqual(Set(g.done), ["big.bin", "tex/a.txt"]); XCTAssertEqual(last.value, 700_001)
        XCTAssertEqual(try Data(contentsOf: root.appendingPathComponent("work/big.bin")), d)
        XCTAssertEqual(try fm.attributesOfItem(atPath: p.source + "/big.bin")[.modificationDate] as? Date, before)
        XCTAssertEqual(away.paths, []); eq(try await kinds(), [:])
    }

    func testKeepInDriveOnlyRefusesUnsafeFiles() async throws {
        for n in ["edited", "trashed", "damaged", "new"] { if n != "new" { try write(n, n) } }
        try await submitAll()
        try write("edited", "EDITED"); try write("new", "new")   // same length as before, and never submitted
        let m = try await engine.changes().manifest
        try await api.trash(m.files["trashed"]!.driveID!)
        _ = try await api.replace(m.files["damaged"]!.driveID!, with: Data("other".utf8))
        let r = try await engine.keepOnlyInDrive(["edited", "trashed", "damaged", "new"], away: away, remove: hardRemove)
        XCTAssertEqual(r.done, []); XCTAssertEqual(r.failures.count, 4)
        XCTAssertEqual(read("edited"), "EDITED"); XCTAssertEqual(read("trashed"), "trashed"); XCTAssertEqual(read("damaged"), "damaged"); XCTAssertEqual(read("new"), "new")
        XCTAssertEqual(away.paths, [])
    }

    func testFailedRemovalIsNotAway() async throws {
        try write("a", "1"); try await submitAll()
        let r = try await engine.keepOnlyInDrive(["a"], away: away, remove: { _ in throw CocoaError(.fileWriteNoPermission) })
        XCTAssertEqual(r.done, []); XCTAssertEqual(away.paths, []); XCTAssertEqual(read("a"), "1")
    }

    func testGetWholeProjectIntoEmptyFolderNeverReplaces() async throws {
        for i in 0..<30 { try write("d\(i % 3)/f\(i)", "content \(i)") }
        try await submitAll()
        try fm.removeItem(atPath: p.source); try fm.createDirectory(atPath: p.source, withIntermediateDirectories: true)
        try write("d0/f0", "mine, keep it")
        open("state3-missing"); try fm.createDirectory(at: root.appendingPathComponent("state3-missing"), withIntermediateDirectories: true)
        eq(try await api.projectNames(), ["Bob's Shot"])
        let all = Array(try await engine.changes().manifest.files.keys)
        try await fault(["err503": 3])
        let g = try await engine.get(all, away: away)
        XCTAssertEqual(g.done.count, 29); XCTAssertEqual(g.failures.map(\.path), ["d0/f0"])
        XCTAssertEqual(read("d0/f0"), "mine, keep it"); XCTAssertEqual(read("d1/f1"), "content 1")
        eq(try await kinds(), ["d0/f0": .updated])
        XCTAssertEqual(try fm.contentsOfDirectory(atPath: p.source + "/d1").filter { $0.hasSuffix(".tmp") }, [])
    }

    func testRevertReplacesEditsAndDeletes() async throws {
        let d = big(600_000)
        try write("edit", d); try write("gone", "g"); try write("offline", "o"); try await submitAll()
        try write("edit", "messed up"); try fm.removeItem(atPath: p.source + "/gone")
        let bin = Box2()
        let r = try await engine.get(["edit", "gone"], away: away, replace: true, remove: { u in bin.value += 1; try FileManager.default.removeItem(at: u) })
        XCTAssertEqual(Set(r.done), ["edit", "gone"]); XCTAssertEqual(bin.value, 1)
        XCTAssertEqual(try Data(contentsOf: root.appendingPathComponent("work/edit")), d); eq(try await kinds(), [:])
        // With no connection the edited file must stay exactly as it was.
        try write("offline", "my edit"); server.terminate()
        let bad = try? await engine.get(["offline"], away: away, replace: true, remove: hardRemove)
        XCTAssertEqual(bad?.done ?? [], []); XCTAssertEqual(read("offline"), "my edit")
    }

    func testMarkForDeleteUsesDriveBin() async throws {
        for s in ["one", "two!"] { try write("a.txt", s); try await submitAll() }
        try write("cloud", "c"); try write("keep", "k"); try await submitAll()
        _ = try await engine.keepOnlyInDrive(["cloud"], away: away, remove: hardRemove)
        let c = try await engine.changes(away: away.paths, marked: ["a.txt", "cloud"]).changes
        XCTAssertEqual(c.map(\.path), ["a.txt", "cloud"]); XCTAssertEqual(c.map(\.here), [true, false])
        XCTAssertEqual(read("a.txt"), "two!"); eq(try await live().count, 4, "nothing happens before Submit")
        let r = try await engine.submit(c, note: "", remove: hardRemove)
        XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); XCTAssertNil(read("a.txt")); XCTAssertEqual(read("keep"), "k")
        eq(try await live(), ["Current/keep"]); eq(try await tree().trashed, ["a (v1).txt", "a.txt", "cloud"])
        eq(try await kinds(), [:])
        open("state"); eq(try await kinds(), [:], "still settled after reopening")
        try write("a.txt", "again"); try await submitAll()
        eq(try await live().filter { $0.hasPrefix("Current") }, ["Current/a.txt", "Current/keep"]); eq(try await engine.changes().manifest.files["a.txt"]!.rev, 3)
    }

    func testBringBackAfterDelete() async throws {
        for s in ["one", "two!"] { try write("d/a.txt", s); try await submitAll() }
        let full = try await live()
        for _ in 0..<2 {
            _ = try await engine.submit(try await engine.changes(marked: ["d/a.txt"]).changes, note: "", remove: hardRemove)
            eq(try await live(), []); XCTAssertNil(read("d/a.txt"))
            open()
            let r = try await engine.bringBack(["d/a.txt"], away: away, remove: hardRemove)
            XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); XCTAssertEqual(r.done, ["d/a.txt"])
            eq(try await live(), full); XCTAssertEqual(read("d/a.txt"), "two!"); eq(try await kinds(), [:])
        }
        _ = try await engine.restore("d/a.txt", rev: 1)
        XCTAssertEqual(read("d/a (restored v1).txt"), "one", "older versions come back too")
        open(); try await engine.sync(); eq(try await engine.changes().manifest.files["d/a.txt"]!.deleted, false)
    }

    func testBringBackAfterBinWasEmptied() async throws {
        try write("a", "1"); try await submitAll(); try fm.removeItem(atPath: p.source + "/a"); try await submitAll()
        eq(try await engine.changes().manifest.files["a"]!.canBringBack, true)
        var q = URLRequest(url: base.appendingPathComponent("_empty")); q.httpMethod = "POST"; _ = try await URLSession.shared.data(for: q)
        let r = try await engine.bringBack(["a"], away: away)
        XCTAssertEqual(r.done, []); XCTAssertEqual(r.failures.map(\.message), [DepotError.binEmptied.localizedDescription])
        eq(try await kinds(), [:]); eq(try await engine.changes().manifest.files["a"]!.canBringBack, false, "no longer offered")
        try write("a", "new"); try await submitAll(); eq(try await live(), ["Current/a"])
    }

    func testDeleteLimitIs30Days() async throws {
        try write("a", "1"); try await submitAll()
        let c = try await engine.changes(marked: ["a"]).changes
        _ = try await engine.submit(c, note: "", now: Date(timeIntervalSinceNow: -29.5 * 86400), remove: hardRemove)
        let r = try await engine.changes().manifest.files["a"]!
        XCTAssertTrue(r.canBringBack); XCTAssertEqual(r.daysLeft(), 1); XCTAssertEqual(r.daysLeft(Date(timeIntervalSinceNow: 86400)), 0)
    }

    func testLocalCopyThatCannotBeRemovedIsReported() async throws {
        try write("a", "1"); try await submitAll()
        let r = try await engine.submit(try await engine.changes(marked: ["a"]).changes, note: "", remove: { _ in throw CocoaError(.fileWriteNoPermission) })
        XCTAssertEqual(r.failures.map(\.path), ["a"]); XCTAssertEqual(read("a"), "1"); eq(try await kinds(), ["a": .added])
    }

    func testLeftoverCleanupNeverTrashesFilesInUse() async throws {
        try write("a", "1"); try write("b", "2"); try await submitAll()
        let u = root.appendingPathComponent("state/drive-\(p.id.uuidString).json"), id = try await engine.changes().manifest.files["a"]!.driveID!
        var s = try JSONSerialization.jsonObject(with: Data(contentsOf: u)) as! [String: Any]
        s["jobs"] = [["id": id, "trash": true, "name": "", "from": "", "folder": ""]]
        try JSONSerialization.data(withJSONObject: s).write(to: u); open()
        try write("b", "22"); try await submitAll()
        eq(try await live().contains("Current/a"), true)
    }

    func testGetLatestFromAnotherMac() async throws {
        try write("a", "one"); try write("b", "one"); try await submitAll()
        try fm.createDirectory(at: root.appendingPathComponent("state2"), withIntermediateDirectories: true); open("state2")
        try write("a", "two!"); try write("b", "two!"); try await submitAll("other Mac")
        open("state"); try await engine.sync(); try write("a", "one"); try write("b", "my own edit")
        let c = try await engine.changes().changes
        XCTAssertEqual(c.map(\.behind), [true, false])
        let g = try await engine.get(["a", "b"], away: away, remove: hardRemove)
        XCTAssertEqual(g.done, ["a"]); XCTAssertEqual(g.failures.map(\.path), ["b"])
        XCTAssertEqual(read("a"), "two!"); XCTAssertEqual(read("b"), "my own edit"); eq(try await kinds(), ["b": .updated])
    }

    func testAwayFileThatComesBackEdited() async throws {
        try write("a", "1"); try await submitAll()
        _ = try await engine.keepOnlyInDrive(["a"], away: away, remove: hardRemove)
        try write("a", "22")
        eq(try await engine.changes(away: away.paths).changes.map(\.kind), [.updated])
    }

    func testProjectNamesPages() async throws {
        let depot = try await api.create("Depot", in: "root", folder: true)
        for n in ["C", "A", "E", "B", "D"] { _ = try await api.create(n, in: depot, folder: true) }
        eq(try await api.projectNames(), ["A", "B", "C", "D", "E"])
    }

    func testSignIn() async throws {
        let open: @Sendable (URL) -> Void = { u in Task { _ = try? await URLSession.shared.data(from: u) } }
        let r = try await GoogleSignIn.signIn(key: key, endpoints: GoogleEndpoints(test: base), open: open)
        XCTAssertEqual(r, "r")
        eq(try await api.account(), DriveAccountInfo(email: "big@example.com", used: 1_200_000_000_000, limit: 5_000_000_000_000))
        try await fault(["scope": false])
        do { _ = try await GoogleSignIn.signIn(key: key, endpoints: GoogleEndpoints(test: base), open: open); XCTFail() }
        catch { XCTAssertEqual(error as? DriveError, .missingPermission) }
        XCTAssertThrowsError(try ClientKey(file: Data(#"{"web":{"client_id":"i"}}"#.utf8)))
        XCTAssertThrowsError(try ClientKey(file: Data("junk".utf8)))
    }
}

func eq<T: Equatable>(_ a: T, _ b: T, _ m: String = "", file: StaticString = #filePath, line: UInt = #line) { XCTAssertEqual(a, b, m, file: file, line: line) }
