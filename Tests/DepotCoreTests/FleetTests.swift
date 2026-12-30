import XCTest
@testable import DepotCore

/// Two computers on one Google account, each with its own project folder, on the pretend Drive.
final class FleetTests: XCTestCase {
    final class PC {
        let name: String, work: URL, state: URL, api: DriveAPI, fleet: Fleet, seen: SeenList, away: AwayList
        var engine: DriveEngine, p: Project
        init(_ name: String, _ root: URL, _ base: URL, _ project: String = "Shoot") {
            self.name = name; work = root.appendingPathComponent(name + "/work"); state = root.appendingPathComponent(name + "/state")
            for u in [work, state] { try! FileManager.default.createDirectory(at: u, withIntermediateDirectories: true) }
            let e = GoogleEndpoints(test: base), key = try! ClientKey(file: Data(#"{"installed":{"client_id":"i"}}"#.utf8))
            api = DriveAPI(tokens: TokenSource(key: key, refreshToken: "r", endpoints: e), endpoints: e, chunk: 256 << 10, retryUnit: 0.02)
            fleet = Fleet(api: api, id: "id-" + name, name: name, signIn: "in-" + name, cache: state.appendingPathComponent("computers.json"))
            seen = SeenList(state.appendingPathComponent("seen.json")); away = AwayList(state.appendingPathComponent("away.json"))
            p = Project(name: project, source: work.path, destination: "", keepVersions: 2); p.useDrive = true
            engine = DriveEngine(p, api: api, stateFolder: state, fleet: fleet, seen: seen)
        }
        func write(_ path: String, _ s: String) throws {
            let u = work.appendingPathComponent(path)
            try FileManager.default.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true); try Data(s.utf8).write(to: u, options: .atomic)
        }
        func read(_ path: String) -> String? { try? String(contentsOf: work.appendingPathComponent(path), encoding: .utf8) }
        func delete(_ path: String) throws { try FileManager.default.removeItem(at: work.appendingPathComponent(path)) }
        func scan() async throws -> Scan { try await engine.changes(away: away.paths) }
        func look() async throws -> Scan { try await engine.sync(); return try await scan() }
        @discardableResult func submit(_ note: String = "", keepOut: Bool = false) async throws -> SubmitOutcome {
            let c = try await scan().changes
            return try await engine.submit(c, note: note, keepOut: keepOut, remove: { try FileManager.default.removeItem(at: $0) })
        }
        @discardableResult func get(_ paths: [String]) async throws -> TransferOutcome { try await engine.get(paths, away: away, remove: { try FileManager.default.removeItem(at: $0) }) }
        func holders() async throws -> [String: String] { try await fleet.refresh(); return await fleet.holders(p.name).mapValues { $0.mine ? "me" : $0.name } }
    }
    var root: URL!, server: Process!, base: URL!, home: PC!, office: PC!

    override func setUp() async throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("depot-fleet-" + UUID().uuidString)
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

    func testNewFilesAreNotDeletes() async throws {
        try home.write("a", "1"); try await home.submit()
        eq(try await office.look().fresh, ["a"]); try await office.get(["a"]); eq(try await office.scan().fresh, [])
        try office.write("raw/b", "2"); try await office.submit("shoot")
        let s = try await home.look()
        XCTAssertEqual(s.changes, []); XCTAssertEqual(s.fresh, ["raw/b"]); XCTAssertEqual(s.manifest.lastBy("raw/b"), "Office PC")
        // Submitting something else must leave the new file alone.
        try home.write("c", "3"); try await home.submit()
        eq(try await office.look().fresh, ["c"]); eq(try await office.scan().manifest.files["raw/b"]?.deleted, false)
        try await home.get(["raw/b"]); XCTAssertEqual(home.read("raw/b"), "2")
        // Once it has been here, removing it is a real delete.
        try home.delete("raw/b"); eq(try await home.scan().changes.map(\.kind), [.deleted]); eq(try await home.scan().fresh, [])
    }

