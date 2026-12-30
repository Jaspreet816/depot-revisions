import XCTest
@testable import DepotCore

final class ColumnTests: XCTestCase {
    func testFitAlwaysFillsTheWidth() {
        for t in stride(from: 260.0, to: 2000, by: 37) {
            for lock in [true, false] {
                for want in [Columns.normal, Columns.least, [400, 300, 300, 400]] {
                    let w = Columns.fit(want, total: t, lock: lock)
                    XCTAssertEqual(w.reduce(0, +), t, accuracy: 0.01); XCTAssertGreaterThanOrEqual(w[0], 139.9); XCTAssertGreaterThan(w[2], 0); XCTAssertGreaterThan(w[4], 0)
                    if !lock { XCTAssertEqual(w[3], 0) }
                }
            }
        }
        XCTAssertEqual(Columns.fit(Columns.normal, total: 700, lock: true), [240, 114, 82, 116, 148])
    }
    func testDragPushesOneAfterAnother() {
        let s = Columns.fit(Columns.normal, total: 700, lock: true)
        XCTAssertEqual(Columns.drag(s, .date, by: 30), [270, 84, 82, 116, 148])
        XCTAssertEqual(Columns.drag(s, .date, by: 9999), [496, 60, 56, 44, 44])
        XCTAssertEqual(Columns.drag(s, .status, by: -20), [240, 114, 82, 96, 168])
        XCTAssertEqual(Columns.drag(s, .status, by: -9999), [140, 60, 56, 44, 400])
        XCTAssertEqual(Columns.drag([300, 0, 82, 0, 148], .status, by: -40), [286, 0, 56, 0, 188])
        for c in Columns.Kind.allCases { for d in [-500.0, -7, 0, 7, 500] { XCTAssertEqual(Columns.drag(s, c, by: d).reduce(0, +), 700, accuracy: 0.01) } }
    }
}
