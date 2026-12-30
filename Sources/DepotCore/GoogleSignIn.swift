import CryptoKit
import Foundation
import Network

public enum DriveError: LocalizedError, Equatable {
    case notSignedIn, signInExpired, missingPermission, storageFull, offline, checksum, signInCancelled
    case wrongAccount(expected: String, actual: String), badKeyFile(String), refused(Int, String)

    public var errorDescription: String? {
        switch self {
        case .notSignedIn: "Sign in to Google Drive first."
        case .signInExpired: "Your Google sign-in has ended. Sign in again to keep submitting. Nothing was lost."
        case .missingPermission: "Google didn’t give Depot permission to save files. Sign in again and tick the Google Drive box."
        case .storageFull: "This Google Drive is full."
        case .offline: "Can’t reach Google Drive. Check your internet, then submit again. It carries on from where it stopped."
        case .checksum: "The uploaded copy didn’t match the original, so it was not used."
        case .signInCancelled: "Sign-in was not finished."
        case .wrongAccount(let e, let a): "This project belongs to \(e), but you’re signed in as \(a)."
        case .badKeyFile(let m): m
        case .refused(let c, let m): "Google Drive refused the request (\(c)): \(m)"
        }
    }
    /// Problems that would hit every other file too.
    var stopsSubmit: Bool {
        switch self {
        case .checksum, .refused, .badKeyFile: false
        default: true
        }
    }
}

public struct ClientKey: Codable, Equatable, Sendable {
    public var id: String
    public var secret: String
    /// Reads the file downloaded from Google Cloud. Only the ID and secret are used; any addresses in it are ignored.
    public init(file: Data) throws {
        struct Inner: Decodable { var client_id: String; var client_secret: String? }
        struct Outer: Decodable { var installed: Inner?; var web: Inner? }
        guard let o = try? JSONDecoder().decode(Outer.self, from: file) else {
            throw DriveError.badKeyFile("That isn’t a Google sign-in key file. Choose the JSON file you downloaded for “Depot Mac”.")
        }
        guard let i = o.installed else {
            throw DriveError.badKeyFile(o.web != nil ? "That key was made for a website. Create one with the type “Desktop app”."
                : "That isn’t a Google sign-in key file. Choose the JSON file you downloaded for “Depot Mac”.")
        }
        id = i.client_id; secret = i.client_secret ?? ""
    }
}

public struct GoogleEndpoints: Sendable {
    public var auth = URL(string: "https://accounts.google.com/o/oauth2/v2/auth")!
    public var token = URL(string: "https://oauth2.googleapis.com/token")!
    public var api = URL(string: "https://www.googleapis.com")!
    public var revoke = URL(string: "https://oauth2.googleapis.com/revoke")!
    public init() {}
    /// Everything on one test server.
    public init(test: URL) { auth = test.appendingPathComponent("auth"); token = test.appendingPathComponent("token"); api = test; revoke = test.appendingPathComponent("revoke") }
}

func formBody(_ f: [String: String]) -> Data {
    var ok = CharacterSet.alphanumerics; ok.insert(charactersIn: "-._~")
    ok = ok.intersection(CharacterSet(charactersIn: Unicode.Scalar(0)...Unicode.Scalar(127)))
    return Data(f.map { "\($0)=\($1.addingPercentEncoding(withAllowedCharacters: ok)!)" }.joined(separator: "&").utf8)
}

private struct TokenReply: Decodable { var access_token: String?; var refresh_token: String?; var expires_in: Double?; var scope: String?; var error: String? }

/// Hands out short-lived access tokens, renewing them with the saved sign-in.
public actor TokenSource {
    let key: ClientKey, refreshToken: String, endpoints: GoogleEndpoints
    private var current: (String, Date)?
    private var renewing: Task<String, Error>?
    public init(key: ClientKey, refreshToken: String, endpoints: GoogleEndpoints = .init()) {
        self.key = key; self.refreshToken = refreshToken; self.endpoints = endpoints
    }
    func token(rejected: String? = nil) async throws -> String {
        guard !refreshToken.isEmpty else { throw DriveError.notSignedIn }
        if let (t, end) = current, t != rejected, end > Date() { return t }
        if let renewing { return try await renewing.value }
        let t = Task { try await renew() }
        renewing = t; defer { renewing = nil }
        return try await t.value
    }
    /// Asks Google to cancel this sign-in and the access that came with it.
    func revoke() async throws {
        var r = URLRequest(url: endpoints.revoke); r.httpMethod = "POST"; r.httpBody = formBody(["token": refreshToken]); r.timeoutInterval = 30
        r.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        guard let (_, resp) = try? await URLSession.shared.data(for: r) else { throw DriveError.offline }
        let c = (resp as? HTTPURLResponse)?.statusCode ?? 0
        guard c == 200 || c == 400 else { throw DriveError.refused(c, "log out") }   // 400: already cancelled
        current = nil
    }
    private func renew() async throws -> String {
        var last: Error = DriveError.offline
        for attempt in 0..<4 {
            if attempt > 0 { try await Task.sleep(for: .seconds(Double(attempt))) }
            do {
                let r = try await GoogleSignIn.post(endpoints.token, ["client_id": key.id, "client_secret": key.secret,
                                                                      "refresh_token": refreshToken, "grant_type": "refresh_token"])
                if r.error == "invalid_grant" { throw DriveError.signInExpired }
                guard let t = r.access_token else { throw DriveError.refused(400, r.error ?? "sign-in") }
                current = (t, Date().addingTimeInterval((r.expires_in ?? 3600) - 120))
                return t
            } catch let e as DriveError where e != .offline { throw e } catch { last = error }
        }
        throw last is DriveError ? last : DriveError.offline
    }
}

