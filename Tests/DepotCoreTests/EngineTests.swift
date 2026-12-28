import XCTest
@testable import DepotCore

final class EngineTests: XCTestCase {
    var root: URL!, p: Project!
    var fm: FileManager { .default }
    var engine: Engine { Engine(p) }

    override func setUpWithError() throws {
        root = fm.temporaryDirectory.appendingPathComponent("depot-" + UUID().uuidString)
        for d in ["work", "drive"] { try fm.createDirectory(at: root.appendingPathComponent(d), withIntermediateDirectories: true) }
        p = Project(name: "Shot", source: root.path + "/work", destination: root.path + "/drive", keepVersions: 2)
    }
    override func tearDown() { try? fm.removeItem(at: root) }

    func write(_ path: String, _ s: String) throws {
        let u = root.appendingPathComponent("work/" + path)
        try fm.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true)
        try s.write(to: u, atomically: true, encoding: .utf8)
    }
    func remove(_ path: String) throws { try fm.removeItem(at: root.appendingPathComponent("work/" + path)) }
    func read(_ path: String) -> String? { try? String(contentsOf: root.appendingPathComponent(path), encoding: .utf8) }
    func kinds() throws -> [String: ChangeKind] {
        Dictionary(uniqueKeysWithValues: try engine.changes().changes.map { ($0.path, $0.kind) })
    }
    @discardableResult func submitAll(_ note: String = "") throws -> SubmitOutcome {
        let r = try engine.submit(try engine.changes().changes.map { var c = $0; if c.kind == .deleted { c.marked = true }; return c }, note: note, remove: { try FileManager.default.removeItem(at: $0) })
        if r.submit != nil { p.hasSubmitted = true }
        return r
    }

    func testAddedUpdatedDeletedThenClean() throws {
        try write("a.blend", "one"); try write("tex/wood é.png", "w"); try write("gone.txt", "g")
        XCTAssertEqual(try kinds(), ["a.blend": .added, "tex/wood é.png": .added, "gone.txt": .added])
        XCTAssertTrue(try submitAll("first").failures.isEmpty)
        XCTAssertEqual(try kinds(), [:])
        try write("a.blend", "two"); try remove("gone.txt"); try write("new.txt", "n")
        XCTAssertEqual(try kinds(), ["a.blend": .updated, "gone.txt": .deleted, "new.txt": .added])
        XCTAssertEqual(read("drive/Shot/Current/a.blend"), "one", "nothing reaches Drive before Submit")
        try submitAll("second")
        XCTAssertEqual(read("drive/Shot/Current/a.blend"), "two")
        XCTAssertEqual(read("drive/Shot/Old versions/a (v1).blend"), "one")
        XCTAssertNil(read("drive/Shot/Current/gone.txt"))
        XCTAssertEqual(read("drive/Shot/Deleted/Current/gone.txt"), "g")
        XCTAssertEqual(try engine.loadManifest().submits.map(\.note), ["first", "second"])
    }

    func testOnlyChosenFilesAreSubmitted() throws {
        try write("a", "1"); try write("b", "2")
        _ = try engine.submit(try engine.changes().changes.filter { $0.path == "a" }, note: "")
        XCTAssertEqual(try kinds(), ["b": .added])
    }

    func testResavedWithoutEditsIsNotAChange() throws {
        try write("a", "same"); try submitAll()
        try fm.setAttributes([.modificationDate: Date(timeIntervalSinceNow: 500)], ofItemAtPath: p.source + "/a")
        XCTAssertEqual(try kinds(), [:])
    }

    func testVersionLimitKeepsNewest() throws {
        for i in 1...5 { try write("a.txt", "version number \(i)"); try submitAll() }
        let rec = try XCTUnwrap(engine.loadManifest().files["a.txt"])
        XCTAssertEqual(rec.rev, 5)
        XCTAssertEqual(rec.older.map(\.rev), [3, 4])
        XCTAssertNil(read("drive/Shot/Old versions/a (v2).txt"))
        XCTAssertEqual(read("drive/Shot/Old versions/a (v3).txt"), "version number 3")
    }

    func testRestoreNeverOverwrites() throws {
        try write("a.txt", "old"); try submitAll(); try write("a.txt", "newer"); try submitAll()
        let url = try engine.restore("a.txt", rev: 1)
        XCTAssertEqual(url.lastPathComponent, "a (restored v1).txt")
        XCTAssertEqual(read("work/a.txt"), "newer")
        XCTAssertEqual(read("work/a (restored v1).txt"), "old")
    }

    func testDeletedFileCanBeAddedAgain() throws {
        try write("d/a.txt", "x"); try submitAll(); try remove("d"); try submitAll()
        XCTAssertThrowsError(try engine.restore("d/a.txt", rev: 1)); try write("d/a.txt", "x")
        XCTAssertEqual(try kinds(), ["d/a.txt": .added])
        XCTAssertEqual(try kinds(), ["d/a.txt": .added])
        try submitAll()
        XCTAssertEqual(try engine.loadManifest().files["d/a.txt"]?.rev, 2)
        XCTAssertEqual(read("drive/Shot/Current/d/a.txt"), "x")
        XCTAssertNil(read("drive/Shot/Deleted/Current/d/a.txt"), "the old copy isn't left behind")
    }

    func testUnpluggedDriveIsNeverAMassDelete() throws {
        try write("a", "1"); try submitAll()
        try fm.moveItem(atPath: p.source, toPath: p.source + "-off")
        XCTAssertThrowsError(try engine.changes()) { XCTAssertEqual($0 as? DepotError, .sourceMissing(p.source)) }
    }

    func testUnreadableFolderFailsInsteadOfDeleting() throws {
        try write("d/a", "1"); try submitAll()
        let d = p.source + "/d"
        try fm.setAttributes([.posixPermissions: 0], ofItemAtPath: d)
        defer { try? fm.setAttributes([.posixPermissions: 0o755], ofItemAtPath: d) }
        XCTAssertThrowsError(try engine.changes())
    }

    func testMissingOrBrokenHistoryStops() throws {
        try write("a", "1"); try submitAll()
        let h = root.path + "/drive/Shot/.depot/history.json"
        try "junk".write(toFile: h, atomically: true, encoding: .utf8)
        XCTAssertThrowsError(try submitAll()) { XCTAssertEqual($0 as? DepotError, .historyUnreadable) }
        try fm.removeItem(atPath: h)
        XCTAssertThrowsError(try submitAll()) { XCTAssertEqual($0 as? DepotError, .historyMissing) }
        XCTAssertEqual(read("drive/Shot/Current/a"), "1")
    }

    func testIgnoredFiles() throws {
        try write("a.blend1", "x"); try write(".DS_Store", "x"); try write("cache/sim.vdb", "x"); try write("a.blend", "x")
        try submitAll()
        p.ignore.append("cache")
        XCTAssertEqual(try kinds(), [:], "a newly ignored file is not a delete")
        XCTAssertNil(read("drive/Shot/Current/a.blend1"))
    }

    func testCancelKeepsFinishedFilesOnly() throws {
        for i in 0..<5 { try write("f\(i)", "data\(i)") }
        var n = 0
        let r = try engine.submit(try engine.changes().changes, note: "", progress: { _ in n += 1 }, isCancelled: { n >= 2 })
        XCTAssertTrue(r.cancelled)
        XCTAssertEqual(try engine.changes().changes.count, 5 - (r.submit?.files.count ?? 0))
        XCTAssertEqual(try fm.contentsOfDirectory(atPath: root.path + "/drive/Shot/.depot/incoming"), [])
    }

    func testOneBadFileDoesNotStopTheRest() throws {
        try write("bad", "1"); try write("good", "2")
        try fm.setAttributes([.posixPermissions: 0], ofItemAtPath: p.source + "/bad")
        let r = try submitAll()
        XCTAssertEqual(r.failures.map(\.path), ["bad"])
        XCTAssertEqual(try kinds(), ["bad": .added])
    }

    func testInterruptedSubmitRecovers() throws {
        try write("a", "one"); try submitAll()
        // Crash after the old copy moved away, before the new one arrived.
        try fm.removeItem(atPath: root.path + "/drive/Shot/Current/a")
        try write("a", "two!"); try submitAll()
        XCTAssertEqual(read("drive/Shot/Current/a"), "two!")
        XCTAssertEqual(try kinds(), [:])
    }

    func testOverlappingFoldersRefused() throws {
        p.destination = p.source
        XCTAssertThrowsError(try engine.changes()) { XCTAssertEqual($0 as? DepotError, .overlapping) }
    }

    func testLargeProject() throws {
        for i in 0..<2000 { try write("folder\(i % 40)/file\(i).txt", "content \(i)") }
        let r = try submitAll()
        XCTAssertEqual(r.submit?.files.count, 2000)
        let t = Date()
        XCTAssertEqual(try kinds(), [:])
        XCTAssertLessThan(Date().timeIntervalSince(t), 2, "checking an unchanged project should feel instant")
    }

    func testFileThatComesBackDuringSubmitIsNotDeleted() throws {
        try write("a", "1"); try submitAll(); try remove("a")
        let c = try engine.changes().changes
        try write("a", "back")
        let r = try engine.submit(c, note: "", remove: { _ in XCTFail() })
        XCTAssertNil(r.submit); XCTAssertEqual(read("work/a"), "back"); XCTAssertEqual(read("drive/Shot/Current/a"), "1")
    }

    func testRevertBringsBackSubmittedVersion() async throws {
        try write("edit", "good"); try write("gone", "g"); try submitAll(); try write("edit", "messed up"); try remove("gone")
        var binned: [String?] = []
        let r = try await engine.get(["edit", "gone"], away: AwayList(root.appendingPathComponent("away.json")), replace: true, remove: { binned.append(try? String(contentsOf: $0, encoding: .utf8)); try FileManager.default.removeItem(at: $0) })
        XCTAssertEqual(r.done, ["edit", "gone"]); XCTAssertEqual(binned, ["messed up"])
        XCTAssertEqual(read("work/edit"), "good"); XCTAssertEqual(read("work/gone"), "g"); XCTAssertEqual(try kinds(), [:])
    }

    func testMarkForDeleteThenGoneAfter30Days() throws {
        for s in ["one", "two!"] { try write("a.txt", s); try submitAll() }
        try write("keep", "k"); try submitAll()
        let c = try engine.changes(marked: ["a.txt"]).changes
        XCTAssertEqual(c.map(\.kind), [.deleted]); XCTAssertTrue(c[0].marked && c[0].here)
        XCTAssertEqual(read("work/a.txt"), "two!", "nothing happens before Submit")
        var gone: [String] = []
        let r = try engine.submit(c, note: "", remove: { gone.append($0.lastPathComponent); try FileManager.default.removeItem(at: $0) })
        XCTAssertTrue(r.failures.isEmpty); XCTAssertEqual(gone, ["a.txt"])
        for p in ["work/a.txt", "drive/Shot/Current/a.txt"] { XCTAssertNil(read(p)) }
        XCTAssertNil(read("drive/Shot/Old versions/a (v1).txt"))
        XCTAssertEqual(read("drive/Shot/Deleted/Old versions/a (v1).txt"), "one"); XCTAssertEqual(read("drive/Shot/Deleted/Current/a.txt"), "two!")
        XCTAssertEqual(read("drive/Shot/Current/keep"), "k"); XCTAssertEqual(read("work/keep"), "k")
        XCTAssertEqual(try kinds(), [:])
        for (days, left) in [(29.0, 2), (31, 0)] {   // submits made later
            try write("keep", "day \(days)"); gone = []
            _ = try engine.submit(try engine.changes().changes, note: "", now: Date(timeIntervalSinceNow: days * 86400), remove: { gone.append($0.lastPathComponent); try FileManager.default.removeItem(at: $0) })
            XCTAssertEqual(gone.count, 2 - left); XCTAssertEqual(read("drive/Shot/Deleted/Current/a.txt") != nil, left > 0)
            XCTAssertEqual(read("drive/Shot/Deleted/Old versions/a (v1).txt") != nil, left > 0)
        }
        XCTAssertFalse(try engine.loadManifest().files["a.txt"]!.canBringBack)
    }

    func testBringBackAfterDelete() async throws {
        let away = AwayList(root.appendingPathComponent("away.json"))
        for s in ["one", "two!"] { try write("d/a.txt", s); try submitAll() }
        for _ in 0..<2 {   // deleting, bringing back and deleting again all work
            try remove("d"); try submitAll()
            XCTAssertNil(read("drive/Shot/Current/d/a.txt"))
            let r = try await engine.bringBack(["d/a.txt"], away: away)
            XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); XCTAssertEqual(r.done, ["d/a.txt"])
            XCTAssertEqual(read("work/d/a.txt"), "two!"); XCTAssertEqual(read("drive/Shot/Current/d/a.txt"), "two!"); XCTAssertEqual(read("drive/Shot/Old versions/d/a (v1).txt"), "one")
            XCTAssertEqual(try kinds(), [:])
        }
        let again = try await engine.bringBack(["d/a.txt"], away: away)
        XCTAssertEqual(again.done, []); XCTAssertEqual(again.failures.count, 1)
    }

    func testGetLatestReplacesOnlySubmittedVersions() async throws {
        for s in ["one", "two!"] { try write("a", s); try write("b", s); try submitAll() }
        try write("a", "one"); try write("b", "own")
        XCTAssertEqual(try engine.changes().changes.map(\.behind), [true, false])
        var gone = 0
        let r = try await engine.get(["a", "b"], away: AwayList(root.appendingPathComponent("away.json")), remove: { gone += 1; try FileManager.default.removeItem(at: $0) })
        XCTAssertEqual(r.done, ["a"]); XCTAssertEqual(r.failures.map(\.path), ["b"]); XCTAssertEqual(gone, 1)
        XCTAssertEqual(read("work/a"), "two!"); XCTAssertEqual(read("work/b"), "own")
    }

    func testKeepOnlyStoredAndGetWithFolder() async throws {
        try write("a", "one"); try write("b", "two"); try submitAll(); try write("b", "TWO")
        let away = AwayList(root.appendingPathComponent("away.json"))
        let r = try engine.keepOnlyStored(["a", "b"], away: away, remove: { try FileManager.default.removeItem(at: $0) })
        XCTAssertEqual(r.done, ["a"]); XCTAssertEqual(r.failures.map(\.path), ["b"]); XCTAssertEqual(read("work/b"), "TWO")
        XCTAssertEqual(try engine.changes(away: away.paths).changes.map(\.path), ["b"])
        XCTAssertEqual(AwayList(root.appendingPathComponent("away.json")).paths, ["a"], "remembered after reopening")
        let g = try await engine.get(["a", "b"], away: away)
        XCTAssertEqual(g.done, ["a"]); XCTAssertEqual(read("work/a"), "one"); XCTAssertEqual(read("work/b"), "TWO")
        XCTAssertThrowsError(try engine.checkSpace(.max / 2))
    }
}
