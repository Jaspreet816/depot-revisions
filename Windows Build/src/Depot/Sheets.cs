using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Depot.Core;

namespace Depot.App;

/// A panel over the window. The window behind waits until it is closed.
class Sheet {
    public required Control Body; public double Width, Height; public IBrush Back = Ink.Panel;
    /// Main: Ctrl+Enter. Enter: the Enter key, when nothing else uses it.
    public Action? Main, Enter, Closed, Refresh; public Action Close = () => { };
}

static class Sheets {
    public static Sheet Ask(string title, string text, string yes, Action act, string no = "Cancel", bool danger = false, Action? other = null) {
        Sheet s = null!; void Go() { s.Close(); act(); }
        s = new() { Width = 420, Body = Ui.V(0, Ui.T(title, 15, FontWeight.SemiBold, wrap: true), Ui.T(text, c: Ink.Dim, wrap: true).Pad(0, 8, 0, 20), Ui.H(8, Ui.Btn(no, () => { s.Close(); other?.Invoke(); }), Ui.Btn(yes, Go, !danger, color: danger ? Ink.Alarm : null)).At(HorizontalAlignment.Right)).Pad(24, 24) }; if (!danger) s.Enter = Go; return s;
    }

    // MARK: Submit and Revert

    public static Sheet Submit(ProjectState state) {
        Sheet s = null!; var table = new FileTable(state, sending: true); var foot = new Slot(); List<FileRow> rows = []; var note = Ui.Field(state.Note, "What did you change?", t => state.Note = t, true); note.Name = "note"; note.MaxLength = 4000;
        void Send() { if (!rows.Any(On)) return; s.Close(); state.Submit(); } bool On(FileRow r) => !state.Excluded.Contains(r.Path) && !r.IsTaken;
        void Draw() {
            var fresh = state.ChangeRows; if (!ReferenceEquals(fresh, rows)) { rows = fresh; table.Ticked = new(rows.Where(r => !state.Excluded.Contains(r.Path)).Select(r => r.Path), SamePath.Is); table.Set(rows); table.Redraw(); }
            var on = rows.Where(On).ToList(); var up = on.Where(r => !r.IsDelete && r.State != RowState.Moved).Sum(r => r.Size); var moved = on.Any(r => r.State == RowState.Moved); var send = state.Project.UseDrive ? "upload" : "copy";
            foot.Show((new Ref(rows), state.Excluded.Count, on.Count, on.Sum(r => r.Size)), () => Ui.V(0, Ui.Rule(), Ui.Line(8, Ui.V(2, Ui.T(on.Count == 0 ? "Nothing ticked" : Say.Tally(on) + (up > 0 || !moved ? $", {Text.Bytes(up)}" : "") + (up > 0 && moved ? $" to {send}" : "")),
                Ui.T(rows.Any(r => r.IsTaken) ? "Files another computer has checked out can’t be ticked. They stay in Changes." : on.Any(r => r.State == RowState.Clash) ? "Files edited on both: yours becomes the latest, and the other one is kept as an older version." : on.Any(r => r.IsDelete) ? "You can bring deleted files back for 30 days. After that, all their versions are gone." : moved ? $"Moved and renamed files keep their versions and aren’t {(state.Project.UseDrive ? "uploaded" : "copied")} again." : "Files you untick stay in Changes.", 11, c: Ink.Dim)).Grow(),
                Ui.Btn("Cancel", () => s.Close()), Ui.Btn(on.Count == 0 ? "Submit" : $"Submit {Text.Files(on.Count)}", Send, true).Off(on.Count == 0).Tip("Ctrl+Enter")).Pad(20, 14)));
        }
        table.TicksChanged = () => { state.Excluded = new(rows.Where(r => !table.Ticked.Contains(r.Path)).Select(r => r.Path), SamePath.Is); Draw(); };
        var keep = new Tick("Keep my files checked out after submitting", state.KeepOut, v => state.KeepOut = v); var label = Ui.T("Keep my files checked out after submitting"); label.PointerPressed += (_, _) => keep.Flip();
        var top = Ui.V(10, Ui.T($"Submit to {state.Store}", 16, FontWeight.SemiBold), note, state.Project.UseDrive ? Ui.H(3, keep.Pad(-5, 0, 0, 0), label).Pad(0, 0, 0, -6) : null).Pad(20, 20);
        s = new() { Width = 780, Height = 690, Back = Ink.Bg, Main = Send, Refresh = Draw, Closed = state.SubmitClosed, Body = Ui.Column(top, Ui.Rule(), table.Grow(), foot) }; Draw(); return s;
    }
    public static Sheet Revert(ProjectState state, IReadOnlyCollection<string> ticked, Action<Sheet> open) {
        Sheet s = null!; var table = new FileTable(state) { Ticked = new(ticked, SamePath.Is) }; var foot = new Slot(); Ref was = default; List<FileRow> rows = [];
        void Draw() {
            var all = state.ChangeRows; if (!was.Equals(new Ref(all))) { was = new(all); rows = all.FindAll(r => r.CanRevert); table.Set(rows); } var on = rows.Where(r => table.Ticked.Contains(r.Path)).ToList(); var added = all.Count - rows.Count;
            foot.Show((was, on.Count, string.Join('|', on.Select(r => r.Path))), () => Ui.V(0, Ui.Rule(), Ui.Line(8, Ui.V(2, Ui.T(on.Count == 0 ? "Nothing ticked" : Say.Tally(on)), added > 0 ? Ui.T($"{Text.Files(added)} not listed: never submitted, so there’s nothing to go back to.", 11, c: Ink.Dim) : null).Grow(),
                Ui.Btn("Cancel", () => s.Close()), Ui.Btn(on.Count == 0 ? "Revert" : $"Revert {Text.Files(on.Count)}", () => {
                    var moves = on.Count(r => r.State == RowState.Moved); var edits = on.Count(r => r.State is RowState.Updated or RowState.Clash);
                    open(Ask(on.Count == 1 ? $"Revert “{on[0].Name}”?" : $"Revert {Text.Files(on.Count)}?", moves == on.Count ? $"{(moves == 1 ? "It goes back to the folder and name it" : "They go back to the folders and names they")} had at the last submit. The {(moves == 1 ? "file itself doesn’t" : "files themselves don’t")} change." : (edits > 0 ? $"Your edits since the last submit will be replaced by the version in {state.Store}. The edited {(edits == 1 ? "file goes" : "files go")} to the Recycle Bin. Close {(edits == 1 ? "it" : "them")} in other apps first." : $"The version in {state.Store} will be put back on your PC.") + (moves > 0 ? " Moved files go back to where they were." : ""),
                        "Revert", () => { s.Close(); state.Revert([.. on.Select(r => r.Path)]); }, danger: true));
                }, true).Off(on.Count == 0)).Pad(20, 14)));
        }
        table.TicksChanged = Draw; s = new() { Width = 780, Height = 690, Back = Ink.Bg, Refresh = Draw, Body = Ui.Column(Ui.V(4, Ui.T("Revert", 16, FontWeight.SemiBold), Ui.T("Tick the files to put back to the last version you submitted.", c: Ink.Dim)).Pad(20, 20), Ui.Rule(), table.Grow(), foot) }; Draw(); return s;
    }

