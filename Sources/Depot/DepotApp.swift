import SwiftUI

final class Delegate: NSObject, NSApplicationDelegate {
    var model: AppModel?
    func applicationShouldTerminateAfterLastWindowClosed(_ s: NSApplication) -> Bool { true }
    @MainActor func applicationShouldTerminate(_ s: NSApplication) -> NSApplication.TerminateReply {
        guard model?.projects.contains(where: \.submitting) == true else { return .terminateNow }
        let a = NSAlert()
        a.messageText = "A submit is still running"
        a.informativeText = "Files already copied are safe. The rest will still be listed next time."
        a.addButton(withTitle: "Keep Submitting"); a.addButton(withTitle: "Quit Anyway")
        return a.runModal() == .alertFirstButtonReturn ? .terminateCancel : .terminateNow
    }
}

@main struct DepotApp: App {
    @NSApplicationDelegateAdaptor(Delegate.self) var delegate
    @StateObject private var model = AppModel()
    var body: some Scene {
        Window("Depot", id: "main") {
            RootView().environmentObject(model).environmentObject(model.account).tint(Ink.accent).preferredColorScheme(.dark).frame(minWidth: 980, minHeight: 600)
                .onAppear { delegate.model = model; snapshotIfAsked() }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in model.refreshAll() }
        }
        .defaultSize(width: 1240, height: 780)
        .windowStyle(.hiddenTitleBar)
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("Add Project…") { model.editing = AppModel.blank }.keyboardShortcut("n")
                Button("Check for Changes") { model.refreshAll() }.keyboardShortcut("r")
            }
        }
    }
    /// Test aid: DEPOT_SNAPSHOT=/path.png draws the window to a picture and quits.
    private func snapshotIfAsked() {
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
        if let m = env["DEPOT_MENU"] { DispatchQueue.main.asyncAfter(deadline: .now() + 1.4) { model.selected?.menu = m == "submit" ? .submit : .revert([m]) } }
        if let w = env["DEPOT_WIDTH"].flatMap(Double.init) { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { NSApp.windows.first { $0.isVisible }?.setContentSize(NSSize(width: w, height: 700)) } }
        if env["DEPOT_ACCOUNT"] != nil { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.account.showing = true } }
        if env["DEPOT_NEW"] != nil { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.editing = AppModel.blank } }
        if env["DEPOT_FORM"] != nil { DispatchQueue.main.asyncAfter(deadline: .now() + 1) { model.editing = model.selected?.project } }
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) {
            guard let w = NSApp.windows.first(where: { $0.isVisible }), let v = (w.attachedSheet ?? w).contentView?.superview,
                  let rep = v.bitmapImageRepForCachingDisplay(in: v.bounds) else { exit(1) }
            v.cacheDisplay(in: v.bounds, to: rep)
            try? rep.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: out))
            exit(0)
        }
    }
}
