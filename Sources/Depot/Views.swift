import DepotCore
import SwiftUI

struct RootView: View {
    @EnvironmentObject var app: AppModel
    @EnvironmentObject var account: DriveAccount
    var body: some View {
        HStack(spacing: 0) {
            sidebar.frame(width: 212).background(Ink.side.ignoresSafeArea())
            Rectangle().fill(Ink.line).frame(width: 1).ignoresSafeArea()
            Group { if let s = app.selected { ProjectView(state: s).id(s.id) } else { welcome } }.frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .background(Ink.bg.ignoresSafeArea()).foregroundStyle(Ink.text).font(.system(size: 13))
        .sheet(isPresented: $account.showing) { AccountSheet().tint(Ink.accent).preferredColorScheme(.dark) }
        .sheet(item: $app.editing) { ProjectForm(project: $0).tint(Ink.accent).preferredColorScheme(.dark) }
        .alert("Project list problem", isPresented: .constant(app.loadError != nil)) {
            Button("Quit") { NSApp.terminate(nil) }
        } message: { Text(app.loadError ?? "") }
    }
    var sidebar: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack {
                Text("Projects").font(.system(size: 12, weight: .medium)).foregroundStyle(Ink.dim)
                Spacer()
                IconButton(title: "Add project", symbol: "plus") { app.editing = AppModel.blank }
            }.padding(.leading, 16).padding(.trailing, 8).padding(.bottom, 4)
            ScrollView { VStack(spacing: 1) { ForEach(app.projects) { SidebarRow(state: $0) } }.padding(.horizontal, 8) }
            Rule()
            AccountRow().padding(.horizontal, 16).padding(.vertical, 12)
        }
    }
    var welcome: some View {
        Note(title: "Add your first project", text: "Choose the folder you work in. Depot lists what changed, and nothing is copied until you press Submit.") {
            Button("Add Project") { app.editing = AppModel.blank }.buttonStyle(FlatButton(main: true))
        }
    }
}

