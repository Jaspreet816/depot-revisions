using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Depot.Core;

namespace Depot.App;

/// A part of the screen that is only made again when what it shows is different, so nothing blinks and no click gets lost.
sealed class Slot : Decorator {
    object? key;
    public void Show(object key, Func<Control?> make) {
        if (Equals(this.key, key)) return;
        this.key = key; var had = this.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.IsFocused)?.Name; Child = make();
        if (had != null) Avalonia.Threading.Dispatcher.UIThread.Post(() => (this.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == had && c.Focusable) ?? (Control?)null)?.Focus());
    }
}
/// Compares lists by what they are, not by reading through them.
readonly record struct Ref(object? O) { public bool Equals(Ref r) => ReferenceEquals(O, r.O); public override int GetHashCode() => O == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(O); }

sealed class Bar : Control {
    double part; readonly IBrush rest; readonly double gap; public double Part { set { part = Math.Clamp(value, 0, 1); InvalidateVisual(); } }
    public Bar(double part, IBrush? rest = null, double gap = 0) { this.rest = rest ?? Ink.Track; this.gap = gap; Height = 6; Part = part; }
    public override void Render(DrawingContext d) { using var _ = d.PushClip(new RoundedRect(new(Bounds.Size), 3)); var w = Bounds.Width * part; d.FillRectangle(rest, new(w > 0 ? w + gap : 0, 0, Math.Max(0, Bounds.Width - w - gap), 6)); d.FillRectangle(Ink.Accent, new(0, 0, w, 6)); }
}

/// What can be done with files, for the right-click menus.
static class Menus {
    public static ContextMenu Make(IEnumerable<(string Text, Action Act, bool On)?> items) {
        var m = new ContextMenu(); foreach (var i in items) if (i is { } x) { var n = new MenuItem { Header = x.Text.Replace("_", "__"), IsEnabled = x.On }; n.Click += (_, _) => x.Act(); m.Items.Add(n); } else m.Items.Add(new Separator()); return m;
    }
    public static ContextMenu Files(ProjectState s, IReadOnlyList<FileRow> rows, bool count) {
        List<FileRow> get = [.. rows.Where(r => r.CanGet)], back = [.. rows.Where(r => r.CanRevert)], drop = [.. rows.Where(r => r.CanRemove)], del = [.. rows.Where(r => r.CanMark)]; var ok = !s.Submitting; var items = new List<(string, Action, bool)?>();
        static List<string> P(IEnumerable<FileRow> r) => [.. r.Select(x => x.Path)]; static List<string> K(IEnumerable<FileRow> r) => [.. r.Select(x => x.Known)];
        string N(string verb, List<FileRow> r, string rest = "") => count && r.Count > 0 ? $"{verb} {Text.Files(r.Count)}{rest}" : verb + rest;
        if (!count && rows[0].Here) { var r = rows[0]; items.Add(("Open", () => Core.Windows.OpenFile(s.OpenAt(r.Local)), true)); items.Add(("Show in Explorer", () => Core.Windows.Show(s.OpenAt(r.Local)), true)); items.Add(null); }
        items.Add((get.Count == 0 && rows.Any(r => r.Submitted) ? "Up to Date" : count && get.Count > 0 ? $"Get Latest of {Text.Files(get.Count)}" : "Get Latest", () => s.Get(P(get)), ok && get.Count > 0));
        items.Add((N("Revert", back, "…"), () => s.AskRevert(P(back)), ok && back.Count > 0)); items.Add((N("Mark", del, " for Delete"), () => s.Mark(P(del)), ok && del.Count > 0));
        if (s.Project.UseDrive) {
            List<FileRow> free = [.. rows.Where(r => r.CanCheckOut)], own = [.. rows.Where(r => r.IsMine)], taken = [.. rows.Where(r => r.IsTaken)]; items.Add(null); var may = ok && !s.Checking;
            if (own.Count == 0 || free.Count > 0) items.Add((N("Check Out", free), () => s.CheckOut(K(free)), may && free.Count > 0));
            if (own.Count > 0) items.Add((count ? $"Undo Check Out of {Text.Files(own.Count)}" : "Undo Check Out", () => s.UndoCheckOut(K(own)), may)); if (taken.Count > 0) items.Add((N("Take Over", taken, "…"), () => s.AskTakeOver(K(taken)), may));
        }
        items.Add(null); items.Add((N("Remove", drop, " from Workspace"), () => s.RemoveFromWorkspace(drop), ok && drop.Count > 0)); return Make(items);
    }
    public static Func<TreeRow<FileRow>, ContextMenu?> For(ProjectState s) => r => r.File is { } f ? Files(s, [f], false) : Files(s, r.Id == "/" ? s.AllRows : [.. s.AllRows.Where(x => x.Path.StartsWith(r.Id, StringComparison.Ordinal))], true);
}

