import DepotCore
import SwiftUI

/// Widths the user dragged. The same in every project, and kept for next time.
@MainActor final class Widths: ObservableObject {
    static let shared = Widths()
    @Published var columns = Columns.normal
    @Published var side: Double
    @Published var details: Double
    @Published var history: Double
    static let side = 212.0, pane = 300.0
    private init() {
        let d = UserDefaults.standard
        func saved(_ k: String, _ n: Double) -> Double { let v = d.double(forKey: k); return v > 0 ? v : n }
        side = saved("width.side", Self.side); details = saved("width.details", Self.pane); history = saved("width.history", Self.pane)
        if let c = d.array(forKey: "width.columns") as? [Double], c.count == columns.count { columns = c }
    }
    func save() {
        let d = UserDefaults.standard
        d.set(side, forKey: "width.side"); d.set(details, forKey: "width.details"); d.set(history, forKey: "width.history"); d.set(columns, forKey: "width.columns")
    }
}

/// A line that can be dragged sideways. Double-click puts the normal width back.
struct Grip: View {
    var start: () -> Void, move: (Double) -> Void, reset: () -> Void
    /// The line's own height. Nil fills the space.
    var height: CGFloat?
    @State private var dragging = false
    @State private var over = false
    var body: some View {
        ZStack {
            Color.clear
            Rectangle().fill(dragging || over ? Ink.accent : height == nil ? .clear : Ink.edge).frame(width: dragging || over ? 2 : 1, height: height)
        }
        .frame(width: 11)
        .overlay(MouseLine(over: { over = $0 }, start: { dragging = true; start() }, move: move, end: { dragging = false; Widths.shared.save() }, reset: { reset(); Widths.shared.save() }))
        .help("Drag to change the width. Double-click for the normal width.").accessibilityHidden(true)
    }
}

/// A list with a panel beside it, and a line between them to drag.
struct Split<L: View, R: View>: View {
    @ObservedObject private var widths = Widths.shared
    @State private var from = 0.0
    @ViewBuilder var left: L
    @ViewBuilder var right: (Double) -> R
    var body: some View {
        GeometryReader { g in
            let most = max(240, g.size.width - 380), w = min(max(240, widths.details), most)
            HStack(spacing: 0) { left.frame(width: max(0, g.size.width - w)); right(w).frame(width: w) }
                .overlay(alignment: .trailing) {
                    Grip(start: { from = w }, move: { widths.details = min(most, max(240, from - $0)) }, reset: { widths.details = Widths.pane }).padding(.trailing, w - 6)
                }
        }
    }
}

/// The mouse handling, by AppKit: right cursor, works on the first click, and never drags the window instead.
struct MouseLine: NSViewRepresentable {
    var over: (Bool) -> Void, start: () -> Void, move: (Double) -> Void, end: () -> Void, reset: () -> Void
    final class Line: NSView {
        var act: MouseLine?
        private var from: CGFloat?
        override var mouseDownCanMoveWindow: Bool { false }
        override func acceptsFirstMouse(for e: NSEvent?) -> Bool { true }
        override func resetCursorRects() { addCursorRect(bounds, cursor: .resizeLeftRight) }
        override func updateTrackingAreas() {
            super.updateTrackingAreas()
            trackingAreas.forEach(removeTrackingArea)
            addTrackingArea(NSTrackingArea(rect: bounds, options: [.mouseEnteredAndExited, .activeInKeyWindow], owner: self))
        }
        override func mouseEntered(with e: NSEvent) { act?.over(true) }
        override func mouseExited(with e: NSEvent) { act?.over(false) }
        override func mouseDown(with e: NSEvent) {
            if e.clickCount == 2 { act?.reset(); return }
            from = e.locationInWindow.x; act?.start()
        }
        override func mouseDragged(with e: NSEvent) { if let from { act?.move(e.locationInWindow.x - from) } }
        override func mouseUp(with e: NSEvent) { if from != nil { from = nil; act?.end() } }
    }
    func makeNSView(context: Context) -> Line { let v = Line(); v.act = self; return v }
    func updateNSView(_ v: Line, context: Context) { v.act = self }
}