/// A plain message in place of a list.
struct Note<A: View>: View {
    var title: String, text: String
    @ViewBuilder var actions: A
    var body: some View {
        VStack(spacing: 8) {
            Text(title).font(.system(size: 17, weight: .semibold))
            Text(text).foregroundStyle(Ink.dim).multilineTextAlignment(.center).lineSpacing(2).frame(maxWidth: 420)
            HStack(spacing: 8) { actions }.padding(.top, 10)
        }.padding(32).frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct SidebarRow: View {
    @ObservedObject var state: ProjectState
    @EnvironmentObject var app: AppModel
    @State private var confirming = false
    @State private var over = false
    var on: Bool { app.selection == state.id }
    var body: some View {
        Button { app.selection = state.id } label: {
            HStack(spacing: 8) {
                Rectangle().fill(on ? Ink.accent : .clear).frame(width: 3, height: 14)
                Text(state.project.name).fontWeight(on ? .semibold : .regular).lineLimit(1)
                Spacer(minLength: 4)
                if state.problem != nil { Image(systemName: "exclamationmark.triangle").foregroundStyle(Ink.accent).accessibilityLabel("Needs attention") }
                else if state.submitting { ProgressView().controlSize(.mini) }
                else if !state.changes.isEmpty { Text("\(state.changes.count)").monospacedDigit().foregroundStyle(Ink.dim).accessibilityLabel("\(state.changes.count) changes") }
            }.padding(.trailing, 8).frame(height: 30).background(on ? Ink.raised : over ? Ink.panel : .clear, in: RoundedRectangle(cornerRadius: 5)).contentShape(Rectangle())
        }
        .buttonStyle(.plain).onHover { over = $0 }.accessibilityAddTraits(on ? .isSelected : []).help(state.problem ?? state.project.source)
        .contextMenu {
            Button("Show in Finder") { NSWorkspace.shared.open(URL(fileURLWithPath: state.project.source)) }
            Button("Project Settings…") { app.editing = state.project }.disabled(state.submitting)
            Divider()
            Button("Remove from Depot…") { confirming = true }.disabled(state.submitting)
        }
        .confirmationDialog("Remove “\(state.project.name)” from Depot?", isPresented: $confirming) {
            Button("Remove from List") { app.forget(state.id) }
        } message: { Text("Your files stay where they are, on your Mac and in \(state.store). To bring it back, add a project with the same name.") }
    }
}

struct ProjectView: View {
    enum Tab: String { case changes, files, history }
    @ObservedObject var state: ProjectState
    @EnvironmentObject var app: AppModel
    @EnvironmentObject var account: DriveAccount
    @State private var tab = Tab(rawValue: ProcessInfo.processInfo.environment["DEPOT_TAB"] ?? "") ?? .changes
    @State private var picked: String? = ProcessInfo.processInfo.environment["DEPOT_PICK"]

    var body: some View {
        VStack(spacing: 0) {
            header; Rule()
            if let b = state.banner { BannerView(banner: b) { state.banner = nil } }
            Group {
                if let p = state.problem { problem(p) }
                else if !state.scanned { ProgressView("Checking files…") }
                else if state.looksEmpty && !state.submitting && tab != .history { empty }
                else {
                    switch tab {
                    case .changes: ChangesView(state: state, picked: $picked) { tab = .files }
                    case .files: FilesView(state: state, picked: $picked)
                    case .history: HistoryView(state: state)
                    }
                }
            }.frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .sheet(item: $state.menu) { m in
            Group { switch m { case .submit: SubmitMenu(state: state); case .revert(let on): RevertMenu(state: state, ticked: on) } }.tint(Ink.accent).preferredColorScheme(.dark)
        }
        .confirmationDialog("Remove \(fileCount(state.removing.count)) from your workspace?", isPresented: Binding(get: { !state.removing.isEmpty }, set: { if !$0 { state.removing = [] } })) {
            let paths = state.removing
            Button("Remove from This Mac") { state.keepOnlyStored(paths) }
        } message: { Text("The files stay in \(state.store). Depot checks each copy there first, then moves your Mac’s copy to the Trash.") }
    }
    var header: some View {
        HStack(spacing: 4) {
            VStack(alignment: .leading, spacing: 1) {
                Text(state.project.name).font(.system(size: 16, weight: .semibold)).lineLimit(1).accessibilityAddTraits(.isHeader)
                Text((state.project.source as NSString).abbreviatingWithTildeInPath).font(.system(size: 11)).foregroundStyle(Ink.dim).lineLimit(1).truncationMode(.middle).textSelection(.enabled)
            }
            Spacer(minLength: 20)
            tabButton("Changes", .changes, state.changes.count); tabButton("Files", .files); tabButton("History", .history)
            Rectangle().fill(Ink.line).frame(width: 1, height: 20).padding(.horizontal, 8)
            IconButton(title: "Show in Finder", symbol: "folder") { NSWorkspace.shared.open(URL(fileURLWithPath: state.project.source)) }
            IconButton(title: "Check for changes now", symbol: "arrow.clockwise") { state.checkNow() }.disabled(state.scanning || state.submitting)
            IconButton(title: "Project settings", symbol: "gearshape") { app.editing = state.project }.disabled(state.submitting)
        }.padding(.leading, 20).padding(.trailing, 12).padding(.bottom, 12)
    }
    func tabButton(_ title: String, _ t: Tab, _ n: Int = 0) -> some View {
        Button { tab = t } label: {
            HStack(spacing: 6) {
                Text(title).fontWeight(tab == t ? .semibold : .regular).foregroundStyle(tab == t ? Ink.text : Ink.dim)
                if n > 0 { Text("\(n)").font(.system(size: 11, weight: .semibold)).monospacedDigit().foregroundStyle(tab == t ? Ink.accent : Ink.dim) }
            }.padding(.horizontal, 12).frame(height: 28).background(tab == t ? Ink.raised : .clear, in: RoundedRectangle(cornerRadius: 5)).contentShape(Rectangle())
        }.buttonStyle(.plain).accessibilityAddTraits(tab == t ? .isSelected : [])
    }
    func problem(_ p: String) -> some View {
        Note(title: state.canRemakeFolder ? "The project folder is gone" : "Can’t check this project",
             text: state.canRemakeFolder ? "Nothing has changed in \(state.store). Depot can make the folder again so you can get your files back." : p) {
            if state.canRemakeFolder { Button("Make the Folder Again") { state.remakeFolder() }.buttonStyle(FlatButton(main: true)) }
            else if state.project.isDrive && account.status != .connected { Button("Connect Google Drive") { account.showing = true }.buttonStyle(FlatButton(main: true)) }
            Button("Try Again") { state.checkNow() }.buttonStyle(FlatButton())
            Button("Project Settings") { app.editing = state.project }.buttonStyle(FlatButton())
        }
    }
    var empty: some View {
        let rows = state.changeRows.filter { $0.state == .missing }, paths = rows.map(\.path)
        return VStack(spacing: 8) {
            Text(rows.count == 1 ? "This project’s file isn’t on your Mac" : "None of this project’s \(rows.count) files are on your Mac").font(.system(size: 17, weight: .semibold))
            Text("They’re safe in \(state.store), \(bytes(rows.reduce(0) { $0 + $1.size })) in total. What would you like to do?").foregroundStyle(Ink.dim)
            VStack(spacing: 0) {
                OptionRow(title: "Get Latest", text: "Download the files into your project folder.", symbol: "arrow.down", main: true) { state.get(paths) }
                Rule()
                OptionRow(title: "Remove from Workspace", text: "Keep them in \(state.store) only. Nothing there changes, and you can get them back anytime.", symbol: "rectangle.badge.minus") { state.removeFromWorkspace(rows) }
                Rule()
                OptionRow(title: "Mark for Delete", text: "List them as deleted. Your next submit deletes them from \(state.store) too. You can bring them back for 30 days.", symbol: "trash") { state.mark(paths); state.missingIsFine = true }
            }.background(Ink.panel).clipShape(RoundedRectangle(cornerRadius: 6)).overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(Ink.line)).frame(width: 480).padding(.top, 14)
            Button("Choose file by file") { state.missingIsFine = true }.buttonStyle(.plain).foregroundStyle(Ink.dim).padding(.top, 8)
        }.padding(32).frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct OptionRow: View {
    var title: String, text: String, symbol: String, main = false, act: () -> Void
    @State private var over = false
    var body: some View {
        Button(action: act) {
            HStack(spacing: 14) {
                Image(systemName: symbol).font(.system(size: 14, weight: .medium)).foregroundStyle(main ? Ink.accent : Ink.dim).frame(width: 20)
                VStack(alignment: .leading, spacing: 2) { Text(title).fontWeight(.semibold); Text(text).font(.system(size: 12)).foregroundStyle(Ink.dim).multilineTextAlignment(.leading) }
                Spacer(minLength: 8)
                Image(systemName: "chevron.right").font(.system(size: 10, weight: .bold)).foregroundStyle(Ink.dim)
            }.padding(.horizontal, 16).padding(.vertical, 12).background(over ? Ink.raised : .clear).contentShape(Rectangle())
        }.buttonStyle(.plain).onHover { over = $0 }
    }
}

struct BannerView: View {
    var banner: ProjectState.Banner
    var close: () -> Void
    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            if banner.busy { ProgressView().controlSize(.mini) } else {
                Image(systemName: banner.isError ? "exclamationmark.triangle.fill" : "checkmark").foregroundStyle(banner.isError ? ChangeKind.deleted.color : ChangeKind.added.color)
            }
            VStack(alignment: .leading, spacing: 3) {
                Text(banner.text)
                ForEach(banner.detail.prefix(4), id: \.self) { Text($0).font(.system(size: 12)).foregroundStyle(Ink.dim) }
                if banner.detail.count > 4 { Text("and \(banner.detail.count - 4) more").font(.system(size: 12)).foregroundStyle(Ink.dim) }
            }.textSelection(.enabled)
            Spacer()
            Button(action: close) { Image(systemName: "xmark").font(.system(size: 11)).foregroundStyle(Ink.dim).padding(4).contentShape(Rectangle()) }.buttonStyle(.plain).accessibilityLabel("Dismiss")
        }.padding(.horizontal, 20).padding(.vertical, 9).background(Ink.panel)
        Rule()
    }
}

// MARK: File table

struct FileRow: Identifiable, Equatable {
    /// missing: gone from the Mac but not marked. behind: an earlier version than the one in Drive. away: removed from the workspace.
    enum State: Int { case added, updated, behind, marked, missing, away, same }
    var path: String, size: Int64, date: Date?, state: State, here: Bool
    var id: String { path }
    var name: String { (path as NSString).lastPathComponent }
    var folder: String { (path as NSString).deletingLastPathComponent }
    var submitted: Bool { state != .added }
    var canGet: Bool { state == .behind || state == .missing || state == .away }
    var canRevert: Bool { state == .updated || state == .behind || state == .missing || state == .marked }
    var canRemove: Bool { state == .same || state == .missing }
    var canMark: Bool { submitted && state != .marked && state != .missing }
}

/// The lines that join a folder to what is inside it.
struct Guides: View {
    var guides: [TreeGuide]
    var body: some View {
        if !guides.isEmpty {
            Path { p in
                for (i, g) in guides.enumerated() where g != .gap {
                    let x = CGFloat(i) * 20 + 6.5
                    p.move(to: CGPoint(x: x, y: 0)); p.addLine(to: CGPoint(x: x, y: g == .end ? 15.5 : 30))
                    if g != .pass { p.move(to: CGPoint(x: x, y: 15.5)); p.addLine(to: CGPoint(x: x + 10.5, y: 15.5)) }
                }
            }.stroke(Ink.guide, lineWidth: 1).frame(width: CGFloat(guides.count) * 20, height: 30).accessibilityHidden(true)
        }
    }
}
struct FolderLabel: View {
    var name: String, count: Int, open: Bool, toggle: () -> Void
    var body: some View {
        Button(action: toggle) {
            HStack(spacing: 7) {
                Image(systemName: "chevron.right").font(.system(size: 9, weight: .bold)).foregroundStyle(Ink.dim).rotationEffect(.degrees(open ? 90 : 0)).frame(width: 12)
                Image(systemName: "folder").font(.system(size: 11)).foregroundStyle(Ink.dim).frame(width: 14)
                Text(name).font(.system(size: 12, weight: .semibold)).lineLimit(1).truncationMode(.middle)
                Text("\(count)").font(.system(size: 11)).monospacedDigit().foregroundStyle(Ink.dim)
                Spacer(minLength: 0)
            }.frame(height: 30).contentShape(Rectangle())
        }.buttonStyle(.plain).accessibilityLabel("\(name), \(fileCount(count))").accessibilityValue(open ? "Open" : "Closed")
    }
}

struct FileTable: View {
    enum Sort { case name, date, size, status }
    var rows: [FileRow]
    var project: ProjectState
    @Binding var ticked: Set<String>
    @Binding var picked: String?
    var locked: Bool
    var ticks = true
    @State private var sort = Sort.name
    @State private var up = true
    /// In a narrow window names matter more than dates, which the side panel shows too.
    @State private var roomy = true
    @State private var shut: Set<String> = []
    @FocusState private var focused: Bool

    func before(_ a: FileRow, _ b: FileRow) -> Bool {
        let (x, y) = up ? (a, b) : (b, a), byName = x.name.localizedStandardCompare(y.name) == .orderedAscending
        switch sort {
        case .name: return byName
        case .date: return x.date == y.date ? byName : (x.date ?? .distantPast) < (y.date ?? .distantPast)
        case .size: return x.size == y.size ? byName : x.size < y.size
        case .status: return x.state == y.state ? byName : x.state.rawValue < y.state.rawValue
        }
    }
    var body: some View {
        let tree = fileTree(rows, root: project.project.name, shut: shut, path: \.path, before: before), order = tree.compactMap { if case .file(let f) = $0.kind { f } else { nil } }
        VStack(spacing: 0) {
            HStack(spacing: 0) {
                tick("Tick every file shown", rows.map(\.path))
                head("Name", .name, nil); if roomy { head("Modified", .date, 108) }; head("Size", .size, 70, .trailing); head("Status", .status, 134).padding(.leading, 24)
            }.padding(.horizontal, 15).frame(height: 28).background(Ink.panel)
            Rule()
            ScrollViewReader { proxy in
                ScrollView {
                    LazyVStack(spacing: 0) {
                        ForEach(tree) { t in
                            switch t.kind {
                            case .folder(let name, let files, let open): folder(t.id, name, files, open, t.guides)
                            case .file(let f): row(f, t.guides)
                            }
                        }
                    }.padding(.bottom, 12)
                }
                .focusable().focusEffectDisabled().focused($focused)
                .onKeyPress(.downArrow) { move(1, order, proxy) }.onKeyPress(.upArrow) { move(-1, order, proxy) }
                .onKeyPress(.space) { if let picked, !locked, ticks { ticked.formSymmetricDifference([picked]) }; return .handled }
            }
        }.background(GeometryReader { g in Color.clear.onAppear { roomy = g.size.width >= 640 }.onChange(of: g.size.width) { _, w in roomy = w >= 640 } })
    }
    func move(_ d: Int, _ order: [FileRow], _ proxy: ScrollViewProxy) -> KeyPress.Result {
        let i = order.firstIndex { $0.path == picked }.map { $0 + d } ?? 0
        if order.indices.contains(i) { picked = order[i].path; proxy.scrollTo(order[i].path) }
        return .handled
    }
    func tick(_ label: String, _ paths: [String]) -> some View {
        let n = paths.filter(ticked.contains).count
        return Group { if ticks { Toggle(label, isOn: Binding(get: { n == paths.count && n > 0 }, set: { _ in if n == paths.count { ticked.subtract(paths) } else { ticked.formUnion(paths) } }))
            .toggleStyle(Tick(mixed: n > 0 && n < paths.count)).disabled(locked).help(label).padding(.trailing, 5) } }
    }
    func head(_ title: String, _ s: Sort, _ width: CGFloat?, _ a: Alignment = .leading) -> some View {
        Button { if sort == s { up.toggle() } else { sort = s; up = s == .name || s == .status } } label: {
            HStack(spacing: 4) {
                Text(title)
                if sort == s { Image(systemName: up ? "chevron.up" : "chevron.down").font(.system(size: 8, weight: .bold)) }
            }.font(.system(size: 11, weight: .medium)).foregroundStyle(sort == s ? Ink.text : Ink.dim)
                .frame(width: width, alignment: a).frame(maxWidth: width == nil ? .infinity : nil, maxHeight: .infinity, alignment: a).contentShape(Rectangle())
        }.buttonStyle(.plain).help("Sort by \(title.lowercased())")
    }
    func folder(_ id: String, _ name: String, _ files: [FileRow], _ open: Bool, _ guides: [TreeGuide]) -> some View {
        HStack(spacing: 0) {
            tick("Tick everything in this folder", files.map(\.path))
            Guides(guides: guides)
            FolderLabel(name: name, count: files.count, open: open) { if open { shut.insert(id) } else { shut.remove(id) } }
        }.padding(.horizontal, 15)
        .contextMenu { WorkspaceMenu(state: project, rows: id == "/" ? project.allRows : project.allRows.filter { $0.path.hasPrefix(id) }, count: true).disabled(locked) }
    }
    func row(_ r: FileRow, _ guides: [TreeGuide]) -> some View {
        let here = r.here, url = project.url(r.path)
        return HStack(spacing: 0) {
            tick("Include \(r.name)", [r.path])
            Guides(guides: guides)
            Button { picked = r.path; focused = true } label: {
                HStack(spacing: 0) {
                    Preview(name: r.name, file: here ? url : nil, saved: project.picture(r.path), size: CGSize(width: 32, height: 20), stamp: "\(r.size)\(r.date?.timeIntervalSince1970 ?? 0)")
                        .opacity(here ? 1 : 0.5).padding(.trailing, 10)
                    Text(r.name).lineLimit(1).truncationMode(.middle).strikethrough(r.state == .marked || r.state == .missing).foregroundStyle(here ? Ink.text : Ink.dim)
                    Spacer(minLength: 12)
                    if roomy { Text(r.date.map(day) ?? "").foregroundStyle(Ink.dim).frame(width: 108, alignment: .leading) }
                    Text(bytes(r.size)).monospacedDigit().foregroundStyle(Ink.dim).frame(width: 70, alignment: .trailing)
                    StatusMark(state: r.state, store: project.store, quiet: true).frame(width: 134, alignment: .leading).padding(.leading, 24)
                }.font(.system(size: 12.5)).frame(height: 30).contentShape(Rectangle())
            }.buttonStyle(.plain)
        }
        .padding(.horizontal, 15).background(picked == r.path ? Ink.raised : .clear)
        .contextMenu {
            if here {
                Button("Open") { NSWorkspace.shared.open(url) }
                Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([url]) }
                Divider()
            }
            WorkspaceMenu(state: project, rows: [r]).disabled(locked)
        }
    }
}

struct StatusMark: View {
    var state: FileRow.State, store = "Drive"
    /// In the list, files with nothing to do only get a tick.
    var quiet = false
    static let red = ChangeKind.deleted.color
    init(state: FileRow.State, store: String = "Drive", quiet: Bool = false) { self.state = state; self.store = store; self.quiet = quiet }
    var body: some View {
        switch state {
        case .added: mark(.added)
        case .updated: mark(.updated)
        case .behind: mark("arrow.down", "Older version", Ink.accent)
        case .missing, .marked: mark("trash", "Marked for delete", Self.red)
        case .same: if quiet { Image(systemName: "checkmark").font(.system(size: 9, weight: .bold)).frame(width: 13).foregroundStyle(Ink.dim).help("Submitted, up to date").accessibilityLabel("Submitted, up to date") } else { mark("checkmark", "Up to date", Ink.dim) }
        case .away: mark(store == "Drive" ? "cloud" : "archivebox", "In \(store == "Drive" ? "Drive" : "store") only", Ink.dim)
        }
    }
    func mark(_ k: ChangeKind) -> some View { mark(k.symbol, k.title, k.color) }
    func mark(_ s: String, _ t: String, _ c: Color) -> some View {
        HStack(spacing: 6) { Image(systemName: s).font(.system(size: 9, weight: .bold)).frame(width: 13); Text(t) }.foregroundStyle(c)
    }
}

// MARK: What can be done with files

/// The right-click menu, for a file or a whole folder.
struct WorkspaceMenu: View {
    @ObservedObject var state: ProjectState
    var rows: [FileRow], count = false
    func title(_ verb: String, _ r: [FileRow], _ rest: String = "") -> String { count && !r.isEmpty ? "\(verb) \(fileCount(r.count))\(rest)" : verb + rest }
    var body: some View {
        let get = rows.filter(\.canGet), back = rows.filter(\.canRevert), drop = rows.filter(\.canRemove), del = rows.filter(\.canMark)
        Button(get.isEmpty && rows.contains(where: \.submitted) ? "Up to Date" : count && !get.isEmpty ? "Get Latest of \(fileCount(get.count))" : "Get Latest") { state.get(get.map(\.path)) }.disabled(get.isEmpty)
        Button(title("Revert", back, "…")) { state.menu = .revert(Set(back.map(\.path))) }.disabled(back.isEmpty)
        Button(title("Mark", del, " for Delete")) { state.mark(del.map(\.path)) }.disabled(del.isEmpty)
        Divider()
        Button(title("Remove", drop, " from Workspace")) { state.removeFromWorkspace(drop) }.disabled(drop.isEmpty)
    }
}
struct WorkspaceButtons: View {
    @ObservedObject var state: ProjectState
    var rows: [FileRow]
    var body: some View {
        let get = rows.filter(\.canGet), back = rows.filter(\.canRevert), del = rows.filter(\.canMark)
        let current = get.isEmpty && !rows.isEmpty && rows.allSatisfy { $0.here && $0.submitted }
        HStack(spacing: 8) {
            Button { state.get(get.map(\.path)) } label: { if current { Label("Up to Date", systemImage: "checkmark") } else { Text("Get Latest") } }
                .buttonStyle(FlatButton(main: !get.isEmpty)).disabled(get.isEmpty).help(current ? "Your Mac already has the latest version" : "Download the latest version from \(state.store)")
            Button("Revert…") { state.menu = .revert(Set(back.map(\.path))) }.buttonStyle(FlatButton()).disabled(back.isEmpty).help("Undo your changes and go back to the last submitted version")
            Button("Mark for Delete") { state.mark(del.map(\.path)) }.buttonStyle(FlatButton()).disabled(del.isEmpty).help("Delete from this Mac and \(state.store) when you submit")
        }.disabled(state.submitting)
    }
}

// MARK: Submit and Revert menus

/// "2 updated, 1 deleted"
func tally(_ rows: [FileRow]) -> String {
    let n = { (s: [FileRow.State]) in rows.filter { s.contains($0.state) }.count }
    return [(n([.added]), "added"), (n([.updated, .behind]), "updated"), (n([.missing, .marked]), "deleted")].filter { $0.0 > 0 }.map { "\($0.0) \($0.1)" }.joined(separator: ", ")
}

struct SubmitMenu: View {
    @ObservedObject var state: ProjectState
    @Environment(\.dismiss) private var dismiss
    @State private var picked: String?
    var body: some View {
        let rows = state.changeRows, all = Set(rows.map(\.path)), on = rows.filter { !state.excluded.contains($0.path) }
        VStack(alignment: .leading, spacing: 0) {
            VStack(alignment: .leading, spacing: 10) {
                Text("Submit to \(state.store)").font(.system(size: 16, weight: .semibold))
                TextField("What did you change?", text: $state.note, axis: .vertical).textFieldStyle(.plain).lineLimit(2...4)
                    .padding(.horizontal, 10).padding(.vertical, 8).background(Ink.field, in: RoundedRectangle(cornerRadius: 5))
                    .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(Ink.edge)).accessibilityLabel("Note for this submit")
            }.padding(20)
            Rule()
            FileTable(rows: rows, project: state, ticked: Binding(get: { all.subtracting(state.excluded) }, set: { state.excluded = all.subtracting($0) }), picked: $picked, locked: false)
            Rule()
            HStack(spacing: 8) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(on.isEmpty ? "Nothing ticked" : tally(on) + ", " + bytes(on.filter { $0.state != .missing && $0.state != .marked }.reduce(0) { $0 + $1.size }))
                    Text(on.contains { $0.state == .missing || $0.state == .marked } ? "You can bring deleted files back for 30 days. After that, all their versions are gone." : "Files you untick stay in Changes.").font(.system(size: 11)).foregroundStyle(Ink.dim)
                }
                Spacer(minLength: 8)
                Button("Cancel") { dismiss() }.buttonStyle(FlatButton()).keyboardShortcut(.cancelAction)
                Button(on.isEmpty ? "Submit" : "Submit \(fileCount(on.count))") { dismiss(); state.submit() }.buttonStyle(FlatButton(main: true)).keyboardShortcut(.return, modifiers: .command).disabled(on.isEmpty)
            }.padding(.horizontal, 20).padding(.vertical, 14)
        }.frame(width: 780, height: 690).background(Ink.bg).foregroundStyle(Ink.text).font(.system(size: 13))
    }
}

