// Runs the whole app without a window: two computers on one pretend Drive. Presses real buttons, checks what happened, and saves pictures.
// Depot.Shots <empty folder> <address of fake_drive.py> <picture> [another picture]
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Depot.App;
using Depot.Core;

var (T, drive, imgs) = (args[0], args[1], args[2..]); int bad = 0;
AppBuilder.Configure<DepotApp>().UseSkia().UseHeadless(new() { UseHeadlessDrawing = false }).WithInterFont().SetupWithoutStarting();
Dispatcher.UIThread.UnhandledException += (_, e) => { Console.WriteLine("ERROR " + e.Exception); bad++; e.Handled = true; };
var end = new CancellationTokenSource(); Dispatcher.UIThread.Post(async () => { try { await Go(); } catch (Exception e) { Console.WriteLine("ERROR " + e); bad++; } end.Cancel(); }); Dispatcher.UIThread.MainLoop(end.Token);
Console.WriteLine(bad == 0 ? "All screens passed" : $"{bad} FAILED"); Environment.Exit(bad == 0 ? 0 : 1);

void Check(bool ok, string what) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) bad++; }
async Task<bool> Until(Func<bool> f, double secs = 20) { var t = Clock.Now; while (!f()) { if (Clock.Now - t > secs) return false; await Task.Delay(30); } await Task.Delay(60); return true; }
IEnumerable<Press> All(MainWindow w) => w.GetVisualDescendants().OfType<Press>().Where(p => p.IsEffectivelyVisible);
async Task Click(MainWindow w, string name) {
    Press? P() => All(w).LastOrDefault(p => p.Name == name && p.IsEffectivelyEnabled); if (!await Until(() => P() != null, 5)) { Check(false, $"no button “{name}”"); return; } var p = P()!;
    var at = p.TranslatePoint(new(p.Bounds.Width / 2, p.Bounds.Height / 2), w)!.Value; w.MouseMove(at); w.MouseDown(at, MouseButton.Left); w.MouseUp(at, MouseButton.Left); await Task.Delay(60);
}
async Task Shot(MainWindow w, string name) { for (var i = 0; i < 4; i++) { w.CaptureRenderedFrame(); await Task.Delay(120); } using var f = w.CaptureRenderedFrame(); f?.Save(Path.Combine(T, name + ".png")); }
async Task Idle(ProjectState s) { await Task.Delay(100); Check(await Until(() => !s.Submitting && !s.Scanning && !s.Checking && s.Scanned, 40), $"{s.Project.Name} finished"); }
async Task Submit(MainWindow w, ProjectState s, string note) { s.CheckNow(); await Idle(s); s.Note = note; await Click(w, "Submit…"); await Click(w, "Submit " + Text.Files(s.ChangeRows.Count(r => !s.Excluded.Contains(r.Path) && !r.IsTaken))); await Idle(s); }

