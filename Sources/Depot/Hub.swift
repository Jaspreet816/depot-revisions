import DepotCore
import SwiftUI

/// Every Google account in Depot. Each has its own window, project list and sign-in, and they work side by side.
@MainActor final class Hub: ObservableObject {
    static let shared = Hub()
    static let first = "main"
    struct Entry: Codable, Identifiable { var id: String; var email: String?; var free: Int64?; var open: Bool? }

    @Published private(set) var entries: [Entry] = []
    /// What other computers see when a file is checked out here.
    @Published private(set) var computer: String
    let computerID: String
    private(set) var models: [String: AppModel] = [:]
    let base: URL
    var quitting = false
    private var list: URL { base.appendingPathComponent("accounts.json") }
    private var nameFile: URL { base.appendingPathComponent("computer.json") }

    private init() {
        let env = ProcessInfo.processInfo.environment
        base = env["DEPOT_HOME"].map { URL(fileURLWithPath: $0) } ?? URL.applicationSupportDirectory.appendingPathComponent("Depot")
        try? FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        let saved = (try? JSONDecoder().decode([String: String].self, from: Data(contentsOf: base.appendingPathComponent("computer.json"))))?["name"]
        computer = env["DEPOT_COMPUTER"] ?? saved ?? Host.current().localizedName ?? "Mac"
        computerID = env["DEPOT_COMPUTER"].map { $0.filter(\.isLetter) } ?? Fleet.thisComputer()
        // The folders are what counts. The list only adds what is known about each account.
        let known = (try? JSONDecoder().decode([Entry].self, from: Data(contentsOf: list))) ?? []
        let ids = ((try? FileManager.default.contentsOfDirectory(atPath: base.appendingPathComponent("accounts").path)) ?? []).filter { UUID(uuidString: $0) != nil }.sorted()
        entries = ([Self.first] + ids).map { id in known.first { $0.id == id } ?? Entry(id: id) }.filter { $0.id == Self.first || $0.email != nil || projectCount($0.id) > 0 }
    }
    func folder(_ id: String) -> URL { id == Self.first ? base : base.appendingPathComponent("accounts/\(id)") }
    func projectCount(_ id: String) -> Int {
        if let m = models[id] { return m.projects.count }
        return ((try? JSONSerialization.jsonObject(with: Data(contentsOf: folder(id).appendingPathComponent("projects.json")))) as? [Any])?.count ?? 0
    }
    func model(_ id: String) -> AppModel? {
        if let m = models[id] { return m }
        guard entries.contains(where: { $0.id == id }) else { return nil }
        let m = AppModel(id, folder: folder(id)); models[id] = m
        return m
    }
    /// Starts with the same key file. The sign-in is its own.
    func add(like a: DriveAccount) -> String {
        let id = UUID().uuidString
        entries.append(Entry(id: id))
        let m = AppModel(id, folder: folder(id), key: a.key); models[id] = m
        m.account.showing = true
        return id
    }
    func change(_ id: String, _ f: (inout Entry) -> Void) {
        guard let i = entries.firstIndex(where: { $0.id == id }) else { return }
        f(&entries[i])
        try? JSONEncoder().encode(entries).write(to: list, options: .atomic)
    }
    func owner(of email: String) -> String? { entries.first { $0.email?.lowercased() == email.lowercased() }?.id }
    func rename(_ n: String) {
        let n = n.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !n.isEmpty, n != computer else { return }
        computer = n
        try? JSONEncoder().encode(["name": n]).write(to: nameFile, options: .atomic)
        models.values.forEach { $0.account.rename(n) }
    }
}