struct RevertMenu: View {
    @ObservedObject var state: ProjectState
    @State var ticked: Set<String>
    @Environment(\.dismiss) private var dismiss
    @State private var picked: String?
    @State private var confirming = false
    var body: some View {
        let rows = state.changeRows.filter(\.canRevert), on = rows.filter { ticked.contains($0.path) }
        let edits = on.filter { $0.state == .updated }.count, added = state.changeRows.count - rows.count
        VStack(alignment: .leading, spacing: 0) {
            VStack(alignment: .leading, spacing: 4) {
                Text("Revert").font(.system(size: 16, weight: .semibold))
                Text("Tick the files to put back to the last version you submitted.").foregroundStyle(Ink.dim)
            }.padding(20)
            Rule()
            FileTable(rows: rows, project: state, ticked: $ticked, picked: $picked, locked: false)
            Rule()
            HStack(spacing: 8) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(on.isEmpty ? "Nothing ticked" : tally(on))
                    if added > 0 { Text("\(fileCount(added)) not listed: never submitted, so there’s nothing to go back to.").font(.system(size: 11)).foregroundStyle(Ink.dim) }
                }
                Spacer(minLength: 8)
                Button("Cancel") { dismiss() }.buttonStyle(FlatButton()).keyboardShortcut(.cancelAction)
                Button(on.isEmpty ? "Revert" : "Revert \(fileCount(on.count))") { confirming = true }.buttonStyle(FlatButton(main: true)).disabled(on.isEmpty)
            }.padding(.horizontal, 20).padding(.vertical, 14)
        }.frame(width: 780, height: 690).background(Ink.bg).foregroundStyle(Ink.text).font(.system(size: 13))
        .confirmationDialog(on.count == 1 ? "Revert “\(on[0].name)”?" : "Revert \(fileCount(on.count))?", isPresented: $confirming) {
            Button("Revert", role: .destructive) { dismiss(); state.revert(on.map(\.path)) }
        } message: {
            Text((edits > 0 ? "Your edits since the last submit will be replaced by the version in \(state.store). The edited \(edits == 1 ? "file goes" : "files go") to the Trash. Close \(edits == 1 ? "it" : "them") in other apps first." : "The version in \(state.store) will be put back on your Mac."))
        }
    }
}