    // MARK: Project settings

    public static Sheet Project(MainWindow w, Project p) {
        Sheet s = null!; var app = w.Model; var isNew = !app.Projects.Any(x => x.Project.Id == p.Id); List<string> inDrive = []; var skip = string.Join('\n', p.Ignore); var foot = new Slot(); var home = new Slot(); var where = new Slot(); var say = new Slot(); var same = new Slot(); TextBox name = null!;
        string Name() => p.Name.Trim(); bool Taken(ProjectState x) => x.Project.Id != p.Id && x.Project.UseDrive == p.UseDrive;
        string? Issue() {
            var n = Name();
            if (n.Length > 0 && (n.StartsWith('.') || n.Contains('/') || !Disk.CanStore(n))) return "This name can’t be used for a folder. Choose another.";
            if (p.UseDrive) return app.Projects.Any(x => Taken(x) && x.Project.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) ? "Another project already uses this name in Google Drive." : null;
            if (p.Source.Length == 0 || p.Destination.Length == 0) return null; var store = (p with { Name = n }).Store;
            if (Disk.Overlaps(p.Source, store)) return DepotError.Overlapping.Message; return app.Projects.Any(x => Taken(x) && x.Project.Store.Equals(store, StringComparison.OrdinalIgnoreCase)) ? "Another project already submits to this folder. Use a different name." : null;
        }
        bool Ready() => Name().Length > 0 && p.Source.Length > 0 && (p.UseDrive || p.Destination.Length > 0) && Issue() == null;
        void Save() { if (!Ready()) return; s.Close(); app.Commit(p with { Name = Name(), Ignore = [.. skip.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0)] }); }
        Control Row(string label, Control c) => Ui.Line(16, Ui.T(label), Ui.Space(), c).Pad(12, 7);
        Control Folder(string title, string hint, string path, Action<string> set) => Ui.Line(12, Ui.T(title), new MiddleText(path.Length == 0 ? hint : path, c: Ink.Dim).At(HorizontalAlignment.Right, VerticalAlignment.Center).Grow(), Ui.Btn("Choose…", async () => {
            var from = path.Length > 0 ? await w.StorageProvider.TryGetFolderFromPathAsync(path) : null; var got = await w.StorageProvider.OpenFolderPickerAsync(new() { Title = title, SuggestedStartLocation = from }); if (got.Count > 0 && got[0].TryGetLocalPath() is { } l) { set(Path.TrimEndingDirectorySeparator(l) is { Length: > 2 } t ? t : l); Draw(); }
        })).Pad(12, 5);
        Press Pick(string text, IEnumerable<(string, Action, bool)?> items) { Press b = null!; b = Ui.Btn(text, () => { var m = Menus.Make(items); m.Placement = PlacementMode.BottomEdgeAlignedRight; m.Open(b); }); b.Child = Ui.H(8, Ui.T(text, w: FontWeight.Medium), new Icon("open", 10, Ink.Dim, 1.6)).At(HorizontalAlignment.Center, VerticalAlignment.Center); return b; }
        void Draw() {
            var unused = inDrive.Where(n => !app.Projects.Any(x => x.Project.UseDrive && x.Project.Name == n)).ToList();
            home.Show(p.Source, () => Folder("Project folder", "The folder you work in", p.Source, f => { p = p with { Source = f }; if (p.Name.Length == 0) name.Text = Path.GetFileName(f); }));
            where.Show((p.UseDrive, p.Destination, unused.Count, unused.Contains(Name()) ? Name() : ""), () => Ui.V(0, 
                isNew && p.UseDrive && unused.Count > 0 ? Row("Already in Drive", Pick(unused.Contains(Name()) ? Name() : "Choose a project", unused.Select(n => ((string, Action, bool)?)(n, () => name.Text = n, true)))) : null, isNew && p.UseDrive && unused.Count > 0 ? Ui.Rule() : null,
                Row("Submit to", Pick(p.UseDrive ? "Google Drive" : "A folder or drive", [("Google Drive", () => { p = p with { UseDrive = true }; Draw(); }, true), ("A folder or drive", () => { p = p with { UseDrive = false }; Draw(); }, true)]).Off(p.HasSubmitted)), p.UseDrive ? null : Ui.Rule(), p.UseDrive ? null : Folder("Folder", "Where submits are kept", p.Destination, f => p = p with { Destination = f }).Off(p.HasSubmitted)));
            var issue = Issue(); var who = app.Account.Email is { } e ? $"{e}’s Google Drive" : "your Google Drive"; var n = Name();
            var text = issue ?? (p.HasSubmitted ? "The name and submit location are fixed after the first submit." : isNew && p.UseDrive && inDrive.Contains(n) ? $"“{n}” is already in Drive. Depot will use its history, and you can get its files afterwards." : p.UseDrive ? $"Files go to “Depot/{(n.Length == 0 ? "project name" : n)}” in {who}." : "");
            say.Show((text, issue != null), () => text.Length == 0 ? null : Ui.T(text, 12, c: issue != null ? Ink.Deleted : Ink.Dim, wrap: true).Pad(12, 8, 12, 0)); var link = Core.Windows.LinkFor(n.Length == 0 ? "project name" : n);
            same.Show(link, () => Ui.T($"Turn this on in every PC’s Depot, then open the project from {link}. Lightroom, Premiere and other apps then find their linked files on each PC, even when the real folders are in different places. Nothing is moved or copied.", 12, c: Ink.Dim, wrap: true).Pad(12, 8, 12, 0));
            foot.Show(Ready(), () => Ui.V(0, Ui.Rule(), Ui.H(8, Ui.Btn("Cancel", () => s.Close()), Ui.Btn(isNew ? "Add Project" : "Save", Save, true).Off(!Ready())).At(HorizontalAlignment.Right).Pad(20, 16)));
        }
        name = Ui.Field(p.Name, "Project name", t => { p = p with { Name = t }; Draw(); }).Wide(280).Off(p.HasSubmitted); var keep = Ui.T(""); void Keep(int by) { p = p with { KeepVersions = Math.Clamp(p.KeepVersions + by, 1, 50) }; keep.Text = $"Keep {p.KeepVersions} older {(p.KeepVersions == 1 ? "version" : "versions")} of each file"; }
        Keep(0); var list = Ui.Field(skip, "", t => skip = t, true); list.AcceptsReturn = true; list.Height = 110; list.FontFamily = new("Cascadia Mono, Consolas, Menlo, monospace"); list.FontSize = 12; ScrollViewer.SetVerticalScrollBarVisibility(list, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        var tick = new Tick("Same file path on every PC", p.SamePath, v => p = p with { SamePath = v }); var label = Ui.T("Same file path on every PC"); label.PointerPressed += (_, _) => tick.Flip();
        var form = Ui.V(0, Ui.T(isNew ? "Add a project" : "Project settings", 16, FontWeight.SemiBold).Pad(0, 0, 0, 16), Ui.Boxed(Ui.V(0, home, Ui.Rule(), Row("Name", name), Ui.Rule(), where)), say, Ui.Boxed(Ui.Line(4, keep.Grow(), Ui.IconBtn("Fewer", "minus", () => Keep(-1)), Ui.IconBtn("More", "plus", () => Keep(1))).Pad(12, 4, 6, 4)).Pad(0, 18, 0, 0),
            Ui.T("Files to skip", 12, FontWeight.SemiBold).Pad(0, 18, 0, 8), list, Ui.T("One per line. Use a folder name to skip a whole folder, such as cache, or *.mov for a file type.", 12, c: Ink.Dim, wrap: true).Pad(12, 8, 12, 0), Ui.Boxed(Ui.H(3, tick, label).Pad(7, 5)).Pad(0, 18, 0, 0), same).Pad(20, 20);
        s = new() { Width = 560, Height = 640, Enter = Save, Body = Ui.Column(Ui.Scroll(form).Grow(), foot) }; Draw();
        if (isNew && app.Account.Status == SignIn.Connected) Look(); return s;
        async void Look() { try { inDrive = await app.Account.Api.ProjectNames(); Draw(); } catch (Exception e) when (e is DepotError or IOException or HttpRequestException or OperationCanceledException) { } }
    }