    func testMarkedNewFileIsADelete() async throws {
        try home.write("a", "1"); try await home.submit(); try await office.engine.sync()
        let s = try await office.engine.changes(marked: ["a"])
        XCTAssertEqual(s.fresh, []); XCTAssertEqual(s.changes.map(\.marked), [true])
    }

    func testDeletedElsewhere() async throws {
        try home.write("a", "1"); try home.write("b", "2"); try await home.submit(); try await office.get(try await office.look().fresh)
        try office.delete("a"); try office.delete("b"); try await office.submit()
        var s = try await home.look()
        XCTAssertEqual(s.changes, []); XCTAssertEqual(s.gone.map(\.path), ["a", "b"]); XCTAssertEqual(home.read("a"), "1")
        try home.seen.forget(["a"]); try home.delete("b")          // Keep and Add Again, and Move to Trash
        s = try await home.scan(); XCTAssertEqual(s.changes.map(\.kind), [.added]); XCTAssertEqual(s.gone, [])
        try await home.submit(); eq(try await office.look().fresh, ["a"])
        // A new file with the name of one deleted here is just new.
        try home.delete("a"); try await home.submit(); try home.write("a", "x")
        eq(try await home.scan().changes.map(\.kind), [.added])
    }

    func testOlderCopyAndBothEdited() async throws {
        try home.write("a", "one"); try home.write("b", "one"); try await home.submit(); try await office.get(["a", "b"].filter { _ in true })
        try await office.engine.sync(); try await office.get(["a", "b"])
        // More versions than are kept, so the first one is no longer in the history.
        for i in 0..<5 { try home.write("a", "version \(i)"); try home.write("b", "version \(i)"); try await home.submit() }
        try office.write("b", "office edit")
        let c = try await office.look().changes
        XCTAssertEqual(c.map(\.path), ["a", "b"]); XCTAssertEqual(c.map(\.behind), [true, false]); XCTAssertEqual(c.map(\.clash), [false, true])
        XCTAssertEqual(c.map(\.kind), [.updated, .updated])
        // Editing again straight after a submit is an ordinary edit.
        try home.write("a", "again"); try await home.submit(); try home.write("a", "and again")
        eq(try await home.scan().changes.map { $0.clash || $0.behind }, [false])
    }

    func testSubmitStopsForANewerVersion() async throws {
        try home.write("a", "one"); try await home.submit(); try await office.engine.sync(); try await office.get(["a"])
        try office.write("a", "office"); let old = try await office.scan().changes
        try home.write("a", "home"); try await home.submit()
        let r = try await office.engine.submit(old, note: "")
        XCTAssertNil(r.submit); XCTAssertEqual(r.failures.map(\.message), [DepotError.newerInDrive("Home Mac").localizedDescription])
        XCTAssertEqual(office.read("a"), "office"); eq(try await home.look().manifest.files["a"]?.rev, 2)
        // Seen and chosen again, it goes through, and the other one is kept as an older version.
        try await office.submit(); eq(try await home.look().manifest.files["a"]?.rev, 3); eq(try await home.scan().changes.map(\.behind), [true])
    }

    func testCheckOut() async throws {
        try home.write("a", "1"); try home.write("b", "1"); try await home.submit(); try await office.engine.sync(); try await office.get(["a", "b"])
        eq(try await home.fleet.checkOut(["a"], in: "Shoot"), [:])
        eq(try await office.holders(), ["a": "Home Mac"]); eq(try await home.holders(), ["a": "me"])
        eq(try await office.fleet.checkOut(["a", "b"], in: "Shoot"), ["a": "Home Mac"]); eq(try await home.holders(), ["a": "me", "b": "Office PC"])
        eq(await home.fleet.holders("Another project"), [:])
        // A file someone else has can't be submitted. The rest goes.
        try office.write("a", "22"); try office.write("b", "22")
        let r = try await office.submit()
        XCTAssertEqual(r.submit?.files.map(\.path), ["b"]); XCTAssertEqual(r.failures.map(\.message), [DepotError.checkedOut("Home Mac").localizedDescription])
        eq(try await home.holders(), ["a": "me"], "b was handed back by the submit"); XCTAssertEqual(office.read("a"), "22")
        // Kept on request.
        try home.write("a", "333"); try await home.submit(keepOut: true); eq(try await office.holders(), ["a": "Home Mac"])
        try await home.fleet.undoCheckOut(["a"], in: "Shoot"); eq(try await office.holders(), [:])
    }