// MARK: Inspector

struct Inspector: View {
    @ObservedObject var state: ProjectState
    var row: FileRow?
    /// Shows the workspace actions when the screen has none of its own for this file.
    var actions = false
    var body: some View {
        HStack(spacing: 0) {
            Rectangle().fill(Ink.line).frame(width: 1)
            Group {
                ScrollView { if let row { details(row) } else { summary } }.scrollIndicators(.never)
            }.frame(width: 300).frame(maxHeight: .infinity, alignment: .top).background(Ink.panel)
        }
    }
    /// What the project looks like as a whole, until a file is picked.
    var summary: some View {
        let rows = state.allRows, sum = { (r: [FileRow]) in r.reduce(Int64(0)) { $0 + $1.size } }
        let mac = sum(rows.filter(\.here)), away = rows.filter { $0.state == .away }, total = max(sum(rows), 1)
        let older = state.manifest.files.values.filter { $0.trashed == nil }.flatMap(\.older).reduce(Int64(0)) { $0 + $1.size }
        return VStack(alignment: .leading, spacing: 14) {
            VStack(alignment: .leading, spacing: 3) {
                Text(bytes(sum(rows))).font(.system(size: 22, weight: .semibold)).monospacedDigit()
                Text("in \(fileCount(rows.count))").foregroundStyle(Ink.dim)
            }
            GeometryReader { g in
                HStack(spacing: 2) {
                    Rectangle().fill(Ink.accent).frame(width: g.size.width * CGFloat(mac) / CGFloat(total))
                    Rectangle().fill(Ink.edge)
                }
            }.frame(height: 6).clipShape(RoundedRectangle(cornerRadius: 3)).accessibilityHidden(true)
            VStack(spacing: 7) {
                amount("On this Mac", bytes(mac), Ink.accent)
                amount("In \(state.store) only", away.isEmpty ? "None" : "\(bytes(sum(away))), \(fileCount(away.count))", Ink.edge)
                amount("Older versions", older == 0 ? "None" : bytes(older))
            }
            Rule()
            VStack(alignment: .leading, spacing: 3) {
                Text("Last submit").font(.system(size: 12, weight: .semibold))
                if let s = state.manifest.submits.last {
                    if !s.note.isEmpty { Text(s.note) }
                    Text("\(day(s.date)), \(fileCount(s.files.count))").font(.system(size: 12)).foregroundStyle(Ink.dim)
                } else { Text("Nothing submitted yet").foregroundStyle(Ink.dim) }
            }
            let gone = state.manifest.files.filter { state.canBringBack($0.key) }.sorted { ($0.value.trashed ?? .distantPast, $1.key) > ($1.value.trashed ?? .distantPast, $0.key) }
            if !gone.isEmpty {
                Rule()
                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Text("Deleted").font(.system(size: 12, weight: .semibold))
                        Spacer()
                        if gone.count > 1 { Button("Bring Back All") { state.bringBack(gone.map(\.key)) }.buttonStyle(.plain).foregroundStyle(Ink.accent) }
                    }
                    ForEach(gone.prefix(6), id: \.key) { path, rec in
                        HStack(spacing: 10) {
                            VStack(alignment: .leading, spacing: 1) {
                                Text((path as NSString).lastPathComponent).lineLimit(1).truncationMode(.middle).help(path)
                                Text(rec.daysLeft() == 1 ? "1 day left" : "\(rec.daysLeft()) days left").font(.system(size: 11)).foregroundStyle(Ink.dim)
                            }
                            Spacer(minLength: 0)
                            Button("Bring Back") { state.bringBack([path]) }.buttonStyle(.plain).foregroundStyle(Ink.accent)
                        }
                    }
                    if gone.count > 6 { Text("\(gone.count - 6) more in History").foregroundStyle(Ink.dim) }
                }.font(.system(size: 12)).disabled(state.submitting)
            }
        }.padding(16).frame(maxWidth: .infinity, alignment: .leading)
    }
    func amount(_ a: String, _ b: String, _ c: Color? = nil) -> some View {
        HStack(spacing: 8) {
            RoundedRectangle(cornerRadius: 2).fill(c ?? .clear).frame(width: 8, height: 8)
            Text(a).foregroundStyle(Ink.dim); Spacer(); Text(b).monospacedDigit()
        }.font(.system(size: 12))
    }
    /// The submitted picture above the one on the Mac, when both exist.
    func compare(_ r: FileRow, _ old: URL, _ rev: Int) -> some View {
        VStack(spacing: 0) {
            caption("In \(state.store), v\(rev)")
            Preview(name: r.name, file: nil, saved: old, size: CGSize(width: 300, height: 169)).id(old)
            caption(r.state == .behind ? "On this Mac, older" : "On this Mac, not submitted")
            Preview(name: r.name, file: state.url(r.path), saved: nil, size: CGSize(width: 300, height: 169), stamp: "\(r.size)\(r.date?.timeIntervalSince1970 ?? 0)").id(r.path)
        }
    }
    func caption(_ t: String) -> some View {
        Text(t).font(.system(size: 11, weight: .medium)).foregroundStyle(Ink.dim).padding(.horizontal, 16).frame(maxWidth: .infinity, alignment: .leading).frame(height: 26)
    }
    func details(_ r: FileRow) -> some View {
        let rec = state.manifest.files[r.path], here = r.here
        let old = state.picture(r.path).flatMap { FileManager.default.fileExists(atPath: $0.path) ? $0 : nil }
        return VStack(alignment: .leading, spacing: 0) {
            if let old, let rec, r.state == .updated || r.state == .behind { compare(r, old, rec.rev) }
            else { Preview(name: r.name, file: here ? state.url(r.path) : nil, saved: state.picture(r.path), size: CGSize(width: 300, height: 190), stamp: "\(r.size)\(r.date?.timeIntervalSince1970 ?? 0)").id(r.path) }
            Rule()
            VStack(alignment: .leading, spacing: 14) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(r.name).font(.system(size: 14, weight: .semibold)).fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                    StatusMark(state: r.state, store: state.store)
                }
                VStack(spacing: 6) {
                    fact("Folder", r.folder.isEmpty ? state.project.name : r.folder)
                    fact("Size", bytes(r.size))
                    if let d = r.date { fact("Modified", d.formatted(date: .abbreviated, time: .shortened)) }
                }
                if actions && r.canRevert { Button("Revert…") { state.menu = .revert([r.path]) }.buttonStyle(FlatButton(wide: true)).disabled(state.submitting) }
            }.padding(16)
            if let rec {
                Rule()
                Text("Versions").font(.system(size: 12, weight: .semibold)).padding(.horizontal, 16).padding(.top, 14).padding(.bottom, 4)
                if !rec.deleted { version(r.path, rec.rev, rec.date, rec.size, latest: true, here: r.state == .same) }
                ForEach(rec.older.reversed(), id: \.rev) { version(r.path, $0.rev, $0.date, $0.size, latest: false, here: false) }
                Spacer().frame(height: 16)
            }
        }
    }
    func fact(_ a: String, _ b: String) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(a).foregroundStyle(Ink.dim).frame(width: 68, alignment: .leading)
            Text(b).textSelection(.enabled).fixedSize(horizontal: false, vertical: true); Spacer(minLength: 0)
        }.font(.system(size: 12))
    }
    func version(_ path: String, _ rev: Int, _ date: Date, _ size: Int64, latest: Bool, here: Bool) -> some View {
        HStack(spacing: 10) {
            Text("v\(rev)").monospacedDigit().fontWeight(.medium).frame(width: 30, alignment: .leading)
            VStack(alignment: .leading, spacing: 1) { Text(day(date)); Text(latest ? "\(bytes(size)), latest" : bytes(size)).foregroundStyle(Ink.dim) }
            Spacer()
            if here { Text("On this Mac").foregroundStyle(Ink.dim) }
            else {
                Button("Restore") { state.restore(path, rev: rev) }.buttonStyle(.plain).foregroundStyle(Ink.accent).disabled(!state.canRestore(path, rev) || state.submitting || state.banner?.busy == true)
                    .help("Puts this version in your project folder. Nothing there is replaced.")
            }
        }.font(.system(size: 12)).padding(.horizontal, 16).padding(.vertical, 6)
    }
}

