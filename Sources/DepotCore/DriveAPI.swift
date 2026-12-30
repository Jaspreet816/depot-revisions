import CryptoKit
import Foundation

public struct DriveAccountInfo: Sendable, Equatable { public var email: String; public var used: Int64; public var limit: Int64? }

struct DriveFile: Decodable, Sendable { var id: String; var name: String?; var size: String?; var md5Checksum: String?; var sha256Checksum: String?; var trashed: Bool?; var modifiedTime: String?; var parents: [String]?
    var modified: Date? {
        let f = ISO8601DateFormatter(); f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return modifiedTime.flatMap { f.date(from: $0) ?? ISO8601DateFormatter().date(from: $0) }
    }
}

struct UploadSession: Codable, Sendable, Equatable { var id: String; var url: URL; var size: Int64; var mtime: Int64; var parent: String }

/// The few Google Drive calls Depot needs, with retries.
public final class DriveAPI: @unchecked Sendable {
    let tokens: TokenSource, base: URL, chunk: Int, small: Int64, retryUnit: Double
    private let session: URLSession
    private let lock = NSLock()
    private var ahead: TimeInterval = 0, slowed = false
    /// Google asked for fewer requests at once.
    var limited: Bool { get { lock.withLock { slowed } } set { lock.withLock { slowed = newValue } } }
    /// The time by Google's clock, so computers with wrong clocks still agree.
    var now: Date { Date().addingTimeInterval(lock.withLock { ahead }) }
    private static let clock: DateFormatter = {
        let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX"); f.timeZone = TimeZone(identifier: "GMT"); f.dateFormat = "EEE, dd MMM yyyy HH:mm:ss 'GMT'"; return f
    }()
    static let folderType = "application/vnd.google-apps.folder"
    static let fields = "id,name,size,md5Checksum,sha256Checksum,trashed,modifiedTime,parents"

    /// `chunk` must be a multiple of 256 KB. Files up to 5 MB, the most Google allows, are sent in one request.
    public init(tokens: TokenSource, endpoints: GoogleEndpoints = .init(), chunk: Int = 8 << 20, small: Int = 5_000_000, retryUnit: Double = 1) {
        self.tokens = tokens; base = endpoints.api; self.chunk = chunk; self.small = Int64(min(chunk, small)); self.retryUnit = retryUnit
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 90; c.httpMaximumConnectionsPerHost = 32
        session = URLSession(configuration: c)
    }

    private func url(_ path: String, _ q: [String: String]) -> URL {
        var c = URLComponents(url: base.appendingPathComponent(path), resolvingAgainstBaseURL: false)!
        c.queryItems = q.map { URLQueryItem(name: $0, value: $1) }
        c.percentEncodedQuery = c.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
        return c.url!
    }
    private func pause(_ attempt: Int) async throws {
        try await Task.sleep(for: .seconds(retryUnit * min(pow(2, Double(attempt)), 30) * Double.random(in: 0.7...1.3)))
    }
    private struct ErrorReply: Decodable {
        struct E: Decodable { struct I: Decodable { var reason: String? }; var message: String?; var errors: [I]? }
        var error: E?
    }
    enum Verdict { case ok, retry, reauth }
    private func judge(_ r: HTTPURLResponse, _ d: Data, _ ok: Set<Int>) throws -> Verdict {
        if ok.contains(r.statusCode) { return .ok }
        let e = (try? JSONDecoder().decode(ErrorReply.self, from: d))?.error
        let reason = e?.errors?.first?.reason ?? ""
        switch r.statusCode {
        case 401: return .reauth
        case 403 where ["rateLimitExceeded", "userRateLimitExceeded"].contains(reason): limited = true; return .retry
        case 403 where reason == "storageQuotaExceeded": throw DriveError.storageFull
        case 403 where reason == "insufficientPermissions": throw DriveError.missingPermission
        case 429: limited = true; return .retry
        case 408, 500...599: return .retry
        default: throw DriveError.refused(r.statusCode, e?.message ?? "no details")
        }
    }

