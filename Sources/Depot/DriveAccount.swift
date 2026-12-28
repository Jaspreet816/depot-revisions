import AppKit
import DepotCore
import Security
import SwiftUI

/// The Google sign-in. The key and sign-in are kept in the Mac's Keychain, never in a file.
@MainActor final class DriveAccount: ObservableObject {
    enum Status: Equatable { case noKey, signedOut, waiting, connected, expired }
    struct Saved: Codable { var key: ClientKey; var refresh: String?; var email: String? }

    @Published private(set) var status = Status.noKey
    @Published private(set) var info: DriveAccountInfo?
    @Published var message: String?
    @Published var showing = false
    private(set) var api: DriveAPI
    var changed: () -> Void = {}
    private var saved: Saved?
    private var signingIn: Task<Void, Never>?
    private let endpoints: GoogleEndpoints
    private let testing: Bool

    var email: String? { info?.email ?? saved?.email }

    init() {
        let env = ProcessInfo.processInfo.environment
        if let t = env["DEPOT_TEST_DRIVE"].flatMap(URL.init(string:)), t.host == "127.0.0.1" {   // pretend Drive: never touches the real sign-in
            testing = true; endpoints = GoogleEndpoints(test: t)
            saved = env["DEPOT_NO_KEY"] != nil ? nil
                : Saved(key: try! ClientKey(file: Data(#"{"installed":{"client_id":"test"}}"#.utf8)), refresh: env["DEPOT_SIGNED_OUT"] == nil ? "r" : nil, email: nil)
        } else {
            testing = env["DEPOT_HOME"] != nil; endpoints = GoogleEndpoints()
            saved = testing ? nil : Self.load()
        }
        api = Self.makeAPI(saved, endpoints)
        status = saved == nil ? .noKey : saved!.refresh == nil ? .signedOut : .connected
        check()
    }

    private static func makeAPI(_ s: Saved?, _ e: GoogleEndpoints) -> DriveAPI {
        let none = try! ClientKey(file: Data(#"{"installed":{"client_id":""}}"#.utf8))
        return DriveAPI(tokens: TokenSource(key: s?.key ?? none, refreshToken: s?.refresh ?? "", endpoints: e), endpoints: e)
    }
    private func apply() { api = Self.makeAPI(saved, endpoints); changed() }

    func check() {
        guard status == .connected else { return }
        let api = api
        Task {
            do { info = try await api.account(); if saved?.email != info?.email { saved?.email = info?.email; store() } }
            catch { note(error) }
        }
    }
    /// Lets any failed request flip the sign-in state.
    func note(_ e: Error) {
        if let e = e as? DriveError, e == .signInExpired || e == .missingPermission, status == .connected { status = .expired }
    }

    func loadKey() {
        let o = NSOpenPanel(); o.allowedContentTypes = [.json]; o.message = "Choose the key file you downloaded from Google"
        o.directoryURL = URL.downloadsDirectory
        guard o.runModal() == .OK, let u = o.url else { return }
        do {
            saved = Saved(key: try ClientKey(file: Data(contentsOf: u)), refresh: nil, email: nil)
            info = nil; message = nil; status = .signedOut; store(); apply()
        } catch { message = error.localizedDescription }
    }

    func signIn() {
        guard let key = saved?.key else { return }
        let before = status, endpoints = endpoints
        status = .waiting; message = nil
        signingIn = Task {
            do {
                let r = try await GoogleSignIn.signIn(key: key, endpoints: endpoints) { u in DispatchQueue.main.async { NSWorkspace.shared.open(u) } }
                saved?.refresh = r; saved?.email = nil; info = nil; status = .connected
                store(); apply(); check()
                NSApp.activate()
            } catch {
                status = before
                if error as? DriveError != .signInCancelled { message = error.localizedDescription }
            }
        }
    }
    func cancelSignIn() { signingIn?.cancel() }
    func signOut() { saved?.refresh = nil; saved?.email = nil; info = nil; status = .signedOut; store(); apply() }

    // MARK: Keychain

    private static let item: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: "local.depot.app", kSecAttrAccount: "google"]
    private static func load() -> Saved? {
        var out: CFTypeRef?
        guard SecItemCopyMatching(item.merging([kSecReturnData: true]) { a, _ in a } as CFDictionary, &out) == errSecSuccess, let d = out as? Data else { return nil }
        return try? JSONDecoder().decode(Saved.self, from: d)
    }
    private func store() {
        guard !testing, let saved, let d = try? JSONEncoder().encode(saved) else { return }
        var r = SecItemUpdate(Self.item as CFDictionary, [kSecValueData: d] as CFDictionary)
        if r == errSecItemNotFound { r = SecItemAdd(Self.item.merging([kSecValueData: d]) { a, _ in a } as CFDictionary, nil) }
        if r != errSecSuccess { message = "The sign-in couldn’t be saved in your Keychain, so you’ll need to sign in again next time." }
    }
}

struct AccountRow: View {
    @EnvironmentObject var account: DriveAccount
    var body: some View {
        Button { account.showing = true } label: {
            HStack(spacing: 8) {
                Image(systemName: account.status == .expired ? "exclamationmark.triangle" : "cloud")
                    .foregroundStyle(account.status == .expired ? Ink.accent : Ink.dim)
                VStack(alignment: .leading, spacing: 1) {
                    Text(title).lineLimit(1).truncationMode(.middle)
                    if let i = account.info, account.status == .connected {
                        Text(i.limit.map { "\(bytes(max(0, $0 - i.used))) free" } ?? "\(bytes(i.used)) used").font(.system(size: 11)).foregroundStyle(Ink.dim)
                    }
                }
                Spacer(minLength: 0)
            }.contentShape(Rectangle())
        }.buttonStyle(.plain).help("Google Drive account")
    }
    var title: String {
        switch account.status {
        case .connected: account.email ?? "Google Drive"
        case .expired: "Sign in again"
        case .waiting: "Waiting for sign-in"
        default: "Connect Google Drive"
        }
    }
}

struct AccountSheet: View {
    @EnvironmentObject var account: DriveAccount
    @EnvironmentObject var app: AppModel
    @Environment(\.dismiss) private var dismiss
    var busy: Bool { app.projects.contains(where: \.submitting) }
    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("Google Drive").font(.title2.weight(.semibold))
            switch account.status {
            case .noKey:
                Text("Choose the key file you downloaded from Google Cloud for “Depot Mac”. Depot keeps it in your Keychain.")
                Button("Choose Key File…") { account.loadKey() }.buttonStyle(FlatButton(main: true))
            case .signedOut, .expired:
                Text(account.status == .expired ? "Your Google sign-in has ended. Sign in again to keep submitting. Your files and history are safe."
                     : "Google’s sign-in page opens in your browser. Pick the account whose storage you want to use.")
                Button(account.status == .expired ? "Sign In Again" : "Sign In with Google") { account.signIn() }.buttonStyle(FlatButton(main: true))
            case .waiting:
                HStack(spacing: 10) { ProgressView().controlSize(.small); Text("Finish signing in in your browser.") }
                Button("Cancel Sign-In") { account.cancelSignIn() }.buttonStyle(FlatButton())
            case .connected:
                VStack(alignment: .leading, spacing: 6) {
                    Text(account.email ?? "Connected").font(.headline).textSelection(.enabled)
                    if let i = account.info {
                        if let l = i.limit {
                            ProgressView(value: Double(min(i.used, l)), total: Double(max(l, 1)))
                            Text("\(bytes(i.used)) of \(bytes(l)) used").foregroundStyle(Ink.dim)
                        } else { Text("\(bytes(i.used)) used").foregroundStyle(Ink.dim) }
                    }
                }
                Text("Depot can only see files it put there itself, in a folder called “Depot”.").foregroundStyle(Ink.dim)
            }
            if let m = account.message { Text(m).foregroundStyle(ChangeKind.deleted.color) }
            Spacer(minLength: 0)
            HStack {
                if account.status == .connected { Button("Sign Out") { account.signOut() }.buttonStyle(FlatButton()).disabled(busy) }
                if [.signedOut, .expired, .connected].contains(account.status) { Button("Change Key File…") { account.loadKey() }.buttonStyle(FlatButton()).disabled(busy) }
                Spacer()
                Button("Done") { dismiss() }.buttonStyle(FlatButton()).keyboardShortcut(.defaultAction)
            }
        }
        .fixedSize(horizontal: false, vertical: false).padding(24).frame(width: 460, height: 270).background(Ink.panel)
    }
}