extension ProjectState {
    func url(_ path: String) -> URL { URL(fileURLWithPath: project.source).appendingPathComponent(path) }
    func picture(_ path: String) -> URL? { manifest.files[path].map { Pictures.saved(pictures, path, $0.rev) } }
    var changeRows: [FileRow] { changes.map { c in
        FileRow(path: c.path, size: c.size, date: c.modified, state: c.kind == .added ? .added : c.kind == .updated ? (c.behind ? .behind : .updated) : c.marked ? .marked : .missing, here: c.here) } }
    var allRows: [FileRow] {
        let c = changeRows, seen = Set(c.map(\.path))
        return c + manifest.files.filter { !$0.value.deleted && !seen.contains($0.key) }.map {
            FileRow(path: $0.key, size: $0.value.size, date: Date(timeIntervalSince1970: Double($0.value.mtime) / 1e9), state: awayPaths.contains($0.key) ? .away : .same, here: !awayPaths.contains($0.key))
        }
    }
}

/// The strip along the bottom: progress while something runs, otherwise the screen's actions.
struct ActionBar<C: View>: View {
    @ObservedObject var state: ProjectState
    @ViewBuilder var content: C
    var body: some View {
        Rule()
        Group {
            if state.submitting {
                let p = state.progress
                VStack(spacing: 8) {
                    ProgressView(value: Double(p?.doneBytes ?? 0), total: Double(max(p?.totalBytes ?? 1, 1))).tint(Ink.accent)
                    HStack {
                        Text(p.map { "\(state.verb) \(($0.path as NSString).lastPathComponent)" } ?? "\(state.verb)…").lineLimit(1).truncationMode(.middle)
                        Spacer()
                        if let p { Text("\(bytes(p.doneBytes)) of \(bytes(p.totalBytes))").monospacedDigit().foregroundStyle(Ink.dim) }
                        Button("Stop") { state.cancel() }.buttonStyle(FlatButton())
                    }
                }
            } else { content }
        }.padding(.horizontal, 20).padding(.vertical, 12).background(Ink.panel)
    }
}