    func testTakeOver() async throws {
        try home.write("a", "1"); try await home.submit()
        try await home.fleet.checkOut(["a"], in: "Shoot"); eq(try await office.fleet.checkOut(["a"], in: "Shoot", takeOver: true), [:])
        eq(try await home.holders(), ["a": "Office PC"]); eq(try await office.holders(), ["a": "me"])
        try await office.fleet.undoCheckOut(["a"], in: "Shoot"); eq(try await home.holders(), [:], "the old one doesn't come back")
        eq(try await home.fleet.checkOut(["a"], in: "Shoot"), [:]); eq(try await office.holders(), ["a": "Home Mac"])
    }

    func testBothCheckOutAtOnce() async throws {
        try home.write("a", "1"); try await home.submit(); try await office.fleet.refresh()
        for i in 0..<8 {
            let f = "file \(i)", h = home.fleet, o = office.fleet
            async let x = h.checkOut([f], in: "Shoot"), y = o.checkOut([f], in: "Shoot")
            let (a, b) = try await (x, y)
            XCTAssertFalse(a.isEmpty && b.isEmpty, "both think they have it")
            let now = try await home.holders()[f], there = try await office.holders()[f]
            XCTAssertEqual(now, a.isEmpty ? "me" : b.isEmpty ? "Office PC" : nil); XCTAssertEqual(there, b.isEmpty ? "me" : a.isEmpty ? "Home Mac" : nil)
        }
    }

    func testOnlyOneSubmitsAtATime() async throws {
        try home.write("x", "1"); try await home.submit(); try await office.engine.sync()
        for i in 0..<30 { try home.write("h\(i)", "h\(i)"); try office.write("o\(i)", "o\(i)") }
        let h = home!, o = office!
        async let x: SubmitOutcome? = try? h.submit("home"), y: SubmitOutcome? = try? o.submit("office")
        let both = await [x, y]
        XCTAssertGreaterThan(both.compactMap { $0 }.count, 0)
        for pc in [h, o] { for _ in 0..<5 { if try await pc.look().changes.isEmpty { break }; _ = try? await pc.submit("again") } }
        let m = try await home.look().manifest
        XCTAssertEqual(m.files.count, 61); XCTAssertEqual(m.submits.map(\.number), Array(1...m.submits.count))
        XCTAssertEqual(m.submits.flatMap(\.files).count, 61, "nothing lost and nothing sent twice"); XCTAssertEqual(m.submits[0].by, "Home Mac")
    }

    func testBusyThenAbandonedSubmit() async throws {
        try home.write("a", "1"); try await home.submit(); try await office.engine.sync(); try office.write("b", "2")
        try await home.fleet.lock("Shoot")
        do { try await office.submit(); XCTFail() } catch { XCTAssertEqual(error as? DepotError, .submittingElsewhere("Home Mac")) }
        eq(try await office.scan().changes.map(\.path), ["b"])
        try await office.fleet.lock("Another project"); await office.fleet.unlock("Another project", release: [])
        // The other computer went quiet, as after a crash.
        try await post("_age", ["seconds": 400])
        let r = try await office.submit(); XCTAssertEqual(r.submit?.number, 2)
        // It opens again: its old turn is forgotten.
        home = PC("Home Mac", root, base); try await home.fleet.refresh(); try office.write("c", "3"); try await office.submit()
        eq(try await home.look().manifest.submits.count, 3)
    }