async Task Go() {
    string home = T + "/home", office = T + "/office", C = home + "/Castle", O = office + "/Castle"; void W(string f, string s) { Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, s); }
    void Pic(int i, string f) { Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.Copy(imgs[i % imgs.Length], f, true); }
    Depot.Core.Windows.LinkRoot = T + "/links"; foreach (var d in new[] { O, home + "/data/accounts", office + "/data" }) Directory.CreateDirectory(d); Json.Save(home + "/data/projects.json", new[] { new Project { Name = "Castle", Source = C } }); Json.Save(office + "/data/projects.json", new[] { new Project { Name = "Castle", Source = O } });
    var other = Guid.NewGuid().ToString(); Directory.CreateDirectory($"{home}/data/accounts/{other}"); Json.Save($"{home}/data/accounts/{other}/projects.json", Enumerable.Range(0, 12).Select(i => new { })); Json.Save(home + "/data/accounts.json", new[] { new Hub.Entry(other, "studio@example.com", 2100000000000) });
    File.WriteAllBytes((Directory.CreateDirectory(C + "/scenes").FullName) + "/castle_main.blend", new byte[3_000_000]); Pic(0, C + "/storyboard/act_1/shot_010.png"); Pic(1, C + "/storyboard/act_1/shot_020.png");
    W(C + "/scripts/setup.py", "import bpy"); W(C + "/scripts/old/old_layout.py", "old"); W(C + "/notes.txt", "n"); W(C + "/tests/light_test.txt", "l"); W(C + "/tests/clash.txt", "c");
    Widths.Load(T); Hub.Quiet = true; var hh = new Hub(home + "/data", drive, "Home PC"); var oh = new Hub(office + "/data", drive, "Office PC");
    var h = new MainWindow(hh, hh.Model(Hub.First)); h.Show(); var hs = h.Model.Selected!; await Idle(hs); Check(hs.ChangeRows.Count == 8, "8 new files are listed"); await Shot(h, "0-first");
    await Submit(h, hs, "First pass of the castle"); Check(hs.Manifest.Last?.Number == 1 && hs.Changes.Count == 0, "first submit: " + hs.Banner?.Text); await Shot(h, "0-submitted");

    var o = new MainWindow(oh, oh.Model(Hub.First)); o.Show(); var os = o.Model.Selected!; await Idle(os); Check(os.LooksEmpty, "the other PC sees an empty folder"); await Shot(o, "0-empty");
    await Click(o, "Get Latest"); await Idle(os); Check(File.Exists(O + "/scenes/castle_main.blend") && os.Changes.Count == 0, "Get Latest brings every file: " + os.Banner?.Text);
    Pic(0, O + "/storyboard/act_3/shot_040.png"); Pic(1, O + "/storyboard/act_3/shot_041.png"); File.Delete(O + "/tests/light_test.txt"); W(O + "/tests/clash.txt", "office wrote this"); await Submit(o, os, "Two more shots"); Check(os.Manifest.Last?.Number == 2, "the other PC submits: " + os.Banner?.Text);
    os.CheckOut(["scripts/setup.py", "storyboard/act_3/shot_040.png", "storyboard/act_3/shot_041.png"]); await Idle(os); Check(os.Holders.Count == 3, "3 files checked out");

    using (var f = File.Open(C + "/scenes/castle_main.blend", FileMode.Append)) f.WriteByte(1); W(C + "/scripts/setup.py", "import bpy, os"); W(C + "/scenes/gate/gate_detail.txt", "gate"); Pic(0, C + "/storyboard/act_2/shot_030.png"); W(C + "/tests/clash.txt", "mine is different"); Pic(0, C + "/storyboard/act_1/shot_020.png");
    hs.Banner = null; hs.CheckNow(); await Idle(hs); hs.CheckOut(["scenes/castle_main.blend"]); await Idle(hs); Check(hs.Fresh.Count == 2 && hs.Gone.Count == 1 && hs.ChangeRows.Any(r => r.State == RowState.Clash), "new, deleted and edited-on-both are seen");
    var v = h.Screen!; v.Picked = "storyboard/act_1/shot_020.png"; await Shot(h, "1-changes");
    await Click(h, "Files"); v.Picked = "scripts/setup.py"; await Shot(h, "2-files"); v.Picked = "storyboard/act_3/shot_040.png"; await Shot(h, "3-new"); v.Picked = "tests/light_test.txt"; await Shot(h, "4-gone"); v.Picked = "tests/clash.txt"; await Shot(h, "5-clash");

    // Columns and panels
    var table = v.Files!; var grips = h.GetVisualDescendants().OfType<Grip>().Where(g => g.IsEffectivelyVisible).ToList(); double Status() => Widths.Columns[3];
    async Task Drag(Grip g, double by) { var p = g.TranslatePoint(new(5, g.Bounds.Height / 2), h)!.Value; h.MouseDown(p, MouseButton.Left); for (var i = 1; i <= 5; i++) h.MouseMove(p + new Vector(by * i / 5, 0)); h.MouseUp(p + new Vector(by, 0), MouseButton.Left); await Task.Delay(50); }
    var statusGrip = table.GetVisualDescendants().OfType<Grip>().OrderBy(g => g.TranslatePoint(default, h)!.Value.X).Last(); var was = Status(); await Drag(statusGrip, 30); Check(Status() < was, $"dragging a column line changes its width ({was} to {Status()})");
    var sideGrip = grips.OrderBy(g => g.TranslatePoint(default, h)!.Value.X).First(); await Drag(sideGrip, 80); Check(Widths.Side == 292, $"dragging the project panel ({Widths.Side})"); await Shot(h, "5-dragged");
    { var p = sideGrip.TranslatePoint(new(5, 100), h)!.Value; for (var i = 0; i < 2; i++) { h.MouseDown(p, MouseButton.Left); h.MouseUp(p, MouseButton.Left); } } Check(Widths.Side == Widths.NormalSide, "double-click puts the width back"); Widths.Columns = [.. Columns.Normal];

    // Ticks, folders and the keyboard
    var list = table.GetVisualDescendants().OfType<ScrollViewer>().First(); Point In(double x, double y) => list.TranslatePoint(new(x, y), h)!.Value; void Tap(Point p, MouseButton b = MouseButton.Left) { h.MouseDown(p, b); h.MouseUp(p, b); }
    Tap(In(27, 15)); await Task.Delay(50); Check(table.Ticked.Count == hs.AllRows.Count, "ticking the top folder ticks everything"); Tap(In(27, 15)); await Task.Delay(50); Check(table.Ticked.Count == 0, "and unticks it");
    Tap(In(27, 45)); await Task.Delay(50); Check(table.Ticked.Count == 1, "ticking one file"); await Shot(h, "11-ticked"); Tap(In(27, 45)); Tap(In(200, 45)); await Task.Delay(50); var first = v.Picked; h.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); await Task.Delay(50); Check(v.Picked != first, $"the arrow keys move ({first} to {v.Picked})");
    Tap(In(200, 45), MouseButton.Right); await Task.Delay(200); await Shot(h, "12-menu"); h.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); await Task.Delay(100);

    await Click(h, "Changes"); h.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control); await Task.Delay(100); Check(h.TopSheet != null, "Ctrl+Enter opens the submit menu"); hs.Note = "Bigger gate"; h.TopSheet?.Close(); await Click(h, "Submit…"); await Shot(h, "6-submit"); h.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); await Task.Delay(60); Check(h.TopSheet == null, "Esc closes it");
    await Click(h, "History"); v.HistoryTab!.Find = "#1"; await Shot(h, "7-find"); v.HistoryTab.Find = "zzz"; await Shot(h, "7-none"); v.HistoryTab.Find = ""; await Shot(h, "7-history");
    h.ShowAccount(); await Task.Delay(200); await Shot(h, "8-computers"); h.TopSheet!.Close(); h.ShowAccounts(); await Shot(h, "9-accounts"); h.TopSheet!.Close();
    h.Edit(hs.Project); await Shot(h, "13-settings"); h.GetVisualDescendants().OfType<ScrollViewer>().Last(x => x.Extent.Height > x.Viewport.Height + 50 && x.Viewport.Width > 400).Offset = new(0, 999); await Shot(h, "13-settings-end"); h.TopSheet!.Close(); h.Edit(new()); await Task.Delay(400); await Shot(h, "14-new"); h.TopSheet!.Close();
    await Click(h, "Files"); v.Picked = "notes.txt"; h.Width = 980; h.Height = 700; await Shot(h, "10-narrow"); h.Width = 1240; h.Height = 780;

    // Revert, delete, bring back, older versions
    v.Picked = "storyboard/act_1/shot_020.png"; await Click(h, "Revert…"); await Shot(h, "15-revert"); await Click(h, "Revert 1 file"); await Shot(h, "16-ask"); await Click(h, "Revert"); await Idle(hs); Check(hs.ChangeRows.All(r => r.Path != "storyboard/act_1/shot_020.png"), "revert: " + hs.Banner?.Text);
    v.Picked = "notes.txt"; await Click(h, "Mark for Delete"); await Idle(hs); await Submit(h, hs, "Bigger gate"); Check(hs.Manifest.Files["notes.txt"].Deleted && !File.Exists(C + "/notes.txt"), "a marked file is deleted: " + hs.Banner?.Text); Check(hs.ChangeRows.Any(r => r.Path == "scripts/setup.py" && r.IsTaken), "a file the other PC has stays behind");
    v.Picked = null; await Click(h, "Files"); await Shot(h, "17-deleted"); await Click(h, "Bring Back All"); await Idle(hs); Check(File.Exists(C + "/notes.txt"), "bring back: " + hs.Banner?.Text);
    hs.Restore("scenes/castle_main.blend", 1); await Until(() => hs.Banner?.Busy != true); Check(Directory.GetFiles(C + "/scenes").Length == 2, "restore an older version: " + hs.Banner?.Text);
    hs.AskTakeOver(["scripts/setup.py"]); await Shot(h, "18-take"); await Click(h, "Take Over"); await Idle(hs); Check(hs.Holders["scripts/setup.py"].Mine, "take over");
    hs.RemoveFromWorkspace([.. hs.AllRows.Where(r => r.Path == "storyboard/act_1/shot_010.png")]); await Click(h, "Remove from This PC"); await Idle(hs); Check(!File.Exists(C + "/storyboard/act_1/shot_010.png") && hs.AllRows.Any(r => r.State == RowState.Away), "remove from workspace: " + hs.Banner?.Text);

    // Moved and renamed files, on both computers
    os.CheckNow(); await Idle(os); os.Get([.. os.Fresh]); await Idle(os); Directory.CreateDirectory(C + "/final/boards"); File.Move(C + "/storyboard/act_1/shot_020.png", C + "/final/boards/shot_020.png"); File.Move(C + "/storyboard/act_2/shot_030.png", C + "/final/boards/shot_030.png"); File.Move(C + "/scripts/old/old_layout.py", C + "/scripts/old/layout_v1.py"); hs.Banner = null; hs.CheckNow(); await Idle(hs);
    Check(hs.ChangeRows.Count(r => r.State == RowState.Moved) == 3, "moved files are listed once"); Check(hs.AllRows.All(r => r.Path != "storyboard/act_1/shot_020.png") && hs.AllRows.Count == hs.Manifest.Files.Count(f => !f.Value.Deleted) + hs.ChangeRows.Count(r => r.State == RowState.Added), "and not in the old place too"); await Click(h, "Changes"); v.Picked = "final/boards/shot_020.png"; await Shot(h, "30-moved"); v.Picked = "scripts/old/layout_v1.py"; await Shot(h, "31-renamed"); await Click(h, "Submit…"); await Shot(h, "32-submit"); h.TopSheet?.Close();
    hs.AskRevert(["scripts/old/layout_v1.py"]); await Task.Delay(100); Check(File.Exists(C + "/scripts/old/layout_v1.py") && h.TopSheet != null, "revert opens for a renamed file"); await Shot(h, "33-revert"); await Click(h, "Revert 1 file"); await Shot(h, "33-ask"); await Click(h, "Revert"); await Idle(hs); Check(File.Exists(C + "/scripts/old/old_layout.py") && !File.Exists(C + "/scripts/old/layout_v1.py"), "revert puts the name back: " + hs.Banner?.Text);
    File.Move(C + "/scripts/old/old_layout.py", C + "/scripts/old/layout_v1.py"); hs.CheckNow(); await Idle(hs); hs.Excluded = new(hs.ChangeRows.Where(r => r.State != RowState.Moved).Select(r => r.Path), SamePath.Is); await Submit(h, hs, "Tidied the boards"); Check(hs.Manifest.Last!.Files.Count(f => f.From != null) == 3, "the moves are submitted: " + hs.Banner?.Text);
    await Click(h, "History"); await Shot(h, "34-history"); await Click(h, "Changes"); os.CheckNow(); await Idle(os); Check(os.Moving.Count == 3 && os.Gone.Count == 0, "the other PC sees 3 moved files"); await Click(o, "Changes"); await Shot(o, "35-in-drive"); await Click(o, "Show in Files"); o.Screen!.Picked = "final/boards/shot_020.png"; await Shot(o, "36-details");
    await Click(o, "Changes"); await Click(o, "Get Latest"); await Idle(os); Check(File.Exists(O + "/final/boards/shot_020.png") && !File.Exists(O + "/storyboard/act_1/shot_020.png") && os.Moving.Count == 0, "and its copies move too: " + os.Banner?.Text); await Click(h, "Files");

    // The same path on every PC
    h.Model.Commit(hs.Project with { SamePath = true }); await Idle(hs); Check(File.Exists(T + "/links/Castle/notes.txt") && Path.GetFullPath(hs.Root) == Path.GetFullPath(T + "/links/Castle"), "the shared path leads to the project"); await Shot(h, "19-linked"); h.Model.Commit(hs.Project with { SamePath = false }); await Idle(hs); Check(!Directory.Exists(T + "/links/Castle") && File.Exists(C + "/notes.txt"), "and turning it off leaves the files alone");
    // A fresh start, and a project in a folder instead of Drive
    var nh = new Hub(T + "/new", drive, "New PC", false); var n = new MainWindow(nh, nh.Model(Hub.First)); n.Show(); await Shot(n, "20-welcome"); n.ShowAccount(); await Shot(n, "21-key"); n.TopSheet!.Close(); W(T + "/plain/a.txt", "a"); Directory.CreateDirectory(T + "/store");
    n.Model.Commit(new() { Name = "Plain", Source = T + "/plain", Destination = T + "/store", UseDrive = false }); var ns = n.Model.Selected!; await Idle(ns); await Submit(n, ns, "To a folder"); Check(File.Exists(T + "/store/Plain/Current/a.txt"), "submit to a folder: " + ns.Banner?.Text); await Shot(n, "22-folder");
    await Task.Delay(1200); var before = ns.Changes.Count; W(T + "/plain/b.txt", "b"); Check(await Until(() => ns.Changes.Count > before, 12), "a new file shows up by itself"); Check(File.Exists(home + "/data/projects.json") && Json.Load<List<Project>>(home + "/data/projects.json")![0].HasSubmitted, "the project list is saved");
}