// MARK: Changes

struct ChangesView: View {
    @ObservedObject var state: ProjectState
    @Binding var picked: String?
    var files: () -> Void
    @EnvironmentObject var account: DriveAccount
    var needsSignIn: Bool { state.project.isDrive && account.status != .connected }

    var body: some View {
        if state.changes.isEmpty {
            if let s = state.manifest.submits.last {
                Note(title: "Nothing to submit", text: "Your last submit was \(day(s.date))" + (s.note.isEmpty ? "." : ": \(s.note)")) { Button("See All Files", action: files).buttonStyle(FlatButton()) }
            } else { Note(title: "No files yet", text: "Save something in your project folder and it will show up here.") { EmptyView() } }
        } else {
            let rows = state.changeRows
            VStack(spacing: 0) {
                HStack(spacing: 0) {
                    FileTable(rows: rows, project: state, ticked: .constant([]), picked: $picked, locked: state.submitting, ticks: false)
                    Inspector(state: state, row: rows.first { $0.path == picked } ?? rows.first { Pictures.isImage($0.path) && $0.here } ?? rows.first, actions: true)
                }
                ActionBar(state: state) {
                    HStack(spacing: 8) {
                        Text(tally(rows)).foregroundStyle(Ink.dim)
                        Spacer(minLength: 8)
                        Button("Revert…") { state.menu = .revert([]) }.buttonStyle(FlatButton()).disabled(!rows.contains(where: \.canRevert)).help("Choose files to put back to the last submitted version")
                        if needsSignIn { Button(account.status == .expired ? "Sign In Again" : "Connect Google Drive") { account.showing = true }.buttonStyle(FlatButton(main: true)) }
                        else { Button("Submit…") { state.menu = .submit }.buttonStyle(FlatButton(main: true)).keyboardShortcut(.return, modifiers: .command).help("Choose files to submit (⌘↩)") }
                    }
                }
            }
        }
    }
}

