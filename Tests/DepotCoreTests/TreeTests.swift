import XCTest
@testable import DepotCore

final class TreeTests: XCTestCase {
    func draw(_ f: [String], root: String? = nil, shut: Set<String> = [], by: (String, String) -> Bool = { $0 < $1 }) -> [String] {
        fileTree(f, root: root, shut: shut, path: { $0 }, before: by).map { r in
            let g = r.guides.map { switch $0 { case .pass: "│"; case .tee: "├"; case .end: "└"; case .gap: " " } }.joined()
            switch r.kind { case .folder(let n, let fs, _): return "\(g)\(n)/ \(fs.count)"; case .file(let p): return g + (p as NSString).lastPathComponent }
        }
    }
    func testNestedFoldersAndLines() {
        let f = ["b/two.txt", "a/deep/er/x", "a/deep/y", "a/z", "root.txt", "b/act 10/q", "b/act 2/p"]
        XCTAssertEqual(draw(f), ["root.txt", "a/ 3", "├z", "└deep/ 2", " ├y", " └er/ 1", "  └x", "b/ 3", "├two.txt", "├act 2/ 1", "│└p", "└act 10/ 1", " └q"])
    }
    func testProjectFolderOnTop() {
        let f = ["b/x", "z.txt", "a/y", "c.txt"]
        XCTAssertEqual(draw(f, root: "Shot"), ["Shot/ 4", "├c.txt", "├z.txt", "├a/ 1", "│└y", "└b/ 1", " └x"])
        XCTAssertEqual(draw(f, root: "Shot", shut: ["/"]), ["Shot/ 4"], "closing it hides everything")
        XCTAssertEqual(draw(["c.txt"], root: "Shot"), ["Shot/ 1", "└c.txt"])
    }
    func testLastFolderLeavesNoLineBelow() { XCTAssertEqual(draw(["a/b/c"]), ["a/ 1", "└b/ 1", " └c"]) }
    func testClosedFolderHidesOnlyItsOwn() {
        XCTAssertEqual(draw(["a/b/x", "a/c/y", "ab/z"], shut: ["a/b/"]), ["a/ 2", "├b/ 1", "└c/ 1", " └y", "ab/ 1", "└z"])
        XCTAssertEqual(draw(["a/b/x", "ab/z"], shut: ["a/"]), ["a/ 1", "ab/ 1", "└z"])
    }
    func testSortAndSameNamedFileAndFolder() {
        XCTAssertEqual(draw(["a/1", "a/2"], by: { $0 > $1 }), ["a/ 2", "├2", "└1"])
        let r = fileTree(["a", "a/b", "A/c"], path: { $0 }, before: { $0 < $1 }); XCTAssertEqual(Set(r.map(\.id)).count, r.count)
    }
    func testManyFiles() {
        let f = (0..<20_000).map { "s\($0 % 40)/t\($0 % 400)/f\($0)" }, t = Date()
        XCTAssertEqual(fileTree(f, path: { $0 }, before: { $0 < $1 }).count, 20_000 + 40 + 400)
        XCTAssertLessThan(Date().timeIntervalSince(t), 2)
    }
}