/// One project: its header and whichever of the three tabs is open.
sealed class ProjectScreen : Grid {
    public enum Tab { Changes, Files, History }
    readonly ProjectState s; readonly MainWindow window; readonly DriveAccount account; readonly Slot header = new(), banner = new(), news = new(), body = new(), bar = new(), side = new(); readonly ScrollViewer sideScroll; Bar? progress; TextBlock? doing, amount;
    FileTable? changes, files; History? history; Control? changesView, filesView; Tab tab; string? picked;
    public Tab Shown { get => tab; set { tab = value; Render(); } } public string? Picked { get => picked; set { picked = value; Render(); } } public FileTable? Files => files; public History? HistoryTab => history;

    public ProjectScreen(ProjectState s, MainWindow window) {
        this.s = s; this.window = window; account = window.Model.Account; RowDefinitions = new("Auto,Auto,Auto,*,Auto"); Control[] c = [header, banner, news, body, bar]; for (var i = 0; i < c.Length; i++) { SetRow(c[i], i); Children.Add(c[i]); }
        sideScroll = Ui.Scroll(side, false); sideScroll.Background = Ink.Panel;
    }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); s.Progressed += Moved; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); s.Progressed -= Moved; }
    bool Asleep => s.Project.UseDrive && account.Status != SignIn.Connected;
    static double SideWidth(double all) => Math.Min(Math.Max(240, Widths.Details), Math.Max(240, all * 0.5));

    public void Render() {
        header.Show((s.Project.Name, s.Root, tab, s.Changes.Count, s.Scanning, s.Submitting), Header);
        banner.Show(new Ref(s.Banner), () => s.Banner is { } b ? BannerView(b) : null);
        var fresh = tab == Tab.Changes && Arrived.Count > 0 && s.Scanned && s.Problem == null && !s.LooksEmpty && !s.Submitting; news.Show(fresh ? (s.Fresh.Count, s.Moving.Count, Arrived[0], s.SourceOf(Arrived), s.Store) : 0, () => fresh ? News() : null);
        var list = false;
        if (s.Problem is { } p) body.Show(("problem", p, s.CanRemakeFolder, account.Status), () => Problem(p));
        else if (!s.Scanned) body.Show("wait", () => Ui.H(10, new Spinner(16), Ui.T("Checking files…", c: Ink.Dim)).At(HorizontalAlignment.Center, VerticalAlignment.Center));
        else if (s.LooksEmpty && !s.Submitting && tab != Tab.History) body.Show(("empty", new Ref(s.AllRows), s.Store), Empty);
        else if (tab == Tab.Changes) {
            var rows = s.ChangeRows;
            if (rows.Count == 0) body.Show(("none", s.Manifest.Last?.Number), NoChanges); else {
                list = true; body.Show("changes", () => changesView ??= Listing(changes = Table(false))); changes!.Set(rows); changes.Locked = s.Submitting; changes.Picked = picked; Side(rows.Find(r => r.Path == picked) ?? rows.Find(r => r.Here && Pictures.IsImage(r.Path)) ?? rows[0], true, changesView!);
            }
        } else if (tab == Tab.Files) {
            var rows = s.AllRows;
            if (rows.Count == 0) body.Show("no files", () => Ui.Note("No files yet", "Save something in your project folder and it will show up here.")); else {
                list = true; body.Show("files", () => filesView ??= Listing(files = Table(true))); files!.Set(rows); files.Locked = s.Submitting; files.Picked = picked; files.Redraw(); Side(rows.Find(r => r.Path == picked), false, filesView!);
            }
        } else { body.Show("history", () => history ??= new(s)); history!.Render(); }
        BarNow(list);
    }
    FileTable Table(bool ticks) {
        var t = new FileTable(s, ticks) { PickedChanged = p => { picked = p; Render(); }, Menu = Menus.For(s) }; t.TicksChanged = () => BarNow(true); return t;
    }
    Split Listing(FileTable t) => new(t, new Decorator(), true, SideWidth, w => Widths.Details = Math.Max(240, w), Widths.NormalPane);
    void Side(FileRow? row, bool actions, Control view) {
        var host = (Decorator)((Split)view).Children[1]; if (host.Child != sideScroll) { if (sideScroll.Parent is Decorator d) d.Child = null; host.Child = sideScroll; }
        side.Show((row, row == null ? new Ref(s.AllRows) : default, actions, s.Manifest.Last?.Number, row == null ? 0 : s.Manifest.Files.GetValueOrDefault(row.Known)?.Older.Length, s.Submitting, s.Checking, s.Banner?.Busy, (s.Store, s.Project.Name, account.Status, row != null && File.Exists(s.Picture(row.Known)))), () => new Inspector(s, row, actions));
    }

    // MARK: Header, messages

    Control Header() {
        Control TabButton(string title, Tab t, int n = 0) {
            var on = tab == t; return new Press(Ui.H(6, Ui.T(title, w: on ? FontWeight.SemiBold : FontWeight.Normal, c: on ? Ink.Text : Ink.Dim), n > 0 ? Ui.T($"{n}", 11, FontWeight.SemiBold, on ? Ink.Accent : Ink.Dim) : null), () => Shown = t) { Fill = on ? Ink.Raised : Ink.Clear, Height = 28, Padding = new(12, 0), CornerRadius = new(5), Name = title, VerticalAlignment = VerticalAlignment.Center };
        }
        var line = Ui.Upright().Pad(8, 0); line.Height = 20;
        return Ui.V(0, Ui.Line(4, Ui.V(1, Ui.T(s.Project.Name, 16, FontWeight.SemiBold), new MiddleText(s.Root, 11, c: Ink.Dim)).Grow().Pad(0, 0, 16, 0), TabButton("Changes", Tab.Changes, s.Changes.Count), TabButton("Files", Tab.Files), TabButton("History", Tab.History), line,
            Ui.IconBtn("Show in Explorer", "folder", () => Core.Windows.OpenFile(s.Root)), Ui.IconBtn("Check for changes now (F5)", "refresh", s.CheckNow).Off(s.Scanning || s.Submitting), Ui.IconBtn("Project settings", "gear", () => window.Edit(s.Project)).Off(s.Submitting)).Pad(20, 10, 12, 10), Ui.Rule());
    }
    Control BannerView(Banner b) {
        var d = b.Detail ?? []; var lines = Ui.V(3, [Ui.T(b.Text, wrap: true, select: true), .. d.Take(4).Select(x => Ui.T(x, 12, c: Ink.Dim, wrap: true, select: true)), d.Count > 4 ? Ui.T($"and {d.Count - 4} more", 12, c: Ink.Dim) : null]); Control icon = b.Busy ? new Spinner(13) : new Icon(b.IsError ? "warning" : "check", 13, b.IsError ? Ink.Deleted : Ink.Added, 1.7);
        return Ui.V(0, Ui.Line(10, icon.At(v: VerticalAlignment.Top).Pad(0, 3, 0, 0), lines.Grow(), Ui.IconBtn("Dismiss", "x", () => s.Banner = null).At(v: VerticalAlignment.Top).Pad(0, -5, -8, -5)).Pad(20, 9).On(Ink.Panel), Ui.Rule());
    }
    /// New or moved files from another computer. They are never part of a submit.
    Control News() {
        int fresh = s.Fresh.Count, moved = s.Moving.Count; var by = s.SourceOf(Arrived);
        var text = fresh == 0 ? $"{by ?? "Another computer"} moved {Text.Files(moved)} in {s.Store}" : (fresh == 1 ? "1 new file" : $"{fresh} new files") + (moved == 0 ? "" : $" and {moved} moved") + $" in {s.Store}" + (by == null ? "" : $" from {by}");
        return Ui.V(0, Ui.Line(8, new Icon("down", 12, Ink.Accent, 1.7), Ui.T(text, w: FontWeight.Medium).Grow(), Ui.Btn("Show in Files", () => { picked = Arrived.FirstOrDefault(); Shown = Tab.Files; }), Ui.Btn("Get Latest", () => s.Get(Arrived))).Pad(20, 8, 12, 8), Ui.Rule());
    }
    List<string> Arrived => [.. s.Fresh, .. s.Moving.Select(c => c.Path)];
    Control Problem(string p) => Ui.Note(s.CanRemakeFolder ? "The project folder is gone" : "Can’t check this project", s.CanRemakeFolder ? $"Nothing has changed in {s.Store}. Depot can make the folder again so you can get your files back." : p,
        s.CanRemakeFolder ? Ui.Btn("Make the Folder Again", s.RemakeFolder, true) : Asleep ? Ui.Btn("Connect Google Drive", window.ShowAccount, true) : null, Ui.Btn("Try Again", s.CheckNow), Ui.Btn("Project Settings", () => window.Edit(s.Project)));
    Control NoChanges() => s.Manifest.Last is { } l ? Ui.Note("Nothing to submit", $"Your last submit was {Say.Day(l.Date).Replace("Today", "today")}" + (l.Note.Length == 0 ? "." : $": {l.Note}"), Ui.Btn("See All Files", () => Shown = Tab.Files)) : Ui.Note("No files yet", "Save something in your project folder and it will show up here.");
    Control Empty() {
        var rows = s.AllRows.Where(r => r.State is RowState.Missing or RowState.New).ToList(); List<string> paths = [.. rows.Select(r => r.Path)];
        Press Option(string title, string text, string icon, bool main, Action act) => new(Ui.Line(14, new Icon(icon, 18, main ? Ink.Accent : Ink.Dim, 1.4), Ui.V(2, Ui.T(title, w: FontWeight.SemiBold), Ui.T(text, 12, c: Ink.Dim, wrap: true)).Grow(), new Icon("right", 11, Ink.Dim, 1.6)), act) { Padding = new(16, 12), Over = Ink.Raised, Name = title };
        var box = new Border { Background = Ink.Panel, BorderBrush = Ink.Line, BorderThickness = new(1), CornerRadius = new(6), ClipToBounds = true, Width = 480, Child = Ui.V(0, Option("Get Latest", "Download the files into your project folder.", "down", true, () => s.Get(paths)), Ui.Rule(),
            Option("Remove from Workspace", $"Keep them in {s.Store} only. Nothing there changes, and you can get them back anytime.", "away", false, () => s.RemoveFromWorkspace(rows)), Ui.Rule(),
            Option("Mark for Delete", $"List them as deleted. Your next submit deletes them from {s.Store} too. You can bring them back for 30 days.", "trash", false, () => { s.MissingIsFine = true; s.Mark(paths); })) };
        return Ui.V(8, Ui.T(rows.Count == 1 ? "This project’s file isn’t on your PC" : $"None of this project’s {rows.Count} files are on your PC", 17, FontWeight.SemiBold).At(HorizontalAlignment.Center), Ui.Centered($"They’re safe in {s.Store}, {Text.Bytes(rows.Sum(r => r.Size))} in total. What would you like to do?", 480), box.Pad(0, 14, 0, 0),
            Ui.Link("Choose file by file", () => { s.MissingIsFine = true; Render(); }, Ink.Dim, 13).At(HorizontalAlignment.Center).Pad(0, 8, 0, 0)).At(HorizontalAlignment.Center, VerticalAlignment.Center).Pad(32, 32);
    }

    // MARK: The strip along the bottom

    void Moved() { if (progress == null || !s.Submitting || s.Progress is not { } p) return; progress.Part = p.DoneBytes / (double)Math.Max(1, p.TotalBytes); doing!.Text = $"{s.Verb} {p.Path.Split('/')[^1]}"; amount!.Text = $"{Text.Bytes(p.DoneBytes)} of {Text.Bytes(p.TotalBytes)}"; }
    void BarNow(bool list) {
        if (s.Submitting) { bar.Show("busy" + s.Verb, Busy); Moved(); return; }
        if (!list) { bar.Show(0, () => null); return; }
        if (tab == Tab.Changes) { bar.Show(("changes", new Ref(s.ChangeRows), account.Status, s.Store), () => Strip(ChangeBar())); return; }
        var rows = s.AllRows; var ticked = rows.Where(r => files!.Ticked.Contains(r.Path)).ToList(); var one = rows.Find(r => r.Path == picked); List<FileRow> on = ticked.Count > 0 ? ticked : one != null ? [one] : [];
        bar.Show(("files", new Ref(rows), string.Join('|', on.Select(r => r.Path)), ticked.Count, account.Status, s.Checking, s.Store), () => Strip(FileBar(on, ticked.Count > 0, ticked.Count > 0 ? ticked : rows)));
    }
    static Control Strip(Control c) => Ui.V(0, Ui.Rule(), c.Pad(20, 12).On(Ink.Panel));
    Control Busy() {
        progress = new(0); doing = Ui.T(s.Verb + "…"); amount = Ui.T("", c: Ink.Dim); return Strip(Ui.V(8, progress, Ui.Line(12, doing.Grow(), amount, Ui.Btn("Stop", s.Cancel))));
    }
    Control SignInButton() => Ui.Btn(account.Status == SignIn.Expired ? "Sign In Again" : "Connect Google Drive", window.ShowAccount, true);
    Control ChangeBar() {
        var rows = s.ChangeRows; var taken = rows.Where(r => r.IsTaken).ToList(); var names = taken.Select(r => r.Holder!.Name).Distinct().ToList();
        return Ui.Line(8, Ui.T(Say.Tally(rows) + (taken.Count == 0 ? "" : $", {taken.Count} checked out by {(names.Count == 1 ? names[0] : "other computers")}"), c: Ink.Dim).Grow(), Ui.Btn("Revert…", () => s.AskRevert([])).Off(!rows.Any(r => r.CanRevert)).Tip("Choose files to put back to the last submitted version"),
            Asleep ? SignInButton() : Ui.Btn("Submit…", () => s.OpenSubmit(), true).Tip("Choose files to submit (Ctrl+Enter)"));
    }
    /// The buttons act on the ticked files, or on the picked one when nothing is ticked. Submit is about the ticked files, or every change.
    Control FileBar(List<FileRow> on, bool some, List<FileRow> sending) {
        static List<string> P(IEnumerable<FileRow> r) => [.. r.Select(x => x.Path)]; static List<string> K(IEnumerable<FileRow> r) => [.. r.Select(x => x.Known)];
        List<string> get = P(on.Where(r => r.CanGet)), back = P(on.Where(r => r.CanRevert)), del = P(on.Where(r => r.CanMark)), free = K(on.Where(r => r.CanCheckOut)), own = K(on.Where(r => r.IsMine)), send = P(sending.Where(r => r.IsChange && !r.IsTaken)); var current = get.Count == 0 && on.Count > 0 && on.All(r => r.Here && r.Submitted);
        return Ui.Line(8, new MiddleText(on.Count == 0 ? "Tick files or a folder" : some ? $"{Text.Files(on.Count)} ticked, {Text.Bytes(on.Sum(r => r.Size))}" : on[0].Name, c: Ink.Dim).Grow(),
            Ui.Btn(current ? "Up to Date" : "Get Latest", () => s.Get(get), icon: current ? "check" : null).Off(get.Count == 0).Tip(current ? "Your PC already has the latest version" : $"Download the latest version from {s.Store}"),
            !s.Project.UseDrive ? null : free.Count == 0 && own.Count > 0 ? Ui.Btn("Undo Check Out", () => s.UndoCheckOut(own)).Off(s.Checking).Tip("Let other computers submit these files again") : Ui.Btn("Check Out", () => s.CheckOut(free)).Off(free.Count == 0 || s.Checking).Tip("Keep other computers from submitting these files while you work"),
            Ui.Btn("Revert…", () => s.AskRevert(back)).Off(back.Count == 0).Tip("Undo your changes and go back to the last submitted version"), Ui.Btn("Mark for Delete", () => s.Mark(del)).Off(del.Count == 0).Tip($"Delete from this PC and {s.Store} when you submit"),
            Asleep ? SignInButton() : Ui.Btn("Submit…", () => s.OpenSubmit(some ? send : null), true).Off(send.Count == 0).Tip(some ? "Submit the ticked files (Ctrl+Enter)" : "Choose files to submit (Ctrl+Enter)"));
    }
    /// Ctrl+Enter.
    public void Submit() { if (bar.Child != null && !s.Submitting && tab != Tab.History) bar.GetVisualDescendants().OfType<Press>().FirstOrDefault(b => b.Name == "Submit…")?.Do(); }
}

