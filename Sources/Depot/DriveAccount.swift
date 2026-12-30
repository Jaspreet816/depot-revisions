import AppKit
import DepotCore
import Security
import SwiftUI

/// The Google sign-in. The key and sign-in are kept in the Mac's Keychain, never in a file.
@MainActor final class DriveAccount: ObservableObject {
    enum Status: Equatable { case noKey, signedOut, waiting, connected, expired }
    struct Saved: Codable { var key: ClientKey; var refresh: String?; var email: String?; var signIn: String? }

    @Published private(set) var status = Status.noKey
    @Published private(set) var info: DriveAccountInfo?
    @Published var message: String?
    @Published var showing = false
    @Published var listing = false
    @Published private(set) var closing = false
    private(set) var api: DriveAPI
    private(set) var fleet: Fleet
    @Published private(set) var computers: [Computer] = []
    var key: ClientKey? { saved?.key }
    private let id: String, folder: URL
    private var lastLook = Date.distantPast
    var changed: () -> Void = {}
    private var saved: Saved?
    private var signingIn: Task<Void, Never>?
    private let endpoints: GoogleEndpoints
    private let testing: Bool

    var email: String? { info?.email ?? saved?.email }

    init(_ id: String, folder: URL, key: ClientKey?) {
        self.id = id; self.folder = folder
        let env = ProcessInfo.processInfo.environment
        if let t = env["DEPOT_TEST_DRIVE"].flatMap(URL.init(string:)), t.host == "127.0.0.1" {   // pretend Drive: never touches the real sign-in
            testing = true; endpoints = GoogleEndpoints(test: t)
            saved = env["DEPOT_NO_KEY"] != nil ? nil
                : Saved(key: try! ClientKey(file: Data(#"{"installed":{"client_id":"test"}}"#.utf8)), refresh: env["DEPOT_SIGNED_OUT"] == nil ? "r" : nil, email: nil)
        } else {
            testing = env["DEPOT_HOME"] != nil; endpoints = GoogleEndpoints()
            saved = testing ? nil : Self.load(id)
        }
        var new = false
        if saved?.refresh == nil, let key { saved = Saved(key: key, refresh: nil, email: nil); new = true }
        if saved?.refresh != nil, saved?.signIn == nil { saved?.signIn = UUID().uuidString; new = true }
        api = Self.makeAPI(saved, endpoints)
        fleet = Fleet(api: api, id: Hub.shared.computerID, name: Hub.shared.computer, signIn: saved?.signIn ?? "", cache: folder.appendingPathComponent("computers.json"))
        status = saved == nil ? .noKey : saved!.refresh == nil ? .signedOut : .connected
        if new { store() }
        check()
        Task { computers = await fleet.computers }
    }

    private static func makeAPI(_ s: Saved?, _ e: GoogleEndpoints) -> DriveAPI {
        let none = try! ClientKey(file: Data(#"{"installed":{"client_id":""}}"#.utf8))
        return DriveAPI(tokens: TokenSource(key: s?.key ?? none, refreshToken: s?.refresh ?? "", endpoints: e), endpoints: e)
    }
    private func apply() {
        api = Self.makeAPI(saved, endpoints); lastLook = .distantPast; computers = []
        // Possibly another Google account: start from what is in its Drive.
        let cache = folder.appendingPathComponent("computers.json")
        try? Data("{}".utf8).write(to: cache, options: .atomic)
        fleet = Fleet(api: api, id: Hub.shared.computerID, name: Hub.shared.computer, signIn: saved?.signIn ?? "", cache: cache)
        changed()
    }

    // MARK: Other computers

    /// Reads names and check outs, at most once a minute however many projects ask.
    func look(now: Bool = false) async {
        guard status == .connected, now || Date().timeIntervalSince(lastLook) > 50 else { return }
        lastLook = Date()
        let f = fleet
        do { try await f.refresh() } catch { note(error); return }
        guard f === fleet else { return }
        computers = await f.computers
        if await f.isLoggedOut { signOut(); message = "Depot was logged out on all computers. Sign in again to keep submitting."; showing = true }
    }
    func rename(_ n: String) {
        let f = fleet
        Task { do { try await f.rename(n); computers = await f.computers } catch { note(error) } }
    }
    func logOutAll() {
        let f = fleet
        closing = true; message = nil
        Task {
            do { try await f.logOutAll(); signOut() } catch { message = error.localizedDescription }
            closing = false
        }
    }

    func check() {
        guard status == .connected else { return }
        let api = api
        Task {
            do {
                let i = try await api.account(); info = i
                if saved?.email != i.email { saved?.email = i.email; store() }
                Hub.shared.change(id) { $0.email = i.email; $0.free = i.limit.map { max(0, $0 - i.used) } }
            }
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
            Hub.shared.change(id) { $0.email = nil; $0.free = nil }
        } catch { message = error.localizedDescription }
    }

    func signIn() {
        guard let key = saved?.key else { return }
        let before = status, endpoints = endpoints
        status = .waiting; message = nil
        signingIn = Task {
            do {
                let r = try await GoogleSignIn.signIn(key: key, endpoints: endpoints) { u in DispatchQueue.main.async { NSWorkspace.shared.open(u) } }
                let who = try await Self.makeAPI(Saved(key: key, refresh: r), endpoints).account()
                if let o = Hub.shared.owner(of: who.email), o != id {
                    status = before; message = "\(who.email) is already in Depot, in its own window."; NSApp.activate(); return
                }
                saved?.refresh = r; saved?.email = who.email; saved?.signIn = UUID().uuidString; info = who; status = .connected; message = nil
                store(); apply(); check()
                NSApp.activate()
            } catch {
                status = before
                if error as? DriveError != .signInCancelled { message = error.localizedDescription }
            }
        }
    }
    func cancelSignIn() { signingIn?.cancel() }
    func signOut() {
        saved?.refresh = nil; saved?.email = nil; saved?.signIn = nil; info = nil; status = .signedOut; store(); apply()
        Hub.shared.change(id) { $0.email = nil; $0.free = nil }
    }

    // MARK: Keychain

    private static func item(_ id: String) -> [CFString: Any] {
        [kSecClass: kSecClassGenericPassword, kSecAttrService: "local.depot.app", kSecAttrAccount: id == Hub.first ? "google" : "google-\(id)"]
    }
    private static func load(_ id: String) -> Saved? {
        var out: CFTypeRef?
        guard SecItemCopyMatching(item(id).merging([kSecReturnData: true]) { a, _ in a } as CFDictionary, &out) == errSecSuccess, let d = out as? Data else { return nil }
        return try? JSONDecoder().decode(Saved.self, from: d)
    }
    private func store() {
        guard !testing, let saved, let d = try? JSONEncoder().encode(saved) else { return }
        var r = SecItemUpdate(Self.item(id) as CFDictionary, [kSecValueData: d] as CFDictionary)
        if r == errSecItemNotFound { r = SecItemAdd(Self.item(id).merging([kSecValueData: d]) { a, _ in a } as CFDictionary, nil) }
        if r != errSecSuccess { message = "The sign-in couldn’t be saved in your Keychain, so you’ll need to sign in again next time." }
    }
}

struct AccountRow: View {
    @EnvironmentObject var account: DriveAccount
    var body: some View {
        if account.status == .connected {
            Menu {
                Button("Account and Computers…") { account.showing = true }
                Button("Google Accounts…") { account.listing = true }
            } label: { label }.menuStyle(.button).buttonStyle(.plain).menuIndicator(.hidden).help("Google Drive account")
        } else {
            Button { account.showing = true } label: { label }.buttonStyle(.plain).help("Google Drive account")
                .contextMenu { Button("Google Accounts…") { account.listing = true } }
        }
    }
    var label: some View {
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

/// Rows in one bordered box.
struct Box<C: View>: View {
    @ViewBuilder var content: C
    var body: some View {
        VStack(spacing: 0) { content }.background(Color(0x1E1E1E)).clipShape(RoundedRectangle(cornerRadius: 6)).overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(Ink.line))
    }
}

struct AccountSheet: View {
    @EnvironmentObject var account: DriveAccount
    @EnvironmentObject var app: AppModel
    @ObservedObject var hub = Hub.shared
    @Environment(\.dismiss) private var dismiss
    @State private var name = Hub.shared.computer
    @State private var asking = false
    var busy: Bool { app.projects.contains(where: \.submitting) || account.closing }
    var on: Bool { account.status == .connected }
    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if on { connected } else { VStack(alignment: .leading, spacing: 16) { connect } }
            if let m = account.message { Text(m).foregroundStyle(ChangeKind.deleted.color).padding(.top, 12) }
            Spacer(minLength: 0)
            HStack(spacing: 8) {
                if on { Button("Sign Out") { account.signOut() }.buttonStyle(FlatButton()).disabled(busy) }
                if [.signedOut, .expired, .connected].contains(account.status) { Button("Change Key File…") { account.loadKey() }.buttonStyle(FlatButton()).disabled(busy) }
                Spacer()
                Button("Done") { hub.rename(name); dismiss() }.buttonStyle(FlatButton()).keyboardShortcut(.defaultAction)
            }
        }
        .padding(24).frame(width: on ? 560 : 460, height: on ? 440 : 270).background(Ink.panel).foregroundStyle(Ink.text).font(.system(size: 13))
        .task { await account.look(now: true) }
        .alert("Log out all computers?", isPresented: $asking) {
            Button("Log Out All", role: .destructive) { account.logOutAll() }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Depot will lose access to \(account.email ?? "this account") on every computer, including this one. Your files stay in Drive and on each computer.\n\nIf someone else knows the Google password, change it first. Otherwise they can sign in again.")
        }
    }
    @ViewBuilder var connect: some View {
        Text("Google Drive").font(.system(size: 16, weight: .semibold))
        switch account.status {
        case .noKey:
            Text("Choose the key file you downloaded from Google Cloud for “Depot Mac”. Depot keeps it in your Keychain.")
            Button("Choose Key File…") { account.loadKey() }.buttonStyle(FlatButton(main: true))
        case .waiting:
            HStack(spacing: 10) { ProgressView().controlSize(.small); Text("Finish signing in in your browser.") }
            Button("Cancel Sign-In") { account.cancelSignIn() }.buttonStyle(FlatButton())
        default:
            Text(account.status == .expired ? "Your Google sign-in has ended. Sign in again to keep submitting. Your files and history are safe."
                 : "Google’s sign-in page opens in your browser. Pick the account whose storage you want to use.")
            Button(account.status == .expired ? "Sign In Again" : "Sign In with Google") { account.signIn() }.buttonStyle(FlatButton(main: true))
        }
    }
    @ViewBuilder var connected: some View {
        Text(account.email ?? "Google Drive").font(.system(size: 16, weight: .semibold)).textSelection(.enabled)
        if let i = account.info {
            if let l = i.limit {
                GeometryReader { g in
                    ZStack(alignment: .leading) { Color(0x333333); Ink.accent.frame(width: g.size.width * min(1, CGFloat(i.used) / CGFloat(max(l, 1)))) }
                }.frame(height: 6).clipShape(RoundedRectangle(cornerRadius: 3)).padding(.top, 14).padding(.bottom, 8).accessibilityHidden(true)
                Text("\(bytes(i.used)) of \(bytes(l)) used").font(.system(size: 12)).foregroundStyle(Ink.dim)
            } else { Text("\(bytes(i.used)) used").font(.system(size: 12)).foregroundStyle(Ink.dim).padding(.top, 8) }
        }
        HStack {
            Text("This computer’s name").fontWeight(.semibold)
            Spacer()
            TextField("Name", text: $name).textFieldStyle(.plain).padding(.horizontal, 8).frame(width: 240, height: 28).background(Ink.field, in: RoundedRectangle(cornerRadius: 5))
                .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(Color(0x6A6A6A))).onSubmit { hub.rename(name) }.accessibilityLabel("This computer’s name")
        }.padding(.top, 18)
        Text("Other computers see this name when you check out a file.").font(.system(size: 12)).foregroundStyle(Ink.dim).padding(.top, 6)
        Text("Computers using this account").fontWeight(.semibold).padding(.top, 18).padding(.bottom, 8)
        let list = account.computers.isEmpty ? [Computer(id: hub.computerID, name: hub.computer, used: Date(), mine: true, loggedOut: false)] : account.computers
        Box {
            ScrollView {
                VStack(spacing: 0) {
                    ForEach(list) { c in
                        if c.id != list.first?.id { Rule() }
                        HStack {
                            Text(c.name).fontWeight(.medium).lineLimit(1)
                            Spacer()
                            Text(c.mine ? "This computer" : c.loggedOut ? "Logged out" : "Used " + c.used.formatted(.relative(presentation: .named))).font(.system(size: 12)).foregroundStyle(Ink.dim)
                        }.padding(.horizontal, 12).frame(height: 38)
                    }
                }
            }.scrollDisabled(list.count < 4).frame(height: CGFloat(min(list.count, 3)) * 39 - 1)
        }
        Button { asking = true } label: { Text(account.closing ? "Logging Out…" : "Log Out All Computers…").foregroundStyle(Color(0xFF8F84)) }.buttonStyle(FlatButton()).disabled(busy).padding(.top, 10)
    }
}

struct AccountsSheet: View {
    @EnvironmentObject var app: AppModel
    @EnvironmentObject var account: DriveAccount
    @ObservedObject var hub = Hub.shared
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openWindow) private var openWindow
    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text("Google accounts").font(.system(size: 16, weight: .semibold))
            Text("Each account has its own window and its own projects. They can all work at the same time.").font(.system(size: 12)).foregroundStyle(Ink.dim).padding(.top, 6).padding(.bottom, 16)
            Box {
                ScrollView {
                    VStack(spacing: 0) {
                        ForEach(hub.entries) { e in
                            if e.id != hub.entries.first?.id { Rule() }
                            HStack(spacing: 12) {
                                Image(systemName: "cloud").foregroundStyle(Ink.dim).frame(width: 18)
                                VStack(alignment: .leading, spacing: 1) {
                                    Text(e.email ?? "Not signed in").fontWeight(.semibold).lineLimit(1).truncationMode(.middle)
                                    Text(about(e)).font(.system(size: 12)).foregroundStyle(Ink.dim)
                                }
                                Spacer(minLength: 8)
                                if e.id == app.id { Text("This window").font(.system(size: 12)).foregroundStyle(Ink.dim) }
                                else { Button("Open Window") { dismiss(); openWindow(value: e.id) }.buttonStyle(FlatButton()) }
                            }.padding(.horizontal, 12).frame(height: 56)
                        }
                    }
                }.scrollDisabled(hub.entries.count < 5).frame(height: CGFloat(min(hub.entries.count, 4)) * 57 - 1)
            }
            Spacer(minLength: 16)
            HStack {
                Button("Add Google Account…") { let id = hub.add(like: account); dismiss(); openWindow(value: id) }.buttonStyle(FlatButton()).disabled(account.key == nil)
                Spacer()
                Button("Done") { dismiss() }.buttonStyle(FlatButton()).keyboardShortcut(.defaultAction)
            }
        }
        .padding(24).frame(width: 560, height: 330 + CGFloat(max(0, min(hub.entries.count, 4) - 2)) * 57).background(Ink.panel).foregroundStyle(Ink.text).font(.system(size: 13))
    }
    func about(_ e: Hub.Entry) -> String {
        let n = hub.projectCount(e.id)
        return (n == 1 ? "1 project" : "\(n) projects") + (e.free.map { ", \(bytes($0)) free" } ?? "")
    }
}