    /// One request, with the sign-in added. Network trouble becomes nil.
    private func once(_ r: URLRequest, _ body: Data?, _ token: String, _ sent: UploadWatcher? = nil) async throws -> (Data, HTTPURLResponse)? {
        var r = r; r.setValue("Bearer " + token, forHTTPHeaderField: "Authorization")
        do {
            let d: Data, resp: URLResponse
            if let body { (d, resp) = try await session.upload(for: r, from: body, delegate: sent) } else { (d, resp) = try await session.data(for: r) }
            let h = resp as! HTTPURLResponse
            if let t = h.value(forHTTPHeaderField: "Date").flatMap(Self.clock.date) { lock.withLock { ahead = t.timeIntervalSinceNow } }
            return (d, h)
        } catch let e as URLError {
            if e.code == .cancelled || Task.isCancelled { throw CancellationError() }
            return nil
        }
    }

    func send(_ method: String, _ url: URL, headers: [String: String] = [:], body: Data? = nil, ok: Set<Int> = [200], sent: UploadWatcher? = nil) async throws -> (Data, HTTPURLResponse) {
        var r = URLRequest(url: url); r.httpMethod = method
        headers.forEach { r.setValue($1, forHTTPHeaderField: $0) }
        var token = try await tokens.token(), reauthed = false
        for attempt in 0..<6 {
            if attempt > 0 { try await pause(attempt - 1) }
            guard var (d, resp) = try await once(r, body, token, sent) else { continue }
            var v = try judge(resp, d, ok)
            if v == .reauth {
                guard !reauthed else { throw DriveError.signInExpired }
                reauthed = true; token = try await tokens.token(rejected: token)
                guard let again = try await once(r, body, token, sent) else { continue }
                (d, resp) = again; v = try judge(resp, d, ok)
                if v == .reauth { throw DriveError.signInExpired }
            }
            if v == .ok { return (d, resp) }
        }
        throw DriveError.offline
    }

    private func json<T: Decodable>(_ d: Data, _: T.Type = T.self) throws -> T {
        do { return try JSONDecoder().decode(T.self, from: d) } catch { throw DriveError.refused(200, "an answer Depot didn’t understand") }
    }
    private let jsonType = ["Content-Type": "application/json; charset=UTF-8"]

    // MARK: Calls

    public func account() async throws -> DriveAccountInfo {
        struct R: Decodable { struct U: Decodable { var emailAddress: String }; struct Q: Decodable { var limit: String?; var usage: String? }; var user: U; var storageQuota: Q }
        let r: R = try json(try await send("GET", url("drive/v3/about", ["fields": "user(emailAddress),storageQuota(limit,usage)"])).0)
        return DriveAccountInfo(email: r.user.emailAddress, used: Int64(r.storageQuota.usage ?? "") ?? 0, limit: r.storageQuota.limit.flatMap(Int64.init))
    }

    func newIDs(_ n: Int) async throws -> [String] {
        struct R: Decodable { var ids: [String] }
        return try json(try await send("GET", url("drive/v3/files/generateIds", ["count": "\(n)", "space": "drive", "type": "files"])).0, R.self).ids
    }

