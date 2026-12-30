import Foundation

public struct Project: Codable, Identifiable, Hashable, Sendable {
    public var id: UUID
    public var name: String
    /// Folder the user works in.
    public var source: String
    /// Folder that receives submits (usually inside Google Drive).
    public var destination: String
    /// How many older copies of each file to keep.
    public var keepVersions: Int
    public var ignore: [String]
    /// Set after the first submit, so a missing history is an error and never looks like a new project.
    public var hasSubmitted: Bool
    /// Upload straight to Google Drive. `destination` is unused then.
    public var useDrive: Bool?
    /// The Google account this project belongs to, so it can't go to the wrong one.
    public var driveAccount: String?
    public var isDrive: Bool { useDrive == true }

    public init(name: String, source: String, destination: String, keepVersions: Int = 5,
                ignore: [String] = Project.defaultIgnore) {
        id = UUID(); self.name = name; self.source = source; self.destination = destination
        self.keepVersions = keepVersions; self.ignore = ignore; hasSubmitted = false
    }

    public static let defaultIgnore = [
        ".DS_Store", "._*", ".git", "*.blend[0-9]", "*.blend[0-9][0-9]", "*.blend@",
        "*.tmp", "*.swp", "~$*", "*.crdownload",
    ]
    public var storeURL: URL { URL(fileURLWithPath: destination).appendingPathComponent(name) }
}

public enum ChangeKind: String, Codable, Sendable, CaseIterable { case added, updated, deleted }

public struct FileStat: Equatable, Sendable {
    public var size: Int64
    public var mtime: Int64   // nanoseconds
    var date: Date { Date(timeIntervalSince1970: Double(mtime) / 1e9) }
}

public struct Change: Identifiable, Hashable, Sendable {
    public var path: String
    public var kind: ChangeKind
    public var size: Int64
    public var modified: Date?
    /// Chosen with Mark for Delete, so the file may still be on this Mac until the submit.
    public var marked = false
    /// The file on this Mac is an earlier submitted version, not an edit.
    public var behind = false
    /// Edited here, while another computer submitted a newer version.
    public var clash = false
    /// Whether the file is on this Mac.
    public var here = true
    /// The version in the history when this was noticed. 0: not there. -1: not known.
    public var rev = -1
    /// Where the same file was at the last submit, when it was moved or renamed since.
    public var from: String?
    public var id: String { path }
    public init(path: String, kind: ChangeKind, size: Int64, modified: Date? = nil, marked: Bool = false, behind: Bool = false, clash: Bool = false, here: Bool = true, rev: Int = -1, from: String? = nil) {
        self.path = path; self.kind = kind; self.size = size; self.modified = modified; self.marked = marked; self.behind = behind; self.clash = clash; self.here = here; self.rev = rev; self.from = from
    }
}

public struct Revision: Codable, Hashable, Sendable {
    public var rev: Int
    public var date: Date
    public var size: Int64
    public var hash: String
    /// Path inside "Old versions".
    public var archived: String
    public var driveID: String?
}

public struct FileRecord: Codable, Sendable {
    public var rev: Int
    public var size: Int64
    public var mtime: Int64
    public var hash: String
    public var date: Date
    public var deleted: Bool
    public var older: [Revision]
    public var driveID: String?
    /// When it was deleted. Until its copies are gone for good, `older` and `driveID` still say what to bring back.
    public var trashed: Date?
    /// Set when a file was moved away from this path. Missing in histories from before Depot 0.3.
    public var moved: Moved?
    /// Google Drive empties its bin after 30 days. Other submit folders follow the same rule.
    public static let binDays = 30
    public func daysLeft(_ now: Date = Date()) -> Int {
        guard deleted, let trashed else { return 0 }
        return max(0, Int((Double(Self.binDays) - now.timeIntervalSince(trashed) / 86400).rounded(.up)))
    }
    public var canBringBack: Bool { daysLeft() > 0 }
}

public struct SubmittedFile: Codable, Hashable, Sendable {
    public var path: String
    public var kind: ChangeKind
    /// The version this submit created. For a delete, the last version before it.
    public var rev: Int
    public var size: Int64
    /// The old path, when this submit moved or renamed the file. Its kind is then `updated`, which older Depots understand.
    public var from: String?
    public init(path: String, kind: ChangeKind, rev: Int, size: Int64, from: String? = nil) { self.path = path; self.kind = kind; self.rev = rev; self.size = size; self.from = from }
}