/// The side panel: one file, or the project as a whole until a file is picked.
sealed class Inspector : Decorator {
    readonly ProjectState s;
    public Inspector(ProjectState s, FileRow? row, bool actions) { this.s = s; Child = row == null ? Summary() : Details(row, actions); }
    Control Summary() {
        var rows = s.AllRows; long all = rows.Sum(r => r.Size), here = rows.Where(r => r.Here).Sum(r => r.Size); var away = rows.Where(r => r.State is RowState.Away or RowState.New).ToList(); var older = s.Manifest.Files.Values.Where(f => f.Trashed == null).SelectMany(f => f.Older).Sum(o => o.Size);
        Control Amount(string a, string b, IBrush? c = null) => Ui.Line(8, new Border { Width = 8, Height = 8, CornerRadius = new(2), Background = c ?? Ink.Clear, VerticalAlignment = VerticalAlignment.Center }, Ui.T(a, 12, c: Ink.Dim).Grow(), Ui.T(b, 12));
        var last = s.Manifest.Last; var gone = s.Manifest.Files.Where(f => f.Value.CanBringBack).OrderByDescending(f => f.Value.Trashed).ThenBy(f => f.Key, StringComparer.Ordinal).ToList(); var off = s.Submitting;
        return Ui.V(14, Ui.V(3, Ui.T(Text.Bytes(all), 22, FontWeight.SemiBold), Ui.T("in " + Text.Files(rows.Count), c: Ink.Dim)), new Bar(here / (double)Math.Max(1, all), Ink.Edge, 2),
            Ui.V(7, Amount("On this PC", Text.Bytes(here), Ink.Accent), Amount($"In {s.Store} only", away.Count == 0 ? "None" : $"{Text.Bytes(away.Sum(r => r.Size))}, {Text.Files(away.Count)}", Ink.Edge), Amount("Older versions", older == 0 ? "None" : Text.Bytes(older))), Ui.Rule(),
            Ui.V(3, [Ui.T("Last submit", 12, FontWeight.SemiBold), .. last == null ? new Control?[] { Ui.T("Nothing submitted yet", c: Ink.Dim) } : [last.Note.Length > 0 ? Ui.T(last.Note, wrap: true) : null, Ui.T($"{Say.Day(last.Date)}, {Text.Files(last.Files.Length)}", 12, c: Ink.Dim)]]),
            gone.Count == 0 ? null : Ui.Rule(),
            gone.Count == 0 ? null : Ui.V(8, [Ui.Line(8, Ui.T("Deleted", 12, FontWeight.SemiBold).Grow(), gone.Count > 1 ? Ui.Link("Bring Back All", () => s.BringBack([.. gone.Select(g => g.Key)])) : null),
                .. gone.Take(6).Select(g => Ui.Line(10, Ui.V(1, new MiddleText(g.Key.Split('/')[^1], 12).Tip(g.Key), Ui.T(Left(g.Value) + " left", 11, c: Ink.Dim)).Grow(), Ui.Link("Bring Back", () => s.BringBack([g.Key])))), gone.Count > 6 ? Ui.T($"{gone.Count - 6} more in History", 12, c: Ink.Dim) : null]).Off(off)).Pad(16, 16);
    }
    public static string Left(FileRecord r) => r.DaysLeft() == 1 ? "1 day" : $"{r.DaysLeft()} days";
    string By(FileRow r) => s.Manifest.LastBy(r.Path) ?? "Another computer";
    static Control Shaped(Control c, double tall) => new Shape(tall) { Child = c };
    sealed class Shape(double tall) : Decorator { protected override Size MeasureOverride(Size s) { var r = new Size(s.Width, Math.Round(s.Width * tall)); Child?.Measure(r); return r; } }
    Control Details(FileRow r, bool actions) {
        var rec = s.Manifest.Files.GetValueOrDefault(r.Known); var file = s.FileAt(r.Local); var saved = s.Picture(r.Known); Control top;
        Control Caption(string t) => Ui.T(t, 11, FontWeight.Medium, Ink.Dim).Pad(16, 0).On(Ink.Clear).Tall(26);
        if (rec != null && saved != null && r.State is RowState.Updated or RowState.Behind or RowState.Clash && File.Exists(saved)) top = Ui.V(0, Caption($"In {s.Store}, v{rec!.Rev}"), Shaped(new Preview(r.Name, null, saved), 9 / 16.0), Caption(r.State == RowState.Behind ? "On this PC, older" : "On this PC, not submitted"), Shaped(new Preview(r.Name, file, null, r.Stamp), 9 / 16.0));
        else top = Shaped(new Preview(r.Name, r.Here ? file : null, saved, r.Stamp), 19 / 30.0);
        Control Fact(string a, string b, bool dim = false) => Ui.Line(0, Ui.T(a, 12, c: Ink.Dim).Wide(76).At(v: VerticalAlignment.Top), Ui.T(b, 12, c: dim ? Ink.Dim : Ink.Text, wrap: true, select: true).Grow()); string In(string dir) => dir.Length == 0 ? s.Project.Name : dir.Replace("/", OperatingSystem.IsWindows() ? "\\" : "/"); Control Tell(string t) => Ui.T(t, wrap: true); var off = s.Submitting;
        Control?[] extra = r.State switch {
            RowState.New => [Tell($"{By(r)} submitted this file. It hasn’t been on this PC yet."), Ui.Btn("Get Latest", () => s.Get([r.Path]), true, true).Off(off)],
            RowState.Moving => [Tell($"{By(r)} {(r.Renamed ? "renamed" : "moved")} this file. Get Latest {(r.Renamed ? "gives your copy the same name" : "moves your copy to the same place")}."), Ui.Btn("Get Latest", () => s.Get([r.Path]), true, true).Off(off)],
            RowState.Moved => [Tell($"Same file, new {(r.Renamed ? "name" : "folder")}. Submit {(r.Renamed ? "renames" : "moves")} it in {s.Store} too, with all its versions. Nothing is {(s.Project.UseDrive ? "uploaded" : "copied")} again.")],
            RowState.Gone => [Tell($"{By(r)} deleted this file. Your copy is still on this PC."), Ui.V(8, Ui.Btn("Move to Recycle Bin", () => s.BinGone([r.Path]), wide: true), Ui.Btn("Keep and Add Again", () => s.KeepGone([r.Path]), wide: true)).Off(off)],
            RowState.Clash => [Tell($"{By(r)} submitted a newer version while this file was being edited here. Submit yours to make it the latest, or revert to use theirs. Theirs is kept as an older version.")], _ => [] };
        var parts = new List<Control?> { top, Ui.Rule(), Ui.V(14, [Ui.V(4, Ui.T(r.Name, 14, FontWeight.SemiBold, wrap: true, select: true), Mark.View(r, s.Store)), Ui.V(6, r.From == null ? null : r.Renamed ? Fact("Was", Moves.Leaf(r.From), true) : Fact("Was in", In(Moves.Folder(r.From)), true), Fact(r.From != null && !r.Renamed ? "Now in" : "Folder", In(r.Folder)), Fact("Size", Text.Bytes(r.Size)), r.Date is { } d ? Fact("Modified", Clock.Local(d).ToString("d MMM yyyy, ") + Clock.Local(d).ToString("t")) : null),
            .. extra, actions && r.CanRevert ? Ui.Btn("Revert…", () => s.AskRevert([r.Path]), wide: true).Off(off) : null]).Pad(16, 16) };
        if (s.Project.UseDrive && r.Submitted && r.State != RowState.Moving) { parts.Add(Ui.Rule()); parts.Add(Lock(r)); }
        if (rec is { Trashed: null } && (!rec.Deleted || rec.Older.Length > 0)) {
            parts.Add(Ui.Rule()); parts.Add(Ui.T("Versions", 12, FontWeight.SemiBold).Pad(16, 14, 16, 4)); if (!rec.Deleted) parts.Add(Version(r, rec.Rev, rec.Date, rec.Size, true, r.State is RowState.Same or RowState.Moved or RowState.Moving));
            parts.AddRange(rec.Older.Reverse().Select(o => Version(r, o.Rev, o.Date, o.Size, false, false))); parts.Add(new Border { Height = 16 });
        }
        return Ui.V(0, [.. parts]);
    }
    Control Lock(FileRow r) {
        var h = r.Holder; var c = h == null ? Ink.Dim : h.Mine ? Ink.Text : Ink.Accent; var since = ""; if (h != null) { var t = Say.Day(h.Since); since = "Since " + (t.StartsWith("Today") ? "t" + t[1..] : t); } var off = s.Checking || s.Submitting;
        return Ui.V(4, Ui.H(7, new Icon("lock", 13, c), Ui.T(h == null ? "Not checked out" : h.Mine ? "Checked out by you" : $"Checked out by {h.Name}", 12, FontWeight.SemiBold, c)),
            Ui.T(h == null ? "Check it out so no other computer can submit it while you work." : h.Mine ? $"{since}, on this PC. Other computers can’t submit it." : $"{since}. " + (r.IsChange ? "Your edits are safe here, but you can’t submit them yet." : "You can open and download it, but not submit it."), 12, c: Ink.Dim, wrap: true),
            (h == null ? Ui.Btn("Check Out", () => s.CheckOut([r.Known]), wide: true).Off(off || r.State == RowState.New) : h.Mine ? Ui.Btn("Undo Check Out", () => s.UndoCheckOut([r.Known]), wide: true).Off(off) : Ui.Btn("Take Over…", () => s.AskTakeOver([r.Known]), wide: true).Off(off)).Pad(0, 6, 0, 0)).Pad(16, 16);
    }
    Control Version(FileRow r, int rev, double date, long size, bool latest, bool here) {
        var n = s.Manifest.Submits.Find(x => x.Date == date)?.Number;
        return Ui.Line(10, Ui.T($"v{rev}", 12, FontWeight.Medium).Wide(30), Ui.V(1, Ui.T(Say.Day(date) + (n == null ? "" : $", #{n}"), 12), Ui.T(Text.Bytes(size) + (latest ? ", latest" : ""), 12, c: Ink.Dim)).Grow(),
            here ? Ui.T("On this PC", 12, c: Ink.Dim) : Ui.Link("Restore", () => s.Restore(r.Known, rev, r.State == RowState.Moved ? r.Path : null)).Off(!s.CanRestore(r.Known, rev) || s.Submitting || s.Banner?.Busy == true).Tip("Puts this version in your project folder. Nothing there is replaced.")).Pad(16, 6);
    }
}