    // MARK: Google accounts

    public static Sheet Account(MainWindow w) {
        Sheet s = null!; var a = w.Model.Account; var hub = w.Hub; var body = new Slot(); var name = hub.Computer;
        async void Key() { var f = await w.StorageProvider.OpenFilePickerAsync(new() { Title = "Choose the key file", FileTypeFilter = [new("Key file") { Patterns = ["*.json"] }] }); if (f.Count > 0 && f[0].TryGetLocalPath() is { } p) a.UseKey(p); }
        void Done() { hub.Rename(name); s.Close(); }
        void Draw() {
            var busy = w.Model.Projects.Any(p => p.Submitting) || a.Closing; var on = a.Status == SignIn.Connected; s.Width = on ? 560 : 460;
            body.Show((a.Status, a.Info, a.Message, a.Closing, busy, new Ref(a.Computers)), () => Ui.V(0, on ? Connected(busy) : Connect(), a.Message is { } m ? Ui.T(m, c: Ink.Deleted, wrap: true).Pad(0, 12, 0, 0) : null,
                Ui.Line(8, on ? Ui.Btn("Sign Out", a.SignOut).Off(busy) : null, a.Status is SignIn.SignedOut or SignIn.Expired or SignIn.Connected ? Ui.Btn("Change Key File…", Key).Off(busy) : null, Ui.Space(), Ui.Btn("Done", Done)).Pad(0, 24, 0, 0)).Pad(24, 24));
        }
        Control Connect() => Ui.V(16, [Ui.T("Connect Google Drive", 16, FontWeight.SemiBold), .. a.Status switch {
            SignIn.NoKey => new Control[] { Ui.T("Choose the key file you downloaded from Google Cloud. If you already use Depot on another computer, use the same file. Only your Windows user on this PC can read the copy Depot keeps.", wrap: true), Ui.Btn("Choose Key File…", Key, true) },
            SignIn.Waiting => [Ui.H(10, new Spinner(), Ui.T("Finish signing in in your browser.")), Ui.Btn("Cancel Sign-In", a.CancelSignIn)],
            _ => [Ui.T(a.Status == SignIn.Expired ? "Your Google sign-in has ended. Sign in again to keep submitting. Your files and history are safe." : "Google’s sign-in page opens in your browser. Pick the account whose storage you want to use.", wrap: true), Ui.Btn("Sign In with Google", a.Begin, true)] }]);
        Control Connected(bool busy) {
            var list = a.Computers.Count > 0 ? a.Computers : [new(hub.ComputerID, hub.Computer, Clock.Now, true, false)]; var rows = Ui.V(0); var i = a.Info; var field = Ui.Field(name, "Name", t => name = t).Wide(240); field.Name = "computer"; field.LostFocus += (_, _) => hub.Rename(name);
            foreach (var c in list) { if (rows.Children.Count > 0) rows.Children.Add(Ui.Rule()); rows.Children.Add(Ui.Line(8, Ui.T(c.Name, w: FontWeight.Medium).Grow(), Ui.T(c.Mine ? "This computer" : c.LoggedOut ? "Logged out" : "Used " + Ago(c.Used), 12, c: Ink.Dim)).Pad(12, 0).On(Ink.Clear).Tall(38)); }
            return Ui.V(0, Ui.T(a.Email ?? "Google Drive", 16, FontWeight.SemiBold, select: true), i?.Limit is { } l ? new Bar(i.Used / (double)Math.Max(l, 1)).Pad(0, 14, 0, 8) : null, i == null ? null : Ui.T(i.Limit is { } m ? $"{Text.Bytes(i.Used)} of {Text.Bytes(m)} used" : $"{Text.Bytes(i.Used)} used", 12, c: Ink.Dim),
                Ui.Line(8, Ui.T("This computer’s name", w: FontWeight.SemiBold), Ui.Space(), field).Pad(0, 18, 0, 0), Ui.T("Other computers see this name when you check out a file.", 12, c: Ink.Dim).Pad(0, 6, 0, 0), Ui.T("Computers using this account", w: FontWeight.SemiBold).Pad(0, 18, 0, 8), Ui.Boxed(Ui.Scroll(rows).Tall(Math.Min(list.Count, 3) * 39 - 1)),
                Ui.Btn(a.Closing ? "Logging Out…" : "Log Out All Computers…", () => w.Open(Ask("Log out all computers?", $"Depot will lose access to {a.Email ?? "this account"} on every computer, including this one. Your files stay in Drive and on each computer.\n\nIf someone else knows the Google password, change it first. Otherwise they can sign in again.", "Log Out All", a.LogOutAll, danger: true)), color: Ink.Alarm).Off(busy).Pad(0, 10, 0, 0));
        }
        s = new() { Body = body, Refresh = Draw, Enter = Done, Closed = () => a.Message = null }; Draw(); return s;
    }
    static string Ago(double t) { var m = (Clock.Now - t) / 60; string N(double n, string u) => (int)n == 1 ? $"1 {u} ago" : $"{(int)n} {u}s ago"; return m < 1 ? "just now" : m < 60 ? N(m, "minute") : m < 60 * 24 ? N(m / 60, "hour") : m < 60 * 48 ? "yesterday" : m < 60 * 24 * 14 ? N(m / 1440, "day") : m < 60 * 24 * 60 ? N(m / 10080, "week") : N(m / 43200, "month"); }
    public static Sheet Accounts(MainWindow w) {
        Sheet s = null!; var hub = w.Hub; var body = new Slot();
        void Draw() {
            var entries = hub.Entries.ToList(); body.Show((string.Join('|', entries.Select(e => $"{e}{hub.ProjectCount(e.Id)}")), w.Model.Account.Key == null), () => {
                var rows = Ui.V(0);
                foreach (var e in entries) {
                    var n = hub.ProjectCount(e.Id); if (rows.Children.Count > 0) rows.Children.Add(Ui.Rule());
                    rows.Children.Add(Ui.Line(12, new Icon("cloud", 17, Ink.Dim), Ui.V(1, Ui.T(e.Email ?? "Not signed in", w: FontWeight.SemiBold), Ui.T((n == 1 ? "1 project" : $"{n} projects") + (e.Free is { } f ? $", {Text.Bytes(f)} free" : ""), 12, c: Ink.Dim)).At(v: VerticalAlignment.Center).Grow(), e.Id == w.Model.Id ? Ui.T("This window", 12, c: Ink.Dim) : Ui.Btn("Open Window", () => { s.Close(); Program.Open(hub, e.Id); }).At(v: VerticalAlignment.Center)).Pad(12, 0).On(Ink.Clear).Tall(56));
                }
                return Ui.V(0, Ui.T("Google accounts", 16, FontWeight.SemiBold), Ui.T("Each account has its own window and its own projects. They can all work at the same time.", 12, c: Ink.Dim, wrap: true).Pad(0, 6, 0, 16), Ui.Boxed(Ui.Scroll(rows).Tall(Math.Min(entries.Count, 4) * 57 - 1)),
                    Ui.Line(8, Ui.Btn("Add Google Account…", () => { var id = hub.Add(w.Model.Account); s.Close(); Program.Open(hub, id); }).Off(w.Model.Account.Key == null), Ui.Space(), Ui.Btn("Done", () => s.Close())).Pad(0, 32, 0, 0)).Pad(24, 24);
            });
        }
        s = new() { Width = 560, Body = body, Refresh = Draw }; s.Enter = () => s.Close(); Draw(); return s;
    }
}