    func testHistoryChangedUnderneathIsNeverOverwritten() async throws {
        try home.write("a", "1"); try await home.submit(); try await office.engine.sync(); try await office.get(["a"])
        // Home has files uploaded but its history never got out, while Office carried on.
        for i in 0..<3 { try home.write("n\(i)", "new") }; try home.write("a", "home edit")
        let list = try await home.scan().changes, engine = home.engine
        let reached = DispatchSemaphore(value: 0), go = DispatchSemaphore(value: 0), once = NSLock()
        let t = Task { try await engine.submit(list, note: "slow", parallel: 1, progress: { if $0.path == "n2", once.try() { reached.signal(); go.wait() } }) }
        await withCheckedContinuation { c in DispatchQueue.global().async { reached.wait(); c.resume() } }
        // An older Depot, which knows nothing about turns.
        let old = DriveEngine(office.p, api: office.api, stateFolder: root)
        try office.write("a", "office edit"); try await old.sync()
        _ = try await old.submit(try await old.changes().changes.filter { $0.path == "a" }, note: "old Depot"); go.signal()
        do { let r = try await t.value; XCTAssertNil(r.submit, "\(r)") } catch { XCTAssertEqual(error as? DepotError, .historyMoved) }
        let s = try await home.look()
        XCTAssertEqual(s.manifest.submits.map(\.note), ["", "old Depot"])
        XCTAssertEqual(s.changes.map(\.path), ["a", "n0", "n1", "n2"], "all still waiting here"); XCTAssertEqual(s.changes.first?.clash, true); XCTAssertEqual(s.changes.first?.behind, false)
        try await home.submit("again")
        struct T: Decodable { var live: [String] }
        let live = try JSONDecoder().decode(T.self, from: try await URLSession.shared.data(from: base.appendingPathComponent("_tree")).0).live.filter { $0.contains("Current/") }
        XCTAssertEqual(live, ["a", "n0", "n1", "n2"].map { "Depot/Shoot/Current/" + $0 }, "no leftovers")
    }

    func testLostReplyToHistoryIsNotAConflict() async throws {
        try home.write("a", "1"); try await home.submit()
        let u = home.state.appendingPathComponent("drive-\(home.p.id.uuidString).json")
        var s = try JSONSerialization.jsonObject(with: Data(contentsOf: u)) as! [String: Any]
        s["stamp"] = "older"; s["dirty"] = true; try JSONSerialization.data(withJSONObject: s).write(to: u)
        let e = DriveEngine(home.p, api: home.api, stateFolder: home.state, fleet: home.fleet, seen: home.seen)
        try home.write("b", "2"); try await e.sync()
        let r = try await e.submit(try await e.changes().changes, note: ""); XCTAssertTrue(r.failures.isEmpty); XCTAssertEqual(r.submit?.number, 2)
    }

    func testComputersAndNames() async throws {
        try await home.fleet.refresh(); eq(await home.fleet.computers, [], "nothing is made in Drive before the first submit")
        try home.write("a", "1"); try await home.submit(); try await office.fleet.refresh(); try await office.fleet.rename("Editing PC")
        try await home.fleet.refresh()
        let c = await home.fleet.computers
        XCTAssertEqual(c.map(\.name), ["Home Mac", "Editing PC"]); XCTAssertEqual(c.map(\.mine), [true, false]); XCTAssertLessThan(abs(c[1].used.timeIntervalSinceNow), 5)
        eq(try await home.api.projectNames(), ["Shoot"], "the small files are not taken for projects")
        // Known without a connection, after reopening.
        server.terminate(); home = PC("Home Mac", root, base); eq(await home.fleet.computers.map(\.name), ["Home Mac", "Editing PC"])
    }

    func testLogOutAll() async throws {
        try home.write("a", "1"); try await home.submit(); try await office.fleet.refresh()
        try await home.fleet.logOutAll(); try await post("_fault", ["revoked": false])   // even if Google had left the other sign-in alone
        try await office.fleet.refresh(); eq(await office.fleet.isLoggedOut, true); eq(await office.fleet.computers.map(\.loggedOut), [true, true])
        let again = Fleet(api: office.api, id: "id-Office PC", name: "Office PC", signIn: "new", cache: root.appendingPathComponent("c.json"))
        try await again.refresh(); eq(await again.isLoggedOut, false)
        try await post("_fault", ["revoked": true]); let fresh = PC("Third", root, base)
        do { _ = try await fresh.api.account(); XCTFail() } catch { XCTAssertEqual(error as? DriveError, .signInExpired) }
    }

