import XCTest
@testable import DepotCore

/// Only when asked for, with a real sign-in: DEPOT_REAL is a folder with the key file. Everything goes into its own project folders, which end up in Drive's bin.
final class RealDriveTests: XCTestCase {
    func testRealDrive() async throws {
        guard let real = ProcessInfo.processInfo.environment["DEPOT_REAL"].map({ URL(fileURLWithPath: $0) }) else { return }
        let key = try ClientKey(file: Data(contentsOf: real.appendingPathComponent("key.json"))), saved = real.appendingPathComponent("signin")
        if !FileManager.default.fileExists(atPath: saved.path) {
            let r = try await GoogleSignIn.signIn(key: key) { u in let p = Process(); p.executableURL = URL(fileURLWithPath: "/usr/bin/open"); p.arguments = [u.absoluteString]; try? p.run() }
            FileManager.default.createFile(atPath: saved.path, contents: Data(r.utf8), attributes: [.posixPermissions: 0o600])
        }
        let refresh = try String(contentsOf: saved, encoding: .utf8)
        func round(_ name: String, _ count: Int, small: Int, parallel: Int) async throws {
            let root = FileManager.default.temporaryDirectory.appendingPathComponent("depot-real-" + UUID().uuidString); defer { try? FileManager.default.removeItem(at: root) }
            func write(_ p: String, _ d: Data) throws { let u = root.appendingPathComponent("work/" + p); try FileManager.default.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true); try d.write(to: u) }
            for i in 0..<count { try write("folder \(i % 40)/file \(i).bin", Data((0..<(2000 + Int.random(in: 0..<180_000))).map { _ in UInt8.random(in: 0...255) })) }
            let edge = Data((0..<5_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31 ^ $0 >> 9) })
            try write("empty.txt", Data()); try write("wood é's.txt", Data("w".utf8)); try write("edge.bin", edge); try write("over.bin", edge + [1])
            try write("pic.jpg", Data(contentsOf: real.appendingPathComponent("pic.jpg"))); try write("page.html", Data("<p>hi</p>".utf8))
            try FileManager.default.createDirectory(at: root.appendingPathComponent("state"), withIntermediateDirectories: true)
            var p = Project(name: name, source: root.path + "/work", destination: "", keepVersions: 2); p.useDrive = true
            let api = DriveAPI(tokens: TokenSource(key: key, refreshToken: refresh), small: small), e = DriveEngine(p, api: api, stateFolder: root.appendingPathComponent("state"))
            func submit(_ what: String) async throws {
                let list = try await e.changes().changes, t = Date(), r = try await e.submit(list, note: what, parallel: parallel), s = Date().timeIntervalSince(t)
                XCTAssertTrue(r.failures.isEmpty, "\(r.failures)"); XCTAssertEqual(r.submit?.files.count, list.count)
                print("REAL \(name), \(what): \(list.count) files in \(Int(s)) s, \(String(format: "%.1f", Double(list.count) / s)) a second, asked to slow down: \(api.limited)"); fflush(stdout)
            }
            try await submit("new files")
            let m = try await e.changes(); XCTAssertEqual(m.changes, [])
            for n in ["pic.jpg", "page.html", "empty.txt", "wood é's.txt", "folder 1/file 1.bin"] {
                struct R: Decodable { var mimeType: String; var modifiedTime: String; var name: String }
                let r = try JSONDecoder().decode(R.self, from: try await api.send("GET", URL(string: "https://www.googleapis.com/drive/v3/files/\(m.manifest.files[n]!.driveID!)?fields=mimeType,modifiedTime,name")!).0)
                print("REAL   \(r.name) is \(r.mimeType), \(r.modifiedTime)")
            }
            for i in 0..<40 { try write("folder \(i % 40)/file \(i).bin", Data("changed \(i)".utf8)) }
            try await submit("updates")
            try FileManager.default.removeItem(at: root.appendingPathComponent("work/edge.bin")); _ = try await e.restore("edge.bin", rev: 1)
            XCTAssertEqual(try Data(contentsOf: root.appendingPathComponent("work/edge.bin")), edge)
            let depot = try await api.find("Depot", in: "root", folder: true)!, mine = try await api.find(name, in: depot.id, folder: true)!
            // Nothing doubled or left over, by Google's own list.
            let files = try await api.find("Current", in: mine.id, folder: true)!, one = try await api.files(in: files.id)
            XCTAssertEqual(one.count, 6); XCTAssertEqual(Set(one.map(\.name)).count, 6)
        }
        if ProcessInfo.processInfo.environment["DEPOT_CLEAN"] != nil { return try await clean(DriveAPI(tokens: TokenSource(key: key, refreshToken: refresh))) }
        if ProcessInfo.processInfo.environment["DEPOT_OLD"] != nil { try await round("Depot speed test (old way)", 120, small: -1, parallel: 4) }
        for n in (ProcessInfo.processInfo.environment["DEPOT_PARALLEL"] ?? "12").split(separator: " ").compactMap({ Int($0) }) {
            try await round("Depot speed test (\(n) at once, \(Int(Date().timeIntervalSince1970)))", Int(ProcessInfo.processInfo.environment["DEPOT_COUNT"] ?? "300")!, small: 5_000_000, parallel: n)
        }
    }

    /// Puts the test projects in Drive's bin. Google won't always bin a full folder for an app, so the files go first.
    func clean(_ api: DriveAPI) async throws {
        struct L: Decodable { struct F: Decodable { var id: String; var name: String }; var files: [F]; var nextPageToken: String? }
        func list(_ parent: String, folders: Bool) async throws -> [L.F] {
            var all: [L.F] = [], page: String?
            repeat {
                var c = URLComponents(string: "https://www.googleapis.com/drive/v3/files")!
                c.queryItems = [.init(name: "q", value: "'\(parent)' in parents and trashed = false and mimeType \(folders ? "=" : "!=") '\(DriveAPI.folderType)'"), .init(name: "pageSize", value: "500"), .init(name: "fields", value: "nextPageToken,files(id,name)")] + (page.map { [.init(name: "pageToken", value: $0)] } ?? [])
                let r = try JSONDecoder().decode(L.self, from: try await api.send("GET", c.url!).0); all += r.files; page = r.nextPageToken
            } while page != nil
            return all
        }
        func empty(_ id: String) async throws -> Int {
            var n = 0
            let files = try await list(id, folders: false), inside = try await list(id, folders: true)
            try await withThrowingTaskGroup(of: Int.self) { g in
                for f in files { g.addTask { try await api.trash(f.id); return 1 } }
                for f in inside { g.addTask { try await empty(f.id) } }
                for try await x in g { n += x }
            }
            do { try await api.trash(id) } catch { print("REAL   folder stayed: \(error)") }
            return n
        }
        let depot = try await api.find("Depot", in: "root", folder: true)!
        for f in try await list(depot.id, folders: true) where f.name.hasPrefix("Depot speed test (") { print("REAL cleaned \(f.name): \(try await empty(f.id)) files") }
        print("REAL left in Drive: \(try await list(depot.id, folders: true).filter { $0.name.hasPrefix("Depot speed test") }.count) test folders")
    }
}
