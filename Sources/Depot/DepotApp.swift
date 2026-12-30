import SwiftUI

final class Delegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ s: NSApplication) -> Bool { true }
    @MainActor func applicationShouldTerminate(_ s: NSApplication) -> NSApplication.TerminateReply {
        if Hub.shared.models.values.contains(where: { $0.projects.contains(where: \.submitting) }) {
            let a = NSAlert()
            a.messageText = "A submit is still running"
            a.informativeText = "Files already copied are safe. The rest will still be listed next time."
            a.addButton(withTitle: "Keep Submitting"); a.addButton(withTitle: "Quit Anyway")
            if a.runModal() == .alertFirstButtonReturn { return .terminateCancel }
        }
        Hub.shared.quitting = true
        return .terminateNow
    }
}

/// One Google account's window.
struct AccountWindow: View {
    let id: String
    @ObservedObject private var hub = Hub.shared
    @Environment(\.openWindow) private var openWindow
    @Environment(\.dismiss) private var dismiss
    @State private var window: NSWindow?
    private static var restored = false
    var body: some View {
        if let model = hub.model(id) {
            RootView().environmentObject(model).environmentObject(model.account).tint(Ink.accent).preferredColorScheme(.dark).frame(minWidth: 980, minHeight: 600)
                .focusedSceneObject(model)
                .background(WindowFinder { window = $0 })
                .onAppear {
                    hub.change(id) { $0.open = true }
                    if !Self.restored {   // the other windows that were open last time
                        Self.restored = true
                        hub.entries.filter { $0.open == true && $0.id != id }.forEach { openWindow(value: $0.id) }
                    }
                    if id == Hub.first { snapshotIfAsked(model) }
                }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in model.refreshAll() }
                .onReceive(NotificationCenter.default.publisher(for: NSWindow.willCloseNotification)) { n in
                    if let window, n.object as? NSWindow === window, !hub.quitting { hub.change(id) { $0.open = false } }
                }
        } else { Color.clear.onAppear { dismiss() } }
    }
    /// Test aid: DEPOT_SNAPSHOT=/path.png draws the window to a picture and quits.
    private func snapshotIfAsked(_ model: AppModel) {
        let env = ProcessInfo.processInfo.environment
        guard let out = env["DEPOT_SNAPSHOT"] else { return }
        NSApp.appearance = NSAppearance(named: .darkAqua)
        if env["DEPOT_SUBMIT"] != nil {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.8) { model.selected?.note = env["DEPOT_SUBMIT"]!; model.selected?.submit() }
        }
        if let p = env["DEPOT_AWAY"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.selected?.markStoredOnly([p]) } }
        if let p = env["DEPOT_MARK"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.selected?.mark([p]) } }
        if let p = env["DEPOT_BACK"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.selected?.bringBack([p]) } }
        if let p = env["DEPOT_REVERT"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.selected?.revert([p]) } }
        if let m = env["DEPOT_MENU"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1.4) { if m == "submit" { model.selected?.openSubmit() } else { model.selected?.menu = .revert([m]) } } }
        if let w = env["DEPOT_WIDTH"].flatMap(Double.init) { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { NSApp.windows.first { $0.isVisible }?.setContentSize(NSSize(width: w, height: 700)) } }
        if env["DEPOT_ACCOUNT"] != nil { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.account.showing = true } }
        if env["DEPOT_ACCOUNTS"] != nil { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.account.listing = true } }
        if let p = env["DEPOT_OUT"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.selected?.checkOut(p.split(separator: ",").map(String.init)) } }
        if let p = env["DEPOT_GET"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.selected?.get(p.split(separator: ",").map(String.init)) } }
        // DEPOT_DRAG=x,y,distance (from the top left), several with a semicolon.
        if let list = env["DEPOT_DRAG"] {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.6) {
                guard let w = NSApp.windows.first(where: { $0.isVisible }), let h = w.contentView?.bounds.height else { return }
                for d in list.split(separator: ";").map({ $0.split(separator: ",").compactMap { Double($0) } }) where d.count == 3 {
                    func send(_ t: NSEvent.EventType, _ dx: Double) {
                        NSEvent.mouseEvent(with: t, location: NSPoint(x: d[0] + dx, y: h - d[1]), modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: w.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 1).map(w.sendEvent)
                    }
                    send(.leftMouseDown, 0)
                    for i in 1...10 { send(.leftMouseDragged, d[2] * Double(i) / 10); RunLoop.main.run(until: Date().addingTimeInterval(0.02)) }
                    send(.leftMouseUp, d[2])
                    RunLoop.main.run(until: Date().addingTimeInterval(0.1))
                }
            }
        }
        if env["DEPOT_NEW"] != nil { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.editing = AppModel.blank } }
        if env["DEPOT_FORM"] != nil { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.editing = model.selected?.project } }
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) {
            guard let w = NSApp.windows.first(where: { $0.isVisible }), let v = (w.attachedSheet ?? w).contentView?.superview,
                  let rep = v.bitmapImageRepForCachingDisplay(in: v.bounds) else { exit(1) }
            v.cacheDisplay(in: v.bounds, to: rep)
            try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: out))
            print("windows: \(NSApp.windows.filter { $0.isVisible && $0.styleMask.contains(.closable) }.count)")
            Hub.shared.models.values.forEach { $0.projects.forEach { p in print(p.project.name, tally(p.changeRows), "new:", p.fresh.count, "deleted elsewhere:", p.gone.count, p.problem ?? "") } }
            exit(0)
        }
    }
}

struct WindowFinder: NSViewRepresentable {
    var found: (NSWindow?) -> Void
    func makeNSView(context: Context) -> NSView { let v = NSView(); DispatchQueue.main.async { found(v.window) }; return v }
    func updateNSView(_ v: NSView, context: Context) {}
}

struct FileCommands: Commands {
    @FocusedObject private var model: AppModel?
    var body: some Commands {
        CommandGroup(replacing: .newItem) {
            Button("Add Project…") { model?.editing = AppModel.blank }.keyboardShortcut("n").disabled(model == nil)
            Button("Check for Changes") { model?.projects.forEach { $0.checkNow() } }.keyboardShortcut("r").disabled(model == nil)
            Divider()
            Button("Account and Computers…") { model?.account.showing = true }.disabled(model == nil)
            Button("Google Accounts…") { model?.account.listing = true }.disabled(model == nil)
        }
    }
}

@main struct DepotApp: App {
    @NSApplicationDelegateAdaptor(Delegate.self) var delegate
    var body: some Scene {
        WindowGroup("Depot", for: String.self) { $id in AccountWindow(id: id) } defaultValue: { Hub.first }
            .defaultSize(width: 1240, height: 780)
            .windowStyle(.hiddenTitleBar)
            .commands { FileCommands() }
    }
}
