import Foundation

/// The connecting line in one level of indent. tee: more follows below. end: the last one in its folder.
public enum TreeGuide: Sendable { case pass, tee, end, gap }

/// One line of a folder tree: a folder, or a file inside it.
public struct TreeRow<File>: Identifiable {
    public enum Kind { case folder(name: String, files: [File], open: Bool), file(File) }
    /// The path, with a slash at the end for a folder.
    public var id: String
    public var kind: Kind
    public var guides: [TreeGuide]
}

/// Lays files out as a tree: files first, then subfolders. `root` puts everything inside one top folder with that name.
/// `shut` holds the ids of closed folders. The top folder's id is "/".
public func fileTree<File>(_ files: [File], root: String? = nil, shut: Set<String> = [], path: (File) -> String, before: (File, File) -> Bool) -> [TreeRow<File>] {
    var out: [TreeRow<File>] = []
    /// `lead` is nil when there is no folder above, so no lines are needed.
    func walk(_ inside: [(parts: [Substring], file: File)], _ base: String, _ depth: Int, _ lead: [TreeGuide]?) {
        let own = inside.filter { $0.parts.count == depth + 1 }.map(\.file).sorted(by: before)
        let dirs = Dictionary(grouping: inside.filter { $0.parts.count > depth + 1 }) { String($0.parts[depth]) }
            .sorted { let o = $0.key.localizedStandardCompare($1.key); return o == .orderedSame ? $0.key < $1.key : o == .orderedAscending }
        let last = dirs.count + own.count - 1
        for (i, f) in own.enumerated() {
            out.append(TreeRow(id: path(f), kind: .file(f), guides: lead.map { $0 + [i == last ? .end : .tee] } ?? []))
        }
        for (i, d) in dirs.enumerated() {
            let id = base + d.key + "/", open = !shut.contains(id), end = own.count + i == last
            out.append(TreeRow(id: id, kind: .folder(name: d.key, files: d.value.map(\.file), open: open), guides: lead.map { $0 + [end ? .end : .tee] } ?? []))
            if open { walk(d.value, id, depth + 1, lead.map { $0 + [end ? .gap : .pass] } ?? []) }
        }
    }
    let open = !shut.contains("/")
    if let root { out.append(TreeRow(id: "/", kind: .folder(name: root, files: files, open: open), guides: [])) }
    if root == nil || open { walk(files.map { (path($0).split(separator: "/"), $0) }, "", 0, root == nil ? nil : []) }
    return out
}