/// Every submit, and what was in it.
sealed class History : Decorator {
    readonly ProjectState s; readonly ItemsControl list; readonly SubmitTree tree; readonly Slot title = new(), strip = new(), none = new(); readonly Control main, empty; readonly TextBox find; int? number; string? path; (Ref, int, string) shown; List<Submit> found = [];
    public string Find { get => find.Text ?? ""; set => find.Text = value; }
    sealed class Row : Border {
        readonly Border mark; readonly TextBlock num; public readonly Submit S;
        public Row(Submit s, Action act) {
            S = s; mark = new() { Width = 3 }; num = Ui.T($"#{s.Number}", w: FontWeight.SemiBold); num.TextAlignment = TextAlignment.Right; num.MinWidth = 40; var note = Ui.T(s.Note.Length == 0 ? "No note" : s.Note.ReplaceLineEndings(" "), c: s.Note.Length == 0 ? Ink.Dim : Ink.Text, wrap: true); note.MaxLines = 2; note.TextTrimming = TextTrimming.CharacterEllipsis;
            var line = Ui.Line(0, mark, num.At(v: VerticalAlignment.Top).Pad(0, 0, 12, 0), Ui.V(3, note, Ui.T($"{Say.Day(s.Date)}, {Text.Files(s.Files.Length)}", 11, c: Ink.Dim)).Grow()); Child = Ui.V(0, new Press(line, act) { Padding = new(0, 10, 8, 10), Name = $"Submit {s.Number}" }, Ui.Rule());
        }
        public bool On { set { Background = value ? Ink.Raised : Ink.Clear; mark.Background = value ? Ink.Accent : Ink.Clear; num.Foreground = value ? Ink.Accent : Ink.Dim; } }
    }
    public History(ProjectState s) {
        this.s = s; tree = new(s) { PickedChanged = p => { path = p; Render(); } };
        list = new() { ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()), ItemTemplate = new FuncDataTemplate<Submit>((x, _) => x == null ? null : new Row(x, () => { number = x.Number; path = null; Render(); }) { On = x.Number == Current?.Number }) };
        var clear = Ui.IconBtn("Clear", "x", () => find!.Text = ""); clear.IsVisible = false; find = Ui.Field("", "Find by number, note or file", t => { clear.IsVisible = t.Length > 0; Render(); }); find.Name = "find"; find.InnerRightContent = clear;
        var left = Ui.Column(find.Pad(12, 12), Ui.Rule(), none, Ui.Scroll(list).Grow()); var right = Ui.Column(title, Ui.Rule(), tree.Scroller.Grow(), strip); tree.Scroller.Padding = new(0, 6, 0, 0);
        main = new Split(left, right, false, all => Math.Min(Math.Clamp(Widths.History, 200, 420), all * 0.5), w => Widths.History = Math.Clamp(w, 200, 420), Widths.NormalPane); empty = Ui.Note("No submits yet", "Each submit is saved here with its note, so you can go back to an older version.");
    }
    Submit? Current => found.FindLast(x => x.Number == number) ?? (found.Count > 0 ? found[^1] : null) ?? s.Manifest.Last;
    public void Render() {
        var all = s.Manifest.Submits; if (all.Count == 0) { Child = empty; return; }
        Child = main; var text = Find.Trim(); var key = (new Ref(all), all.Count, text);
        if (!shown.Equals(key)) { shown = key; found = text.Length == 0 ? [.. all] : all.FindAll(x => x.Matches(text)); list.ItemsSource = Enumerable.Reverse(found).ToList(); }
        none.Show(found.Count, () => found.Count > 0 ? null : Ui.T("No submit matches. Try a number, a word from the note or a file name.", 12, c: Ink.Dim, wrap: true).Pad(16, 16)); var c = Current!; foreach (var r in list.GetVisualDescendants().OfType<Row>()) r.On = r.S.Number == c.Number;
        var f = c.Files.FirstOrDefault(x => x.Path == path) ?? c.Files.FirstOrDefault(x => x.Kind != ChangeKind.Deleted && Pictures.IsImage(x.Path)) ?? c.Files.FirstOrDefault(); tree.Set(c.Files); tree.Picked = f?.Path;
        List<string> gone = [.. c.Files.Where(x => x.Kind == ChangeKind.Deleted && s.CanBringBack(x.Path)).Select(x => x.Path)];
        title.Show((new Ref(c), gone.Count, s.Submitting), () => Ui.Line(12, Ui.V(4, Ui.T(c.Note.Length == 0 ? "No note" : c.Note, 15, FontWeight.SemiBold, c.Note.Length == 0 ? Ink.Dim : Ink.Text, true, true), Ui.T($"Submit #{c.Number}, {Clock.Local(c.Date):d MMMM yyyy} at {Clock.Local(c.Date):t}", 12, c: Ink.Dim)).Grow(),
            gone.Count > 1 ? Ui.Btn($"Bring Back {Text.Files(gone.Count)}", () => s.BringBack(gone)).Off(s.Submitting) : null).Pad(20, 14));
        strip.Show((f, c.Number, f != null && s.CanRestore(f.Path, f.Rev), gone.Count, s.Submitting, s.Banner?.Busy, f == null ? null : s.LocalOf(f)), () => f == null ? null : Strip(f));
    }
    Control Strip(SubmittedFile f) {
        var kept = s.CanRestore(f.Path, f.Rev); var back = f.Kind == ChangeKind.Deleted && s.CanBringBack(f.Path); var name = f.Path.Split('/')[^1]; var p = new Preview(name, s.LocalOf(f), Pictures.Saved(s.PictureFolder, f.Path, f.Rev), $"{f.Rev}") { Width = 192, Height = 120 };
        return Ui.V(0, Ui.Rule(), Ui.Line(16, p, Ui.V(4, Ui.T(name, 14, FontWeight.SemiBold, wrap: true), Ui.T($"Version {f.Rev}, {Text.Bytes(f.Size)}" + (f.From == null ? "" : $". {(f.Renamed ? "Was" : "Moved from")} {f.From}"), c: Ink.Dim, wrap: true),
            (back ? Ui.Btn("Bring Back", () => s.BringBack([f.Path]), true).Off(s.Submitting) : Ui.Btn($"Restore Version {f.Rev}", () => s.Restore(f.Path, f.Rev), true).Off(!kept || s.Submitting || s.Banner?.Busy == true)).Pad(0, 8, 0, 0),
            Ui.T(back ? $"Returns it to {s.Store} and your PC, with its older versions. {Inspector.Left(s.Manifest.Files[f.Path])} left." : kept ? "Goes into your project folder. Nothing there is replaced." : f.Kind == ChangeKind.Deleted ? "This file is back, or no longer kept." : "This version is no longer kept.", 11, c: Ink.Dim, wrap: true)).Grow()).Pad(16, 16).On(Ink.Panel));
    }
}