    func testProjectFromBeforeThisVersion() async throws {
        try home.write("a", "1"); try home.write("b", "1"); try await home.submit()
        try home.delete("a"); try home.write("b", "2"); home.p.hasSubmitted = true
        let u = root.appendingPathComponent("fresh.json"), e = DriveEngine(home.p, api: home.api, stateFolder: home.state, fleet: home.fleet, seen: SeenList(u))
        let s = try await e.changes()
        XCTAssertEqual(s.fresh, []); XCTAssertEqual(s.changes.map(\.kind), [.deleted, .updated]); XCTAssertEqual(s.changes.map(\.clash), [false, false])
    }

    /// Run by "Windows Build/scripts/with-mac.sh": the Mac's half of a project shared with the Windows app.
    func testWithWindows() async throws {
        let env = ProcessInfo.processInfo.environment
        guard let step = env["DEPOT_STEP"], let u = env["DEPOT_URL"].flatMap(URL.init(string:)), let folder = env["DEPOT_FOLDER"] else { return }
        let mac = PC("Mac", URL(fileURLWithPath: folder), u); try await mac.fleet.refresh()
        switch step {
        case "1":
            try mac.write("a é.txt", "one"); try mac.write("raw/x", "one"); try mac.write("same", "same"); try mac.write("card/1.raw", "photo 1"); try mac.write("card/2.raw", "photo 2"); try mac.write("Caps/Shot", "shot"); try await mac.submit("from the Mac"); eq(try await mac.fleet.checkOut(["a é.txt"], in: "Shoot"), [:])
        case "2":
            let s = try await mac.look(); XCTAssertEqual(s.changes.map(\.path), ["raw/x"]); XCTAssertEqual(s.changes.map(\.behind), [true]); XCTAssertEqual(s.fresh, ["win.txt"]); XCTAssertEqual(s.manifest.lastBy("raw/x"), "Windows PC")
            eq(try await mac.holders(), ["a é.txt": "me", "raw/x": "Windows PC"]); eq(try await mac.get(["raw/x", "win.txt"]).done.count, 2); XCTAssertEqual(mac.read("raw/x"), "two from Windows"); eq(try await mac.scan().changes, [])
            try mac.write("raw/x", "three"); let r = try await mac.submit(); XCTAssertNil(r.submit); XCTAssertEqual(r.failures.map(\.message), [DepotError.checkedOut("Windows PC").localizedDescription])
            try mac.write("raw/x", "two from Windows"); try mac.delete("a é.txt"); let d = try await mac.submit("deleted on the Mac"); XCTAssertEqual(d.submit?.number, 4)
            // Windows moved one file. This Mac moves another, and renames a folder only in its capitals.
            let m = try await mac.scan(); XCTAssertEqual(m.moving.map(\.path), ["2026/one.raw"]); XCTAssertEqual(m.moving.first?.from, "card/1.raw"); eq(try await mac.get(["2026/one.raw"]).failures.count, 0); XCTAssertEqual(mac.read("2026/one.raw"), "photo 1"); XCTAssertNil(mac.read("card/1.raw"))
            try MoveTests.shift(mac.work, "card/2.raw", "2026/two.raw"); XCTAssertEqual(rename(mac.work.path + "/Caps", mac.work.path + "/caps"), 0)
            let t = try await mac.submit("moved on the Mac"); XCTAssertTrue(t.failures.isEmpty); XCTAssertEqual(t.submit?.files.map(\.from), ["card/2.raw", "Caps/Shot"])
        default:
            let s = try await mac.look(); XCTAssertEqual(s.fresh, ["a é.txt"]); XCTAssertEqual(s.changes, []); XCTAssertEqual(s.manifest.submits.map(\.by), ["Mac", "Windows PC", "Windows PC", "Mac", "Mac", "Windows PC"]); eq(try await mac.get(["a é.txt"]).done, ["a é.txt"]); XCTAssertEqual(mac.read("a é.txt"), "one")
            eq(await mac.fleet.computers.map(\.name).sorted(), ["Mac", "Windows PC"])
            try await mac.fleet.logOutAll()
        }
    }
}