    func find(_ name: String, in parent: String, folder: Bool) async throws -> DriveFile? {
        struct R: Decodable { var files: [DriveFile] }
        let esc = name.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "'", with: "\\'")
        let q = "name = '\(esc)' and '\(parent)' in parents and trashed = false and mimeType \(folder ? "=" : "!=") '\(Self.folderType)'"
        let r: R = try json(try await send("GET", url("drive/v3/files", ["q": q, "orderBy": "createdTime", "pageSize": "100", "fields": "files(\(Self.fields))"])).0)
        // Drive's name search ignores case; our folders don't.
        return r.files.first { $0.name == name }
    }

    /// Names of the projects already in Drive.
    public func projectNames() async throws -> [String] {
        struct R: Decodable { var files: [DriveFile]; var nextPageToken: String? }
        guard let depot = try await find("Depot", in: "root", folder: true) else { return [] }
        var names: [String] = [], page: String?
        repeat {
            var q = ["q": "'\(depot.id)' in parents and trashed = false and mimeType = '\(Self.folderType)'", "pageSize": "200", "fields": "nextPageToken,files(id,name)"]
            q["pageToken"] = page
            let r: R = try json(try await send("GET", url("drive/v3/files", q)).0)
            names += r.files.compactMap(\.name); page = r.nextPageToken
        } while page != nil
        return names.sorted { $0.localizedStandardCompare($1) == .orderedAscending }
    }

    /// Every file directly inside a folder, oldest first.
    func files(in parent: String) async throws -> [DriveFile] {
        struct R: Decodable { var files: [DriveFile]; var nextPageToken: String? }
        var out: [DriveFile] = [], page: String?
        repeat {
            var q = ["q": "'\(parent)' in parents and trashed = false and mimeType != '\(Self.folderType)'", "orderBy": "createdTime", "pageSize": "200", "fields": "nextPageToken,files(\(Self.fields))"]
            q["pageToken"] = page
            let r: R = try json(try await send("GET", url("drive/v3/files", q)).0)
            out += r.files; page = r.nextPageToken
        } while page != nil
        return out
    }

    /// Nil when the file no longer exists.
    func info(_ id: String) async throws -> DriveFile? {
        let (d, r) = try await send("GET", url("drive/v3/files/\(id)", ["fields": Self.fields]), ok: [200, 404])
        return r.statusCode == 404 ? nil : try json(d)
    }

    /// Uses an ID made beforehand, so a repeated request can't create two.
    func create(_ name: String, in parent: String, folder: Bool, id ready: String? = nil) async throws -> String {
        let id: String
        if let ready { id = ready } else { id = try await newIDs(1)[0] }
        var m: [String: Any] = ["id": id, "name": name, "parents": [parent]]
        m["mimeType"] = folder ? Self.folderType : "application/json"
        _ = try await send("POST", url("drive/v3/files", ["fields": "id"]), headers: jsonType, body: JSONSerialization.data(withJSONObject: m), ok: [200, 409])
        return id
    }

    /// False when the file no longer exists in Drive.
    private func patch(_ id: String, _ q: [String: String], _ m: [String: Any]) async throws -> Bool {
        let r = try await send("PATCH", url("drive/v3/files/\(id)", q.merging(["fields": "id"]) { a, _ in a }), headers: jsonType,
                               body: JSONSerialization.data(withJSONObject: m), ok: [200, 404])
        return r.1.statusCode == 200
    }
    @discardableResult func move(_ id: String, from: String, to: String, name: String) async throws -> Bool {
        try await patch(id, from == to ? [:] : from.isEmpty ? ["addParents": to] : ["addParents": to, "removeParents": from], ["name": name])
    }
    @discardableResult func trash(_ id: String) async throws -> Bool { try await patch(id, [:], ["trashed": true]) }
    func untrash(_ id: String) async throws -> Bool { try await patch(id, [:], ["trashed": false]) }

    func read(_ id: String) async throws -> Data { try await send("GET", url("drive/v3/files/\(id)", ["alt": "media"])).0 }

    func replace(_ id: String, with d: Data) async throws -> DriveFile {
        try json(try await send("PATCH", url("upload/drive/v3/files/\(id)", ["uploadType": "media", "fields": Self.fields]),
                                headers: ["Content-Type": "application/json"], body: d).0)
    }

    func download(_ id: String, to dest: URL, got: @escaping @Sendable (Int64) -> Void = { _ in }) async throws {
        var token = try await tokens.token()
        for attempt in 0..<6 {
            if attempt > 0 { try await pause(attempt - 1) }
            var r = URLRequest(url: url("drive/v3/files/\(id)", ["alt": "media"])); r.setValue("Bearer " + token, forHTTPHeaderField: "Authorization")
            do {
                let (tmp, resp) = try await session.download(for: r, delegate: DownloadWatcher(got))
                defer { try? FileManager.default.removeItem(at: tmp) }
                let h = resp as! HTTPURLResponse
                if h.statusCode == 404 { throw DepotError.versionGone }
                switch try judge(h, h.statusCode == 200 ? Data() : (try? Data(contentsOf: tmp)) ?? Data(), [200]) {
                case .ok: try FileManager.default.moveItem(at: tmp, to: dest); return
                case .reauth: token = try await tokens.token(rejected: token)
                case .retry: break
                }
            } catch is URLError { try Task.checkCancellation() }
        }
        throw DriveError.offline
    }

    private func about(_ id: String, _ name: String, _ parent: String, _ stat: FileStat) throws -> Data {
        let f = ISO8601DateFormatter(); f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]   // ends in Z, which Google requires
        let when = f.string(from: Date(timeIntervalSince1970: Double(stat.mtime) / 1e9))
        return try JSONSerialization.data(withJSONObject: ["id": id, "name": name, "parents": [parent], "modifiedTime": when] as [String: Any])
    }

    // MARK: Small upload

    /// Sends a small file in one request, name and contents together. The ID is made beforehand, so a repeated request can't create two.
    func uploadSmall(_ file: URL, id: String, name: String, parent: String, stat: FileStat, sent: @escaping @Sendable (Int64) -> Void) async throws -> (DriveFile, sha256: String) {
        sent(0)
        let d = try Data(contentsOf: file)
        guard Int64(d.count) == stat.size else { throw DepotError.changedWhileCopying }
        let edge = "depot-" + UUID().uuidString
        var b = Data("--\(edge)\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n".utf8)
        b.append(try about(id, name, parent, stat)); b.append(Data("\r\n--\(edge)\r\n\r\n".utf8))
        let head = Int64(b.count), size = stat.size
        b.append(d); b.append(Data("\r\n--\(edge)--\r\n".utf8))
        let (reply, r) = try await send("POST", url("upload/drive/v3/files", ["uploadType": "multipart", "fields": Self.fields]),
                                        headers: ["Content-Type": "multipart/related; boundary=\(edge)"], body: b, ok: [200, 409],
                                        sent: UploadWatcher { sent(max(0, min($0 - head, size))) })
        // 409: it did arrive, but the answer got lost.
        let got: DriveFile
        if r.statusCode == 409 { guard let f = try await info(id) else { throw DriveError.checksum }; got = f } else { got = try json(reply) }
        let mine = SHA256.hash(data: d).map { String(format: "%02x", $0) }.joined()
        guard got.sha256Checksum.map({ $0 == mine }) ?? got.md5Checksum.map({ $0 == Insecure.MD5.hash(data: d).map { String(format: "%02x", $0) }.joined() }) ?? false else { throw DriveError.checksum }
        sent(size)
        return (got, mine)
    }

    // MARK: Resumable upload

    func startUpload(id: String, name: String, parent: String, stat: FileStat) async throws -> UploadSession {
        let m = try about(id, name, parent, stat)
        let r = try await send("POST", url("upload/drive/v3/files", ["uploadType": "resumable", "fields": Self.fields]),
                               headers: jsonType.merging(["X-Upload-Content-Length": "\(stat.size)"]) { a, _ in a }, body: m).1
        guard let l = r.value(forHTTPHeaderField: "Location"), let u = URL(string: l) else { throw DriveError.refused(200, "no upload address") }
        return UploadSession(id: id, url: u, size: stat.size, mtime: stat.mtime, parent: parent)
    }

    private enum Step { case at(Int64), done(DriveFile), gone }
    private func read(_ r: HTTPURLResponse, _ d: Data) throws -> Step {
        switch r.statusCode {
        case 200, 201: return .done(try json(d))
        case 308:
            guard let v = r.value(forHTTPHeaderField: "Range"), let n = v.split(separator: "-").last.flatMap({ Int64($0) }) else { return .at(0) }
            return .at(n + 1)
        default: return .gone
        }
    }
    private func position(_ s: UploadSession) async throws -> Step {
        let (d, r) = try await send("PUT", s.url, headers: ["Content-Range": "bytes */\(s.size)"], body: Data(), ok: [200, 201, 308, 404, 410])
        return try read(r, d)
    }

    /// Sends the file, carrying on from wherever Google says it got to. Nil means the session is too old to continue.
    func upload(_ file: URL, _ s: UploadSession, resuming: Bool, sent: @escaping @Sendable (Int64) -> Void) async throws -> (DriveFile, sha256: String)? {
        let f = try FileHandle(forReadingFrom: file); defer { try? f.close() }
        var sha = SHA256(), md5 = Insecure.MD5(), hashed: Int64 = 0
        func take(_ d: Data, at start: Int64) {   // each byte is counted once even if it is sent twice
            let skip = hashed - start
            guard skip >= 0, skip < d.count else { return }
            let fresh = d.dropFirst(Int(skip)); sha.update(data: fresh); md5.update(data: fresh); hashed += Int64(fresh.count)
        }
        func hashUp(to end: Int64) throws {
            try f.seek(toOffset: UInt64(hashed))
            while hashed < end {
                try Task.checkCancellation()
                try autoreleasepool {
                    guard let d = try f.read(upToCount: Int(min(4 << 20, end - hashed))), !d.isEmpty else { throw DepotError.changedWhileCopying }
                    take(d, at: hashed)
                }
            }
        }
        func hex<H: Sequence>(_ h: H) -> String where H.Element == UInt8 { h.map { String(format: "%02x", $0) }.joined() }

        var offset: Int64 = 0, finished: DriveFile?, stuck = 0, token = try await tokens.token(), reauths = 0
        func apply(_ st: Step) throws -> Bool {
            switch st {
            case .done(let r): finished = r
            case .at(let n): if n > offset { stuck = 0 }; offset = min(n, s.size); try hashUp(to: offset)
            case .gone: return false
            }
            return true
        }
        if resuming { guard try apply(await position(s)) else { return nil } }
        while finished == nil {
            try Task.checkCancellation()
            let start = offset
            sent(start)
            try f.seek(toOffset: UInt64(start))
            let want = Int(min(Int64(chunk), s.size - start))
            let d = want == 0 ? Data() : try f.read(upToCount: want) ?? Data()
            guard d.count == want else { throw DepotError.changedWhileCopying }
            take(d, at: start)
            var r = URLRequest(url: s.url); r.httpMethod = "PUT"
            if s.size > 0 { r.setValue(want == 0 ? "bytes */\(s.size)" : "bytes \(start)-\(start + Int64(want) - 1)/\(s.size)", forHTTPHeaderField: "Content-Range") }
            if let (body, resp) = try await once(r, d, token, UploadWatcher { sent(start + $0) }) {
                switch try judge(resp, body, [200, 201, 308, 404, 410]) {
                case .ok:
                    let before = offset
                    guard try apply(read(resp, body)) else { return nil }
                    if finished != nil || offset > before { continue }
                case .reauth:
                    reauths += 1
                    guard reauths < 3 else { throw DriveError.signInExpired }
                    token = try await tokens.token(rejected: token); continue
                case .retry: break
                }
            }
            stuck += 1
            guard stuck < 6 else { throw DriveError.offline }
            try await pause(stuck - 1)
            guard try apply(await position(s)) else { return nil }
        }
        try hashUp(to: s.size)
        sent(s.size)
        let got = finished!, mine = hex(sha.finalize())
        let same = got.sha256Checksum.map { $0 == mine } ?? got.md5Checksum.map { $0 == hex(md5.finalize()) } ?? false
        guard same else { throw DriveError.checksum }
        return (got, mine)
    }
}

final class DownloadWatcher: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    let on: @Sendable (Int64) -> Void
    private var watch: NSKeyValueObservation?
    init(_ on: @escaping @Sendable (Int64) -> Void) { self.on = on }
    func urlSession(_ s: URLSession, didCreateTask task: URLSessionTask) {
        let on = on
        watch = task.observe(\.countOfBytesReceived) { t, _ in on(t.countOfBytesReceived) }
    }
}

final class UploadWatcher: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    let on: @Sendable (Int64) -> Void
    init(_ on: @escaping @Sendable (Int64) -> Void) { self.on = on }
    func urlSession(_ s: URLSession, task: URLSessionTask, didSendBodyData n: Int64, totalBytesSent t: Int64, totalBytesExpectedToSend e: Int64) { on(t) }
}
