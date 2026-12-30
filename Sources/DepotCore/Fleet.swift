import CryptoKit
import Foundation
import IOKit

public struct Computer: Identifiable, Sendable, Equatable {
    public var id: String, name: String, used: Date, mine: Bool, loggedOut: Bool
    public init(id: String, name: String, used: Date, mine: Bool, loggedOut: Bool) { self.id = id; self.name = name; self.used = used; self.mine = mine; self.loggedOut = loggedOut }
}
/// Who has a file checked out.
public struct Holder: Sendable, Equatable {
    public var name: String, since: Date, mine: Bool
    public init(name: String, since: Date, mine: Bool) { self.name = name; self.since = since; self.mine = mine }
}

/// The computers sharing one Google account: their names, what each has checked out, and whose turn it is to submit.
/// Each computer writes only its own small file in Drive ("Depot/Computer <id>.json") and reads the others', so two can never overwrite each other.
/// To claim something, a computer writes its claim and then reads the others' files. Whoever writes second is sure to see the first one and steps back.
public actor Fleet {
    struct Claim: Codable, Equatable { var id: String; var since: Date }
    struct Page: Codable, Equatable {
        var id: String, name: String, signIn = ""
        var out: [String: [String: Claim]] = [:]   // project, then path
        var over: Set<String> = []                 // claims of other computers that this one took over
        var submitting: [String: String] = [:]     // project, and a mark for this submit
        var ended: Set<String> = []                // sign-ins closed with Log Out All Computers
        init(id: String, name: String) { self.id = id; self.name = name }
        init(from d: Decoder) throws {
            let c = try d.container(keyedBy: CodingKeys.self)
            id = try c.decode(String.self, forKey: .id); name = try c.decode(String.self, forKey: .name)
            signIn = try c.decodeIfPresent(String.self, forKey: .signIn) ?? ""
            out = try c.decodeIfPresent([String: [String: Claim]].self, forKey: .out) ?? [:]
            over = try c.decodeIfPresent(Set<String>.self, forKey: .over) ?? []
            submitting = try c.decodeIfPresent([String: String].self, forKey: .submitting) ?? [:]
            ended = try c.decodeIfPresent(Set<String>.self, forKey: .ended) ?? []
        }
    }
    private struct Known: Codable { var file: String; var md5: String?; var used: Date; var page: Page }

    /// A submit renews its turn every minute. After five quiet minutes (a crash, or a lid closed) others may go ahead.
    static let quiet: TimeInterval = 300
    static let touch: TimeInterval = 600

    private let api: DriveAPI, me: String, cache: URL, signIn: String
    public private(set) var name: String
    private var pages: [String: Known] = [:]
    private var held: Set<String> = []
    private var depot: String?
    private var tail: Task<Void, Never>?

    public init(api: DriveAPI, id: String, name: String, signIn: String, cache: URL) {
        self.api = api; me = id; self.name = name; self.signIn = signIn; self.cache = cache
        let dec = JSONDecoder(); dec.dateDecodingStrategy = .secondsSince1970
        if let d = try? Data(contentsOf: cache), let p = try? dec.decode([String: Known].self, from: d) { pages = p }
    }

    /// The same for this computer and user every time, and different on a copy of this Mac's files.
    public static func thisComputer() -> String {
        let s = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("IOPlatformExpertDevice")); defer { IOObjectRelease(s) }
        let hw = IORegistryEntryCreateCFProperty(s, "IOPlatformUUID" as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? String ?? Host.current().localizedName ?? "mac"
        return SHA256.hash(data: Data("depot|\(hw)|\(NSUserName())".utf8)).prefix(8).map { String(format: "%02x", $0) }.joined()
    }

    // MARK: What is known, without asking Drive

    private var voided: Set<String> { pages.values.reduce(into: []) { $0.formUnion($1.page.over) } }
    private func others(_ project: String, _ path: String, _ voided: Set<String>) -> [(page: Page, claim: Claim)] {
        pages.values.filter { $0.page.id != me }.compactMap { k in k.page.out[project]?[path].flatMap { voided.contains($0.id) ? nil : (k.page, $0) } }
    }
    public func holders(_ project: String) -> [String: Holder] {
        let voided = voided
        var best: [String: (id: String, holder: Holder)] = [:]
        for k in pages.values {
            for (path, c) in k.page.out[project] ?? [:] where !voided.contains(c.id) && (best[path].map { c.id < $0.id } ?? true) {
                best[path] = (c.id, Holder(name: k.page.name, since: c.since, mine: k.page.id == me))
            }
        }
        return best.mapValues(\.holder)
    }
    public var computers: [Computer] {
        let ended = pages.values.reduce(into: Set<String>()) { $0.formUnion($1.page.ended) }
        return pages.values.map { Computer(id: $0.page.id, name: $0.page.id == me ? name : $0.page.name, used: $0.used, mine: $0.page.id == me, loggedOut: ended.contains($0.page.signIn)) }
            .sorted { $0.mine != $1.mine ? $0.mine : $0.used > $1.used }
    }
    /// Another computer pressed Log Out All Computers.
    public var isLoggedOut: Bool { !signIn.isEmpty && pages.values.contains { $0.page.ended.contains(signIn) } }

    // MARK: Reading and writing

    /// One at a time: every window of this account shares the same file.
    private func inTurn<T: Sendable>(_ work: @escaping () async throws -> T) async throws -> T {
        let before = tail
        let t = Task { await before?.value; return try await work() }
        tail = Task { _ = await t.result }
        return try await t.value
    }
    private func folder(make: Bool) async throws -> String? {
        if depot == nil { depot = try await api.find("Depot", in: "root", folder: true)?.id }
        if depot == nil, make { depot = try await api.create("Depot", in: "root", folder: true) }
        return depot
    }
    private func save() {
        let enc = JSONEncoder(); enc.dateEncodingStrategy = .secondsSince1970
        try? enc.encode(pages).write(to: cache, options: .atomic)
    }
    /// `sure` reads every file itself instead of trusting the list, which can be a moment behind.
    private func pull(sure: Bool = false, make: Bool = false) async throws {
        depot = nil
        guard let d = try await folder(make: make) else { pages = pages.filter { $0.key == me }; pages[me]?.file = ""; save(); return }
        let dec = JSONDecoder(); dec.dateDecodingStrategy = .secondsSince1970
        var now: [String: Known] = [:]
        for f in try await api.files(in: d) {
            guard let n = f.name, n.hasPrefix("Computer "), n.hasSuffix(".json") else { continue }
            let id = String(n.dropFirst(9).dropLast(5))
            guard now[id] == nil else { continue }
            if var k = pages[id], k.file == f.id, k.md5 == f.md5Checksum, !sure || id == me { k.used = f.modified ?? k.used; now[id] = k; continue }
            do {
                let d = try await api.read(f.id)
                guard let p = try? dec.decode(Page.self, from: d), p.id == id else { continue }
                now[id] = Known(file: f.id, md5: f.md5Checksum, used: f.modified ?? .distantPast, page: p)
            } catch DriveError.refused { continue }
        }
        // Not in the list: gone, or so new that the list doesn't have it yet.
        for (id, k) in pages where now[id] == nil && !k.file.isEmpty {
            if let f = try await api.info(k.file), f.trashed != true { now[id] = k } else if id == me { now[id] = k; now[id]!.file = "" }
        }
        pages = now; save()
    }
    private var mine: Page {
        var p = pages[me]?.page ?? Page(id: me, name: name)
        p.name = name; p.signIn = signIn
        p.submitting = p.submitting.filter { held.contains($0.key) }   // left over from a crash
        let gone = voided
        p.out = p.out.mapValues { $0.filter { !gone.contains($0.value.id) } }.filter { !$0.value.isEmpty }
        return p
    }
    private func put(_ p: Page) async throws {
        let enc = JSONEncoder(); enc.dateEncodingStrategy = .secondsSince1970; enc.outputFormatting = [.sortedKeys]
        let d = try enc.encode(p)
        for again in [false, true] {
            if (pages[me]?.file ?? "").isEmpty {
                let id = try await api.create("Computer \(me).json", in: try await folder(make: true)!, folder: false)
                pages[me] = Known(file: id, md5: nil, used: api.now, page: p)
            }
            do {
                let f = try await api.replace(pages[me]!.file, with: d)
                pages[me] = Known(file: f.id, md5: f.md5Checksum, used: api.now, page: p); save(); return
            } catch DriveError.refused(404, _) where !again { pages[me]?.file = "" }
        }
    }

    /// Reads what the other computers are doing, and shows them this one is in use.
    public func refresh() async throws {
        try await inTurn { [self] in
            try await pull()
            guard depot != nil, !isLoggedOut else { return }
            let p = mine, k = pages[me]
            if k == nil || k!.file.isEmpty || k!.page != p || api.now.timeIntervalSince(k!.used) > Self.touch { try await put(p) }
        }
    }
    public func rename(_ n: String) async throws {
        name = n
        try await inTurn { [self] in try await pull(); try await put(mine) }
    }

    // MARK: Check Out

    /// Returns the files that couldn't be checked out, with the computer that has each.
    @discardableResult public func checkOut(_ paths: [String], in project: String, takeOver: Bool = false) async throws -> [String: String] {
        try await inTurn { [self] in
            var want = paths, refused: [String: String] = [:]
            for attempt in 0..<4 where !want.isEmpty {
                try await pull(sure: true, make: true)
                var p = mine, added: [String] = []
                let voided = voided, date = api.now
                for path in want {
                    let theirs = others(project, path, voided)
                    if let o = theirs.first {
                        guard takeOver, attempt == 0 else { refused[path] = o.page.name; continue }
                        p.over.formUnion(theirs.map(\.claim.id))
                    } else if p.out[project]?[path] != nil { continue }
                    p.out[project, default: [:]][path] = Claim(id: UUID().uuidString, since: date); added.append(path)
                }
                guard !added.isEmpty else { break }
                try await put(p)
                try await pull(sure: true)
                let after = self.voided
                want = added.filter { !others(project, $0, after).isEmpty }
                guard !want.isEmpty else { break }
                // Another computer did the same at the same moment: both step back, wait a little and try again.
                for path in want { refused[path] = others(project, path, after).first?.page.name; p.out[project]?[path] = nil }
                try await put(p)
                if attempt == 3 { break }
                try await Task.sleep(for: .seconds(api.retryUnit * Double.random(in: 0.2...2)))
                want.forEach { refused[$0] = nil }
            }
            return refused
        }
    }
    public func undoCheckOut(_ paths: [String], in project: String) async throws {
        try await inTurn { [self] in
            try await pull()
            var p = mine; paths.forEach { p.out[project]?[$0] = nil }
            if p != pages[me]?.page { try await put(p) }
        }
    }

    // MARK: Taking turns to submit

    private func busy(_ project: String) -> String? {
        pages.values.first { $0.page.id != me && $0.page.submitting[project] != nil && api.now.timeIntervalSince($0.used) < Self.quiet }?.page.name
    }
    func isHeld(_ project: String) -> Bool { held.contains(project) }
    func lock(_ project: String) async throws {
        while held.contains(project) { try await Task.sleep(for: .milliseconds(100)) }
        held.insert(project)
        do {
            try await inTurn { [self] in
                var other = ""
                for _ in 0..<4 {
                    try await pull(sure: true, make: true)
                    if let n = busy(project) { throw DepotError.submittingElsewhere(n) }
                    var p = mine; p.submitting[project] = UUID().uuidString
                    try await put(p)
                    try await pull(sure: true)
                    guard let n = busy(project) else { return }
                    other = n
                    p.submitting[project] = nil; try await put(p)
                    try await Task.sleep(for: .seconds(api.retryUnit * Double.random(in: 0.2...2)))
                }
                throw DepotError.submittingElsewhere(other)
            }
        } catch { held.remove(project); throw error }
    }
    /// Keeps the turn during a long submit.
    func renew() async { try? await inTurn { [self] in try await put(mine) } }
    /// If this can't be sent, the turn runs out by itself.
    func unlock(_ project: String, release paths: [String], moved: [String: String] = [:]) async {
        held.remove(project)
        try? await inTurn { [self] in
            var p = mine; paths.forEach { p.out[project]?[$0] = nil }
            for (a, b) in moved { if let c = p.out[project]?.removeValue(forKey: a) { p.out[project]?[b] = c } }   // a check out goes along with its file
            if p.out[project]?.isEmpty == true { p.out[project] = nil }
            try await put(p)
        }
    }

    // MARK: Log Out All Computers

    /// Tells every computer to forget its sign-in, then asks Google to cancel Depot's access.
    public func logOutAll() async throws {
        try await inTurn { [self] in
            try await pull(sure: true, make: true)
            var p = mine; p.ended.formUnion(pages.values.map(\.page.signIn).filter { !$0.isEmpty }); p.ended.insert(signIn)
            try await put(p)
        }
        try await api.tokens.revoke()
    }
}