// MARK: Files

struct FilesView: View {
    @ObservedObject var state: ProjectState
    @Binding var picked: String?
    @State private var ticked: Set<String> = []
    var body: some View {
        let rows = state.allRows
        if rows.isEmpty { Note(title: "No files yet", text: "Save something in your project folder and it will show up here.") { EmptyView() } }
        else {
            // The buttons act on the ticked files, or on the picked one when nothing is ticked.
            let marked = rows.filter { ticked.contains($0.path) }, one = rows.first { $0.path == picked }
            let on = marked.isEmpty ? one.map { [$0] } ?? [] : marked
            VStack(spacing: 0) {
                HStack(spacing: 0) {
                    FileTable(rows: rows, project: state, ticked: $ticked, picked: $picked, locked: state.submitting)
                    Inspector(state: state, row: one)
                }
                ActionBar(state: state) {
                    HStack(spacing: 8) {
                        Text(on.isEmpty ? "Tick files or a folder" : marked.isEmpty ? on[0].name : "\(fileCount(on.count)) ticked, \(bytes(on.reduce(0) { $0 + $1.size }))").foregroundStyle(Ink.dim).lineLimit(1).truncationMode(.middle)
                        Spacer(minLength: 8)
                        WorkspaceButtons(state: state, rows: on)
                    }
                }
            }
        }
    }
}

// MARK: History

struct HistoryView: View {
    @ObservedObject var state: ProjectState
    @State private var number: Int?
    @State private var shut: Set<String> = []
    @State private var path: String? = ProcessInfo.processInfo.environment["DEPOT_PICK"]
    var body: some View {
        if let s = state.manifest.submits.last(where: { $0.number == number }) ?? state.manifest.submits.last {
            let f = s.files.first { $0.path == path } ?? s.files.first { $0.kind != .deleted && Pictures.isImage($0.path) } ?? s.files.first
            HStack(spacing: 0) {
                ScrollView {
                    LazyVStack(spacing: 0) { ForEach(state.manifest.submits.reversed()) { submit($0, on: $0.number == s.number); Rule() } }
                }.frame(width: 300)
                Rectangle().fill(Ink.line).frame(width: 1)
                VStack(alignment: .leading, spacing: 0) {
                    let gone = s.files.filter { $0.kind == .deleted && state.canBringBack($0.path) }.map(\.path)
                    HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(s.note.isEmpty ? "No note" : s.note).font(.system(size: 15, weight: .semibold)).foregroundStyle(s.note.isEmpty ? Ink.dim : Ink.text).textSelection(.enabled)
                        Text("Submit \(s.number), \(s.date.formatted(date: .long, time: .shortened))").font(.system(size: 12)).foregroundStyle(Ink.dim)
                    }
                    Spacer(minLength: 12)
                    if gone.count > 1 { Button("Bring Back \(fileCount(gone.count))") { state.bringBack(gone) }.buttonStyle(FlatButton()).disabled(state.submitting) }
                    }.padding(.horizontal, 20).padding(.vertical, 14)
                    Rule()
                    ScrollView { LazyVStack(spacing: 0) { ForEach(fileTree(s.files, root: state.project.name, shut: shut, path: \.path, before: { $0.path.localizedStandardCompare($1.path) == .orderedAscending })) { t in
                        switch t.kind {
                        case .folder(let name, let files, let open):
                            HStack(spacing: 0) { Guides(guides: t.guides); FolderLabel(name: name, count: files.count, open: open) { if open { shut.insert(t.id) } else { shut.remove(t.id) } } }.padding(.horizontal, 20)
                        case .file(let h): file(h, t.guides, on: h.path == f?.path)
                        }
                    } }.padding(.vertical, 6) }
                    if let f { Rule(); strip(f) }
                }.frame(maxWidth: .infinity)
            }
        } else { Note(title: "No submits yet", text: "Each submit is saved here with its note, so you can go back to an older version.") { EmptyView() } }
    }
    func submit(_ s: Submit, on: Bool) -> some View {
        Button { number = s.number; path = nil } label: {
            HStack(alignment: .top, spacing: 0) {
                Rectangle().fill(on ? Ink.accent : .clear).frame(width: 3)
                Text("\(s.number)").monospacedDigit().foregroundStyle(on ? Ink.accent : Ink.dim).fontWeight(.semibold).frame(width: 40, alignment: .trailing).padding(.trailing, 12)
                VStack(alignment: .leading, spacing: 3) {
                    Text(s.note.isEmpty ? "No note" : s.note).lineLimit(2).multilineTextAlignment(.leading).foregroundStyle(s.note.isEmpty ? Ink.dim : Ink.text)
                    Text("\(day(s.date)), \(fileCount(s.files.count))").font(.system(size: 11)).foregroundStyle(Ink.dim)
                }
                Spacer(minLength: 8)
            }.padding(.vertical, 10).background(on ? Ink.raised : .clear).contentShape(Rectangle())
        }.buttonStyle(.plain).accessibilityAddTraits(on ? .isSelected : [])
    }
    /// The file on the Mac is only shown while it still is that version.
    func local(_ f: SubmittedFile) -> URL? {
        guard let r = state.manifest.files[f.path], r.rev == f.rev, !r.deleted, !state.awayPaths.contains(f.path), !state.changes.contains(where: { $0.path == f.path }) else { return nil }
        return state.url(f.path)
    }
    func file(_ f: SubmittedFile, _ guides: [TreeGuide], on: Bool) -> some View {
        Button { path = f.path } label: {
            HStack(spacing: 10) {
                HStack(spacing: 0) {
                Guides(guides: guides)
                Preview(name: f.path, file: local(f), saved: Pictures.saved(state.pictures, f.path, f.rev), size: CGSize(width: 32, height: 20))
                }
                Text((f.path as NSString).lastPathComponent).lineLimit(1).truncationMode(.middle).help(f.path)
                Spacer(minLength: 12)
                Text("v\(f.rev)").monospacedDigit().foregroundStyle(Ink.dim)
                Text(bytes(f.size)).monospacedDigit().foregroundStyle(Ink.dim).frame(width: 76, alignment: .trailing)
                HistoryMark(kind: f.kind).frame(width: 84, alignment: .leading).padding(.leading, 14)
            }.font(.system(size: 12.5)).padding(.horizontal, 20).frame(height: 30).background(on ? Ink.raised : .clear).contentShape(Rectangle())
        }.buttonStyle(.plain).accessibilityAddTraits(on ? .isSelected : [])
    }
    func strip(_ f: SubmittedFile) -> some View {
        let kept = state.canRestore(f.path, f.rev)
        return HStack(spacing: 16) {
            Preview(name: f.path, file: local(f), saved: Pictures.saved(state.pictures, f.path, f.rev), size: CGSize(width: 192, height: 120)).id("\(f.path)\(f.rev)")
            VStack(alignment: .leading, spacing: 4) {
                Text((f.path as NSString).lastPathComponent).font(.system(size: 14, weight: .semibold)).lineLimit(2)
                Text("Version \(f.rev), \(bytes(f.size))").foregroundStyle(Ink.dim)
                if f.kind == .deleted && state.canBringBack(f.path) {
                    Button("Bring Back") { state.bringBack([f.path]) }.buttonStyle(FlatButton(main: true)).disabled(state.submitting).padding(.top, 8)
                    Text("Returns it to \(state.store) and your Mac, with its older versions. \(state.manifest.files[f.path]!.daysLeft() == 1 ? "1 day" : "\(state.manifest.files[f.path]!.daysLeft()) days") left.").font(.system(size: 11)).foregroundStyle(Ink.dim)
                } else {
                Button("Restore Version \(f.rev)") { state.restore(f.path, rev: f.rev) }.buttonStyle(FlatButton(main: true)).disabled(!kept || state.submitting || state.banner?.busy == true).padding(.top, 8)
                Text(kept ? "Goes into your project folder. Nothing there is replaced." : f.kind == .deleted ? "This file is back, or no longer kept." : "This version is no longer kept.").font(.system(size: 11)).foregroundStyle(Ink.dim)
                }
            }
            Spacer(minLength: 0)
        }.padding(16).background(Ink.panel)
    }
}