public struct Submit: Codable, Identifiable, Hashable, Sendable {
    public var number: Int
    public var date: Date
    public var note: String
    public var files: [SubmittedFile]
    /// The computer it came from. Missing in submits made by Depot 0.1.
    public var by: String?
    public var id: Int { number }
    /// "#11" and "11" find submit 11 (and 110). Anything else is looked for in the note and the file paths.
    public func matches(_ text: String) -> Bool {
        let t = text.trimmingCharacters(in: .whitespaces), n = t.hasPrefix("#") ? String(t.dropFirst()) : t
        if t.isEmpty { return true }
        if !n.isEmpty, n.allSatisfy({ ("0"..."9").contains($0) }) { return String(number).hasPrefix(n) }
        return note.localizedCaseInsensitiveContains(t) || files.contains { $0.path.localizedCaseInsensitiveContains(t) || $0.from?.localizedCaseInsensitiveContains(t) == true }
    }
}

public struct Manifest: Codable, Sendable {
    public var format = 1
    public var files: [String: FileRecord] = [:]
    public var submits: [Submit] = []
    public init() {}
}

extension Manifest {
    /// The computer that last submitted a file, or deleted it.
    public func lastBy(_ path: String) -> String? { submits.last { $0.files.contains { $0.path == path || $0.from == path } }?.by }
}

/// What a check of the project folder found.
public struct Scan: Sendable {
    public var changes: [Change], manifest: Manifest
    /// Submitted by another computer and never on this one.
    public var fresh: [String] = []
    /// Still on this computer, but deleted by another one.
    public var gone: [Change] = []
    /// Moved by another computer. `path` is the new place and `from` is where the copy on this computer still is.
    public var moving: [Change] = []
}

public enum DepotError: LocalizedError, Equatable {
    case sourceMissing(String), destinationMissing(String), historyMissing, historyUnreadable
    case newerFormat, overlapping, changedWhileCopying, copyMismatch, versionGone, cancelled
    case binEmptied, notSubmitted, storedCopyMissing, alreadyHere, noSpace(Int64, Int64)
    case submittingElsewhere(String), checkedOut(String), newerInDrive(String?), historyMoved, placeTaken

    public var errorDescription: String? {
        switch self {
        case .sourceMissing(let p): return "Can’t find the project folder “\(p)”. If it’s on an external drive, plug it in."
        case .destinationMissing(let p): return "Can’t find the submit folder “\(p)”. If it’s on an external drive, plug it in."
        case .historyMissing: return "This project’s history isn’t in the submit folder. Google Drive may still be syncing. Nothing was changed."
        case .historyUnreadable: return "This project’s history file can’t be read. Nothing was changed."
        case .newerFormat: return "This project was submitted with a newer version of Depot."
        case .overlapping: return "The submit folder can’t be inside the project folder, or the other way round."
        case .changedWhileCopying: return "The file was being saved during the submit. Submit it again."
        case .copyMismatch: return "The copy didn’t match the original, so it was not used."
        case .versionGone: return "This version is no longer kept."
        case .cancelled: return "Submit stopped."
        case .binEmptied: return "It’s no longer in the bin, so it can’t be brought back."
        case .notSubmitted: return "This file has changes that aren’t submitted, so it was left on your Mac."
        case .storedCopyMissing: return "The submitted copy couldn’t be confirmed, so the file was left on your Mac."
        case .alreadyHere: return "The file on your Mac has changes that aren’t submitted, so it was left alone."
        case .submittingElsewhere(let n): return "\(n) is submitting to this project right now. Submit again when it’s done."
        case .checkedOut(let n): return "\(n) has this file checked out."
        case .newerInDrive(let n): return "\(n ?? "Another computer") submitted a newer version of this file. Look at it, then submit again if you still want yours."
        case .placeTaken: return "There’s already a file in that place, so nothing was moved."
        case .historyMoved: return "Another computer submitted at the same time. Submit the rest again."
        case .noSpace(let need, let have):
            let f = { (n: Int64) in ByteCountFormatter.string(fromByteCount: n, countStyle: .file) }
            return "Not enough space. This needs \(f(need)) and the drive has \(f(have)) free."
        }
    }
}