public enum GoogleSignIn {
    public static let scope = "https://www.googleapis.com/auth/drive.file"

    fileprivate static func post(_ url: URL, _ form: [String: String]) async throws -> TokenReply {
        var r = URLRequest(url: url); r.httpMethod = "POST"; r.httpBody = formBody(form); r.timeoutInterval = 30
        r.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        let (d, resp) = try await URLSession.shared.data(for: r)
        if (resp as? HTTPURLResponse)?.statusCode ?? 500 >= 500 { throw DriveError.offline }
        guard let t = try? JSONDecoder().decode(TokenReply.self, from: d) else { throw DriveError.offline }
        return t
    }

    static func random() -> String { base64url(Data((0..<32).map { _ in UInt8.random(in: 0...255) })) }
    static func base64url(_ d: Data) -> String {
        d.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }

    /// Opens Google's page in the browser and waits for the answer on this Mac only. Returns the refresh token.
    public static func signIn(key: ClientKey, endpoints: GoogleEndpoints = .init(), open: @escaping @Sendable (URL) -> Void) async throws -> String {
        let verifier = random(), state = random()
        let catcher = try CodeCatcher(state: state)
        defer { catcher.stop() }
        let port = try await catcher.start()
        let redirect = "http://127.0.0.1:\(port)"
        var c = URLComponents(url: endpoints.auth, resolvingAgainstBaseURL: false)!
        c.queryItems = [
            "client_id": key.id, "redirect_uri": redirect, "response_type": "code", "scope": scope, "state": state,
            "code_challenge": base64url(Data(SHA256.hash(data: Data(verifier.utf8)))), "code_challenge_method": "S256",
            "access_type": "offline", "prompt": "select_account consent",
        ].map { URLQueryItem(name: $0, value: $1) }
        open(c.url!)
        let code = try await catcher.code()
        let r = try await post(endpoints.token, ["client_id": key.id, "client_secret": key.secret, "code": code,
                                                 "code_verifier": verifier, "grant_type": "authorization_code", "redirect_uri": redirect])
        guard r.error == nil, let refresh = r.refresh_token else { throw DriveError.refused(400, r.error ?? "no sign-in returned") }
        guard (r.scope ?? "").split(separator: " ").contains(Substring(scope)) else { throw DriveError.missingPermission }
        return refresh
    }
}

/// A one-use listener on 127.0.0.1 that receives Google's redirect.
final class CodeCatcher: @unchecked Sendable {
    private let listener: NWListener, state: String, queue = DispatchQueue(label: "depot.signin")
    private var ready: CheckedContinuation<UInt16, Error>?
    private var waiting: CheckedContinuation<String, Error>?
    private var result: Result<String, Error>?

    init(state: String) throws {
        self.state = state
        let p = NWParameters.tcp
        p.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        listener = try NWListener(using: p)
    }
    func start() async throws -> UInt16 {
        try await withCheckedThrowingContinuation { c in
            queue.async { [self] in
                ready = c
                listener.stateUpdateHandler = { [self] s in
                    switch s {
                    case .ready: ready?.resume(returning: listener.port!.rawValue); ready = nil
                    case .failed(let e): ready?.resume(throwing: e); ready = nil
                    default: break
                    }
                }
                listener.newConnectionHandler = { [self] in handle($0) }
                listener.start(queue: queue)
            }
        }
    }
    func code() async throws -> String {
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { c in
                queue.async { [self] in if let result { c.resume(with: result) } else { waiting = c } }
                queue.asyncAfter(deadline: .now() + 600) { [self] in finish(.failure(DriveError.signInCancelled)) }
            }
        } onCancel: { queue.async { [self] in finish(.failure(DriveError.signInCancelled)) } }
    }
    func stop() { queue.async { [self] in listener.cancel(); finish(.failure(DriveError.signInCancelled)) } }

    private func finish(_ r: Result<String, Error>) {
        guard result == nil else { return }
        result = r; waiting?.resume(with: r); waiting = nil
    }
    private func handle(_ c: NWConnection) {
        c.start(queue: queue)
        c.receive(minimumIncompleteLength: 1, maximumLength: 16384) { [self] d, _, _, _ in
            let line = String(decoding: d ?? Data(), as: UTF8.self).split(separator: "\r\n").first ?? ""
            let parts = line.split(separator: " ")
            let q = parts.count > 1 ? URLComponents(string: "http://x" + parts[1])?.queryItems ?? [] : []
            func v(_ n: String) -> String? { q.first { $0.name == n }?.value }
            var text = "Nothing to see here."
            if v("state") == state {   // anything else is not from our sign-in
                if let code = v("code") { text = "Depot is connected. You can close this page."; finish(.success(code)) }
                else { text = "Sign-in was not finished. You can close this page."; finish(.failure(DriveError.signInCancelled)) }
            }
            let html = "<!doctype html><meta charset=utf-8><title>Depot</title><body style='font:17px -apple-system;margin:20vh auto;max-width:28em;text-align:center'>\(text)"
            let resp = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: \(html.utf8.count)\r\nConnection: close\r\n\r\n\(html)"
            c.send(content: Data(resp.utf8), completion: .contentProcessed { _ in c.cancel() })
        }
    }
}
