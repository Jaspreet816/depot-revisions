import Foundation

/// Widths of a file list's columns. Name takes whatever the others leave.
public enum Columns {
    public enum Kind: Int, CaseIterable, Sendable { case date, size, lock, status }
    public static let normal: [Double] = [114, 82, 116, 148], least: [Double] = [60, 56, 44, 44], name = 140.0

    /// The name's width, then the others. 0 means there is no room for that column.
    public static func fit(_ want: [Double], total: Double, lock: Bool) -> [Double] {
        var w = want
        if !lock { w[Kind.lock.rawValue] = 0 }
        func over() -> Double { max(0, w.reduce(name, +) - total) }
        for i in w.indices.reversed() where w[i] > normal[i] { w[i] -= min(over(), w[i] - normal[i]) }
        if over() > 0 { w[Kind.date.rawValue] = 0 }
        if over() > 0 { w[Kind.lock.rawValue] = 0 }
        for i in w.indices.reversed() where w[i] > least[i] { w[i] -= min(over(), w[i] - least[i]) }
        return [max(0, total - w.reduce(0, +))] + w
    }
    /// Moves the line at the left edge of `column` by `by`. The columns it pushes against shrink one after another, and none disappears.
    public static func drag(_ start: [Double], _ column: Kind, by: Double) -> [Double] {
        var w = start
        let small = [min(name, start[0])] + zip(least, start.dropFirst()).map { min($0, $1) }
        let at = column.rawValue + 1, shown = w.indices.filter { w[$0] > 0 }
        guard w[at] > 0, let left = shown.last(where: { $0 < at }) else { return w }
        var need = abs(by), got = 0.0
        for i in by > 0 ? shown.filter({ $0 >= at }) : shown.filter({ $0 < at }).reversed() {
            let d = min(need, w[i] - small[i]); w[i] -= d; need -= d; got += d
        }
        w[by > 0 ? left : at] += got
        return w
    }
}