struct HistoryMark: View {
    var kind: ChangeKind
    var body: some View { StatusMark(state: .same).mark(kind) }
}

// MARK: Settings

struct ProjectForm: View {
    @EnvironmentObject var account: DriveAccount
    @EnvironmentObject var app: AppModel
    @Environment(\.dismiss) private var dismiss
    @State var project: Project
    @State private var ignoreText = ""
    @State private var inDrive: [String] = []
    var isNew: Bool { !app.projects.contains { $0.id == project.id } }

    var issue: String? {
        if project.isDrive {
            return app.projects.contains { $0.id != project.id && $0.project.isDrive && $0.project.name.lowercased() == name.lowercased() }
                ? "Another project already uses this name in Google Drive." : nil
        }
        if project.source.isEmpty || project.destination.isEmpty { return nil }
        if Engine.overlaps(project.source, project.storeURL.path) { return DepotError.overlapping.localizedDescription }
        if app.projects.contains(where: { $0.id != project.id && !$0.project.isDrive && $0.project.storeURL.path.lowercased() == project.storeURL.path.lowercased() }) {
            return "Another project already submits to this folder. Use a different name."
        }
        return nil
    }
    var name: String { project.name.trimmingCharacters(in: .whitespaces) }
    var ready: Bool { !name.isEmpty && !name.hasPrefix(".") && !name.contains("/") && !project.source.isEmpty && (project.isDrive || !project.destination.isEmpty) && issue == nil }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Form {
                Section {
                    folder("Project folder", "The folder you work in", $project.source)
                    TextField("Name", text: $project.name).disabled(project.hasSubmitted)
                    if isNew && project.isDrive && !unused.isEmpty {
                        LabeledContent("Already in Drive") {
                            Menu(unused.contains(name) ? name : "Choose a project") { ForEach(unused, id: \.self) { n in Button(n) { project.name = n } } }.fixedSize()
                        }
                    }
                    Picker("Submit to", selection: Binding(get: { project.isDrive }, set: { project.useDrive = $0 })) {
                        Text("Google Drive").tag(true); Text("A folder or drive").tag(false)
                    }.disabled(project.hasSubmitted)
                    if !project.isDrive { folder("Folder", "Where submits are kept", $project.destination).disabled(project.hasSubmitted) }
                } footer: {
                    Group {
                    if let issue { Text(issue).foregroundStyle(ChangeKind.deleted.color) }
                    else if project.hasSubmitted { Text("The name and submit location are fixed after the first submit.") }
                    else if isNew && project.isDrive && inDrive.contains(name) { Text("“\(name)” is already in Drive. Depot will use its history, and you can get its files afterwards.") }
                    else if project.isDrive { Text("Files go to “Depot/\(name.isEmpty ? "project name" : name)” in \(account.email.map { "\($0)’s Google Drive" } ?? "your Google Drive").") }
                    }.frame(maxWidth: .infinity, alignment: .leading)
                }
                Section {
                    Stepper("Keep \(project.keepVersions) older \(project.keepVersions == 1 ? "version" : "versions") of each file", value: $project.keepVersions, in: 1...50)
                }
                Section {
                    TextEditor(text: $ignoreText).font(.body.monospaced()).frame(height: 96).accessibilityLabel("Files to skip")
                } header: { Text("Files to skip") } footer: { Text("One per line. Use a folder name to skip a whole folder, such as cache, or *.mov for a file type.").multilineTextAlignment(.leading).frame(maxWidth: .infinity, alignment: .leading) }
            }
            .formStyle(.grouped).scrollContentBackground(.hidden)
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.buttonStyle(FlatButton()).keyboardShortcut(.cancelAction)
                Button(isNew ? "Add Project" : "Save") {
                    var p = project; p.name = name
                    p.ignore = ignoreText.split(whereSeparator: \.isNewline).map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
                    app.commit(p); dismiss()
                }.buttonStyle(FlatButton(main: true)).keyboardShortcut(.defaultAction).disabled(!ready)
            }.padding(20)
        }
        .frame(width: 560, height: 640).background(Ink.panel)
        .task { if isNew, account.status == .connected { inDrive = (try? await account.api.projectNames()) ?? [] } }
        .onAppear { ignoreText = project.ignore.joined(separator: "\n") }
    }

    /// Projects in Drive that aren't in Depot's list yet.
    var unused: [String] { inDrive.filter { n in !app.projects.contains { $0.project.isDrive && $0.project.name == n } } }

    func folder(_ title: String, _ hint: String, _ path: Binding<String>) -> some View {
        LabeledContent(title) { HStack {
            Text(path.wrappedValue.isEmpty ? hint : (path.wrappedValue as NSString).abbreviatingWithTildeInPath)
                .foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle).help(path.wrappedValue)
            Button("Choose…") {
                let o = NSOpenPanel()
                o.canChooseDirectories = true; o.canChooseFiles = false; o.canCreateDirectories = true
                if !path.wrappedValue.isEmpty { o.directoryURL = URL(fileURLWithPath: path.wrappedValue) }
                if o.runModal() == .OK, let u = o.url {
                    path.wrappedValue = u.path
                    if title == "Project folder" && project.name.isEmpty { project.name = u.lastPathComponent }
                }
            }.fixedSize()
        } }
    }
}
