using Avalonia.Threading;
using Depot.Core;

namespace Depot.App;

/// New: from another computer, never on this PC. Gone: deleted by another computer. Clash: edited here and on another computer. Behind: an earlier version than the one in Drive.
/// Moved: in another place than at the last submit. Moving: another computer moved it, and it still has to move here.
/// Missing: gone from the PC but not marked. Away: removed from the workspace. The order is the one used when sorting by status.
enum RowState { New, Moving, Gone, Added, Updated, Moved, Clash, Behind, Marked, Missing, Away, Same }

sealed record FileRow(string Path, long Size, double? Date, RowState State, bool Here, Holder? Holder = null, string? From = null) {
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
    public string Folder => Path.LastIndexOf('/') is var i and > 0 ? Path[..i] : "";
    /// The path it had at the last submit, which its history and check out belong to.
    public string Known => State == RowState.Moved ? From ?? Path : Path;
    /// Where the file is on this PC.
    public string Local => State == RowState.Moving ? From ?? Path : Path;
    public bool Renamed => Moves.IsRename(From, Path);
    public bool Submitted => State is not (RowState.Added or RowState.Gone);
    public bool IsTaken => Holder is { Mine: false };
    public bool IsMine => Holder is { Mine: true };
    public bool IsChange => State is not (RowState.New or RowState.Moving or RowState.Gone or RowState.Away or RowState.Same);
    public bool CanCheckOut => Holder == null && Submitted && State is not (RowState.New or RowState.Moving);
    public bool CanGet => State is RowState.Behind or RowState.Missing or RowState.Away or RowState.New or RowState.Moving;
    public bool CanRevert => State is RowState.Moved or RowState.Updated or RowState.Clash or RowState.Behind or RowState.Missing or RowState.Marked;
    public bool CanRemove => State is RowState.Same or RowState.Missing or RowState.New;
    public bool CanMark => Submitted && State is not (RowState.Marked or RowState.Missing or RowState.New or RowState.Moved or RowState.Moving) && !IsTaken;
    public bool IsDelete => State is RowState.Missing or RowState.Marked;
    public string Stamp => $"{Size}/{Date}";
}

sealed record Banner(string Text, bool IsError = false, bool Busy = false, IReadOnlyList<string>? Detail = null);

static class Say {
    public static string Day(double t) { var d = Clock.Local(t); return d.Date == DateTime.Today ? "Today, " + d.ToString("t") : d.ToString("d MMM yyyy"); }
    /// "from act_1", or "was notes.txt". The whole old folder when `full`.
    public static string? Trail(string? from, string path, string root, bool full = false) {
        if (from == null) return null; if (Moves.IsRename(from, path)) return "was " + Moves.Leaf(from);
        var dir = Moves.Folder(from); return "from " + (dir.Length == 0 ? root : full ? dir : Moves.Leaf(dir));
    }
    /// "2 updated, 1 deleted"
    public static string Tally(IReadOnlyCollection<FileRow> rows) {
        int N(params RowState[] s) => rows.Count(r => s.Contains(r.State));
        return string.Join(", ", new[] { (N(RowState.Added), "added"), (N(RowState.Updated, RowState.Behind, RowState.Clash), "updated"), (rows.Count(r => r.State == RowState.Moved && !r.Renamed), "moved"), (rows.Count(r => r.State == RowState.Moved && r.Renamed), "renamed"), (N(RowState.Missing, RowState.Marked), "deleted") }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1} {x.Item2}"));
    }
}

/// Tells when anything in the project folder changes, once things have been quiet for a moment.
sealed class FolderWatcher : IDisposable {
    FileSystemWatcher? w; readonly DispatcherTimer later; readonly string folder; double first;
    public FolderWatcher(string folder, Action changed) {
        this.folder = folder; later = new() { Interval = TimeSpan.FromSeconds(0.8) }; later.Tick += (_, _) => { later.Stop(); first = 0; changed(); }; Start();
    }
    void Start() {
        try {
            w = new(folder) { IncludeSubdirectories = true, InternalBufferSize = 64 << 10, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            w.Changed += Hit; w.Created += Hit; w.Deleted += Hit; w.Renamed += Hit; w.Error += (_, _) => Dispatcher.UIThread.Post(() => { w?.Dispose(); w = null; Hit(null, null); if (Directory.Exists(folder)) Start(); }); w.EnableRaisingEvents = true;
        } catch (Exception e) when (e is ArgumentException or IOException or PlatformNotSupportedException or UnauthorizedAccessException) { w?.Dispose(); w = null; }
    }
    int waiting;
    void Hit(object? s, FileSystemEventArgs? e) {
        if (Interlocked.Exchange(ref waiting, 1) == 1) return;
        Dispatcher.UIThread.Post(() => { waiting = 0; if (first == 0) first = Clock.Now; if (Clock.Now - first < 5) later.Stop(); later.Start(); }, DispatcherPriority.Background);
    }
    public void Dispose() { w?.Dispose(); w = null; later.Stop(); }
}

/// One project: what changed in it, and everything that can be done with its files.
sealed class ProjectState {
    /// Something on screen is out of date. Progress has its own, as it comes many times a second.
    public event Action? Changed, Progressed;
    /// The screen should open the submit or revert menu, or ask about taking over or removing files.
    public Action<IReadOnlyCollection<string>> AskRevert = _ => { }, AskTakeOver = _ => { }, AskRemove = _ => { }; public Action AskSubmit = () => { };
    public Project Project; public List<Change> Changes = []; public Manifest Manifest = new(); public HashSet<string> Excluded = new(SamePath.Is); public string Note = "";
    public string? Problem; public bool Scanning, Scanned, Submitting, Checking, MissingIsFine, KeepOut; public SubmitProgress? Progress; public string Verb = "";
    public Dictionary<string, Holder> Holders = []; public List<string> Fresh = []; public List<Change> Gone = [], Moving = [];
    Banner? banner; public Banner? Banner { get => banner; set { banner = value; Tell(); } }

    readonly HashCache cache = new(); readonly AwayList away, marks; readonly SeenList seen; readonly DriveAccount account; readonly string folder; readonly Hub hub;
    FolderWatcher? watcher; bool rescan, gone; HashSet<string> held = new(SamePath.Is), awayPaths; readonly HashSet<string> pictured = []; HashSet<string>? ticksBefore; CancellationTokenSource stop = new(); DriveEngine? engine; double lastSync; List<FileRow>? all;
    public Action Persist = () => { };

    public ProjectState(Project p, DriveAccount account, string folder, Hub hub) {
        Project = p; this.account = account; this.folder = folder; this.hub = hub; string F(string n) => Path.Combine(folder, $"{n}-{p.Id}.json");
        away = new(F("away")); marks = new(F("marked")); seen = new(F("seen")); awayPaths = away.Paths; Watch();
    }
    void Tell() { all = some = null; same = null; Changed?.Invoke(); }
    DriveEngine Drive => engine ??= new(Project, account.Api, folder, account.Fleet, seen);
    /// Call when the project's settings or the sign-in changed.
    public void Reset() { engine = null; Holders = []; lastSync = 0; }
    public void Close() { gone = true; watcher?.Dispose(); }
    void Watch() { watcher?.Dispose(); watcher = new(Project.Source, Refresh); }

    // MARK: What the screens show

    /// Short name for where submits go.
    public string Store => Project.UseDrive ? "Drive" : "submit folder";
    public string StoreShort => Project.UseDrive ? "Drive" : "store";
    /// Where other apps should open the project from: the shared path when that is switched on.
    public string Root => Project.SamePath && Core.Windows.IsLinked(Project.Name, Project.Source) ? Core.Windows.LinkFor(Project.Name) : Project.Source;
    public string FileAt(string path) => Engine.Where(Project.Source, path);
    public string OpenAt(string path) => Engine.Where(Root, path);
    public string PictureFolder => Path.Combine(folder, "pictures", Project.Id.ToString());
    public string? Picture(string path) => Manifest.Files.TryGetValue(path, out var r) ? Pictures.Saved(PictureFolder, path, r.Rev) : null;
    /// The file on this PC, while it still is that version.
    public string? LocalOf(SubmittedFile f) => Manifest.Files.TryGetValue(f.Path, out var r) && r.Rev == f.Rev && !r.Deleted && (same ??= new(AllRows.Where(x => x.State == RowState.Same).Select(x => x.Path), SamePath.Is)).Contains(f.Path) ? FileAt(f.Path) : null;
    HashSet<string>? same;
    public bool IsAway(string path) => awayPaths.Contains(path);
    public bool IsTaken(string path) => Holders.TryGetValue(path, out var h) && !h.Mine;
    public bool CanBringBack(string path) => Manifest.Files.TryGetValue(path, out var r) && r.CanBringBack;
    public bool CanRestore(string path, int rev) => Project.UseDrive ? DriveEngine.DriveID(path, rev, Manifest) != null : new Engine(Project).Location(path, rev, Manifest) != null;
    public List<FileRow> ChangeRows => some ??= Keep(ref lastSome, [.. Changes.Select(c => new FileRow(c.Path, c.Size, c.Modified, c.From != null ? RowState.Moved : c.Kind switch { ChangeKind.Added => RowState.Added, ChangeKind.Updated => c.Behind ? RowState.Behind : c.Clash ? RowState.Clash : RowState.Updated, _ => c.Marked ? RowState.Marked : RowState.Missing }, c.Here, c.Kind == ChangeKind.Added ? null : Holders.GetValueOrDefault(c.From ?? c.Path), c.From))]);
    List<FileRow>? some, lastSome, lastAll;
    /// The same list as before when nothing in it is different, so the screens know there is nothing to redraw.
    static List<FileRow> Keep(ref List<FileRow>? last, List<FileRow> now) => last != null && last.SequenceEqual(now) ? last : last = now;
    public List<FileRow> AllRows { get {
        if (all != null) return all;
        var fresh = new HashSet<string>(Fresh, SamePath.Is); List<FileRow> r = [.. ChangeRows, .. Gone.Select(g => new FileRow(g.Path, g.Size, g.Modified, RowState.Gone, true)), .. Moving.Select(g => new FileRow(g.Path, g.Size, g.Modified, RowState.Moving, true, Holders.GetValueOrDefault(g.Path), g.From))]; var had = r.SelectMany(x => new[] { x.Path, x.Known }).ToHashSet(SamePath.Is);
        foreach (var (p, f) in Manifest.Files) if (!f.Deleted && !had.Contains(p)) { var n = fresh.Contains(p); var a = awayPaths.Contains(p); r.Add(new(p, f.Size, f.Mtime / 1e9, n ? RowState.New : a ? RowState.Away : RowState.Same, !a && !n, Holders.GetValueOrDefault(p))); }
        return all = Keep(ref lastAll, r);
    } }
    /// Every submitted file is gone from the PC: more likely a new or cleared folder than a real delete.
    public bool LooksEmpty { get {
        if (MissingIsFine || Problem != null) return false;
        var live = Manifest.Files.Count(f => !f.Value.Deleted && !awayPaths.Contains(f.Key)); var missing = Changes.Count(c => c.Kind == ChangeKind.Deleted && !c.Marked);
        // New files next to ones kept only in Drive are just new files.
        return (missing > 0 || awayPaths.Count == 0) && live > 0 && missing + Fresh.Count >= live;
    } }
    /// "Office PC", when all of these came from one computer.
    public string? SourceOf(IEnumerable<string> paths) {
        var left = new HashSet<string>(paths, SamePath.Is); var names = new HashSet<string>();
        foreach (var s in Enumerable.Reverse(Manifest.Submits)) { if (left.Count == 0) break; var n = left.Count; foreach (var f in s.Files) left.Remove(f.Path); if (left.Count < n) names.Add(s.By ?? ""); }
        return names.Count == 1 && names.First().Length > 0 ? names.First() : null;
    }
    /// The project folder itself was removed, but the place it was in still exists.
    public bool CanRemakeFolder => !Directory.Exists(Project.Source) && Path.GetDirectoryName(Project.Source) is { } d && Directory.Exists(d);
    public void RemakeFolder() { try { Directory.CreateDirectory(Project.Source); Watch(); CheckNow(); } catch (Exception e) { Fail(e); } }
    public void NewSettings(Project p) { Project = p; Reset(); Watch(); Refresh(); }

    // MARK: Checking

    public void CheckNow() { lastSync = 0; _ = Go(); async Task Go() { if (Project.UseDrive) await account.Look(true); Refresh(); } }
    public async void Refresh() {
        if (Submitting || gone) return;
        if (Scanning) { rescan = true; return; }
        Scanning = true; Tell(); Scan? s = null; Exception? bad = null;
        try {
            HashSet<string> hidden = away.Paths, marked = marks.Paths;
            if (Project.UseDrive) {
                var e = Drive;
                if (account.Status == SignIn.Connected && Clock.Now - lastSync > 50) {
                    // Being offline or signed out is fine here: the last known history is used.
                    try { await e.Sync(); lastSync = Clock.Now; } catch (DriveError x) { account.Note(x); }
                    await account.Look();
                }
                Holders = await account.Fleet.Holders(Project.Name); s = await e.Changes(cache, hidden, marked);
            } else { var e = new Engine(Project, seen); s = await Task.Run(() => e.Changes(cache, hidden, marked)); }
        } catch (Exception e) { account.Note(e); bad = e; }
        Scanning = false;
        if (!Submitting && s != null) {
            Changes = s.Changes; Manifest = s.Manifest; Fresh = s.Fresh; Gone = s.Gone; Moving = s.Moving; Problem = null; Scanned = true;
            // Files that came back some other way are no longer "in Drive only".
            Quietly(() => { away.Insert(Manifest.Follow(away.Paths)); var a = away.Paths; away.Remove(a.Where(p => !Manifest.IsLive(p) || File.Exists(FileAt(p)))); marks.Remove(marks.Paths.Where(p => !Manifest.IsLive(p))); }); awayPaths = away.Paths;
            // Older versions are unticked once, so a submit doesn't put them back by accident.
            var wait = Changes.Where(c => c.Behind || c.Clash).Select(c => c.Path).ToHashSet(SamePath.Is); Excluded.UnionWith(wait.Except(held, SamePath.Is)); held = wait; Excluded.IntersectWith(Changes.Select(c => c.Path));
            SavePictures();
        } else if (!Submitting && bad != null) { Changes = []; Fresh = []; Gone = []; Moving = []; Problem = Text.Say(bad); }
        Tell();
        if (rescan) { rescan = false; Refresh(); }
    }
    static void Quietly(Action f) { try { f(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    void Fail(Exception e) => Banner = new(Text.Say(e), e is not OperationCanceledException);
    bool Try(Action f) { try { f(); return true; } catch (Exception e) when (e is IOException or UnauthorizedAccessException or DepotError) { Fail(e); return false; } }

    /// Keeps a small picture of each submitted version, so an edited file can be compared with it later.
    void SavePictures() {
        var changed = new HashSet<string>(Changes.Select(c => c.Path).Concat(Fresh).Concat(Moving.Select(c => c.Path)), SamePath.Is); string to = PictureFolder, source = Project.Source;
        var list = Manifest.Files.Where(f => !f.Value.Deleted && !changed.Contains(f.Key) && !awayPaths.Contains(f.Key) && Pictures.IsVisual(f.Key) && !pictured.Contains($"{f.Key}|{f.Value.Rev}")).Take(200).Select(f => (Path: f.Key, f.Value.Rev)).ToList();
        foreach (var f in list) pictured.Add($"{f.Path}|{f.Rev}");
        list.RemoveAll(f => File.Exists(Pictures.Saved(to, f.Path, f.Rev)));
        if (list.Count > 0) Task.Run(() => { try { Pictures.Save(list, source, to); } catch (Exception) { } });
    }

    // MARK: Long work, one at a time

    Action<SubmitProgress> Reporter() { double last = 0; return p => { var now = Clock.Now; if (now - Volatile.Read(ref last) < 0.07) return; Volatile.Write(ref last, now); Dispatcher.UIThread.Post(() => { if (Submitting) { Progress = p; Progressed?.Invoke(); } }); }; }
    async Task Busy(string verb, Func<CancellationToken, Action<SubmitProgress>, Task> work) {
        if (Submitting) return;
        Submitting = true; stop = new(); Verb = verb; Progress = null; Banner = null;
        try { using var awake = Core.Windows.StayAwake("Depot is " + verb.ToLowerInvariant()); await work(stop.Token, Reporter()); }
        catch (Exception e) { account.Note(e); Fail(e); }
        awayPaths = away.Paths; Submitting = false; Progress = null; Tell(); Refresh();
    }
    public void Cancel() => stop.Cancel();

    /// Opens the submit menu for some files only, or for every change.
    public void OpenSubmit(IReadOnlyCollection<string>? paths = null) {
        if (paths is { Count: > 0 }) { ticksBefore = Excluded; Excluded = new(Changes.Select(c => c.Path).Except(paths, SamePath.Is), SamePath.Is); }
        AskSubmit();
    }
    public void SubmitClosed() { if (ticksBefore != null) { Excluded = ticksBefore; ticksBefore = null; } }

    public async void Submit() {
        var files = Changes.Where(c => !Excluded.Contains(c.Path) && !IsTaken(c.From ?? c.Path) && !IsTaken(c.Path)).ToList(); var text = Note.Trim(); if (files.Count == 0) return;
        await Busy(files.All(f => f.From != null) ? "Moving" : files.Any(f => f.From != null) ? "Submitting" : Project.UseDrive ? "Uploading" : "Copying", async (halt, show) => {
            SubmitOutcome o;
            if (Project.UseDrive) { try { o = await Drive.Submit(files, text, KeepOut, progress: show, stop: halt); } finally { account.Check(); } }
            else { var e = new Engine(Project, seen); var by = hub.Computer; o = await Task.Run(() => e.Submit(files, text, by, progress: show, cancelled: () => halt.IsCancellationRequested)); }
            MissingIsFine = false; var detail = o.Failures.Select(f => $"{f.Path}: {f.Message}").ToList(); var clean = o.Failures.Count == 0 && !o.Cancelled;
            if (o.Submit is { } s) {
                if (!Project.HasSubmitted) { Project = Project with { HasSubmitted = true, DriveAccount = Project.UseDrive ? account.Email : null }; engine = null; Persist(); }
                if (clean) Note = "";
                var n = Text.Files(s.Files.Length); Banner = clean ? new($"Submit #{s.Number} done, {n}." + (s.Files.All(f => f.From != null) ? " Nothing had to be uploaded." : Project.UseDrive ? " Uploaded and checked." : "")) : new((o.Cancelled ? "Stopped. " : "") + $"{n} submitted. The rest are still listed below.", o.Failures.Count > 0, Detail: detail);
            } else if (o.Cancelled) Banner = new("Stopped. Nothing was submitted."); else if (detail.Count > 0) Banner = new("Nothing was submitted.", true, Detail: detail);
        });
    }
    async void Run(string verb, IReadOnlyCollection<string> paths, Func<DriveEngine, List<string>, CancellationToken, Action<SubmitProgress>, Task<TransferOutcome>> drive, Func<Engine, List<string>, Action<SubmitProgress>, Task<TransferOutcome>> plain, Func<int, string> done) {
        var list = paths.ToList(); if (list.Count == 0) return;
        await Busy(verb, async (halt, show) => {
            var o = Project.UseDrive ? await drive(Drive, list, halt, show) : await Task.Run(() => Halt.With(halt, () => plain(new(Project, seen), list, show)));
            Banner = new(o.Done.Count == 0 ? o.Cancelled ? "Stopped." : "Nothing was changed." : (o.Cancelled ? "Stopped. " : "") + done(o.Done.Count), o.Failures.Count > 0, Detail: [.. o.Failures.Select(f => $"{f.Path}: {f.Message}")]);
        });
    }

    // MARK: Get Latest, Remove from Workspace, Mark for Delete

    public void Get(IReadOnlyCollection<string> paths) => Run("Downloading", paths, (d, p, s, r) => d.Get(p, away, progress: r, stop: s), (e, p, r) => e.Get(p, away, progress: r), n => $"Latest version of {Text.Files(n)} is on your PC.");
    public void KeepOnlyStored(IReadOnlyCollection<string> paths) => Run("Checking", paths, (d, p, s, r) => d.KeepOnlyInDrive(p, away, progress: r, stop: s), (e, p, r) => Task.FromResult(e.KeepOnlyStored(p, away, progress: r)), n => $"{Text.Files(n)} removed from this PC and kept in {Store}. Empty the Recycle Bin to free the space.");
    /// Undoes a submitted delete, in the submit location and on this PC.
    public void BringBack(IReadOnlyCollection<string> paths) => Run("Bringing back", paths, (d, p, s, r) => d.BringBack(p, away, progress: r, stop: s), (e, p, r) => e.BringBack(p, away, r), n => $"{Text.Files(n)} brought back to {Store} and your PC.");
    /// Puts files back to their last submitted version. Edited files go to the Recycle Bin.
    public void Revert(IReadOnlyCollection<string> paths) {
        if (Submitting || !Try(() => marks.Remove(paths))) return;
        var moves = Changes.Where(c => c.From != null && paths.Contains(c.Path)).ToList(); var rest = paths.Except(moves.Select(c => c.Path)).ToList(); var local = new Engine(Project, seen);
        async Task<TransferOutcome> Both(Func<Task<TransferOutcome>> get) { var back = await Task.Run(() => local.MoveBack(moves)); if (rest.Count == 0) return back; var o = await get(); o.Done.AddRange(back.Done); o.Failures.AddRange(back.Failures); return o; }
        Run("Reverting", paths, (d, _, s, r) => Both(() => d.Get(rest, away, replace: true, progress: r, stop: s)), (e, _, r) => Both(() => e.Get(rest, away, true, progress: r)), n => rest.Count == 0 ? $"{Text.Files(n)} back in the old place." : $"{Text.Files(n)} back to the last submitted version.");
    }
    /// Nothing is deleted until the next submit.
    public void Mark(IReadOnlyCollection<string> paths) { if (Try(() => marks.Insert(paths))) { Excluded.ExceptWith(paths); Refresh(); } }
    /// Files already missing need no confirming: there is no local copy to remove.
    public void RemoveFromWorkspace(IReadOnlyCollection<FileRow> rows) {
        var missing = rows.Where(r => r.State is RowState.Missing or RowState.New).Select(r => r.Path).ToList();
        if (missing.Count > 0 && Try(() => away.Insert(missing))) { awayPaths = away.Paths; Refresh(); }
        var here = rows.Where(r => r.State == RowState.Same).Select(r => r.Path).ToList(); if (here.Count > 0) AskRemove(here);
    }

    // MARK: Other computers

    public void CheckOut(IReadOnlyCollection<string> paths, bool takeOver = false) => WithFleet((takeOver ? "Taking over " : "Checking out ") + Text.Files(paths.Count) + "…", paths, async (f, name) => {
        var no = await f.CheckOut(paths, name, takeOver); if (no.Count == 0) return null;
        return no.Count == 1 ? $"{no.Values.First()} already has “{no.Keys.First().Split('/')[^1]}” checked out." : $"{Text.Files(no.Count)} are already checked out on another computer.";
    });
    public void UndoCheckOut(IReadOnlyCollection<string> paths) => WithFleet("Undoing check out…", paths, async (f, name) => { await f.UndoCheckOut(paths, name); return null; });
    async void WithFleet(string text, IReadOnlyCollection<string> paths, Func<Fleet, string, Task<string?>> work) {
        if (!Project.UseDrive || paths.Count == 0 || Checking) return;
        Checking = true; Banner = new(text, Busy: true); var f = account.Fleet; Banner? end = null;
        try { if (await work(f, Project.Name) is { } m) end = new(m, true); } catch (Exception e) { account.Note(e); end = new(Text.Say(e), true); }
        Holders = await f.Holders(Project.Name); Checking = false; Banner = end;
    }
    /// For files another computer deleted.
    public async void BinGone(IReadOnlyCollection<string> paths) { try { await Task.Run(() => { foreach (var p in paths) Core.Windows.Recycle(FileAt(p)); }); } catch (Exception e) { Fail(e); } Refresh(); }
    public void KeepGone(IReadOnlyCollection<string> paths) { if (Try(() => seen.Forget(paths))) Refresh(); }

    /// `at`: where the file is now, when it was moved but not submitted yet.
    public async void Restore(string path, int rev, string? at = null) {
        Banner = new($"Downloading “{path.Split('/')[^1]}”…", Busy: true);
        try {
            var e = new Engine(Project); var f = Project.UseDrive ? await Drive.Restore(path, rev, at) : await Task.Run(() => e.Restore(path, rev, at));
            Banner = new($"Restored as “{Path.GetFileName(f)}”."); if (!Hub.Quiet) Core.Windows.Show(f);
        } catch (Exception e) { account.Note(e); Fail(e); }
    }
}

/// One Google account's projects.
sealed class AppModel {
    public readonly string Id; public readonly DriveAccount Account; public readonly List<ProjectState> Projects = []; public Guid? Selection; public string? LoadError; public event Action? Changed; readonly string file, folder; readonly Hub hub;
    public AppModel(string id, string folder, Hub hub, ClientKey? key = null) {
        Id = id; this.folder = folder; this.hub = hub; Directory.CreateDirectory(folder); Account = new(id, folder, hub, key); file = Path.Combine(folder, "projects.json");
        if (File.Exists(file)) { if (Json.Load<List<Project>>(file) is { } p) Projects.AddRange(p.Select(Make)); else LoadError = $"Your project list couldn’t be read, so it was left alone: {file}"; }
        Selection = Projects.FirstOrDefault()?.Project.Id;
        Account.Reopened += () => { foreach (var p in Projects) { p.Reset(); p.Refresh(); } };
        foreach (var p in Projects) Relink(p, null);
        RefreshAll();
    }
    ProjectState Make(Project p) { var s = new ProjectState(p, Account, folder, hub) { Persist = Save }; s.Changed += () => Changed?.Invoke(); return s; }
    public ProjectState? Selected => Projects.FirstOrDefault(p => p.Project.Id == Selection);
    public void Select(ProjectState p) { Selection = p.Project.Id; Changed?.Invoke(); }
    public void RefreshAll() { foreach (var p in Projects) p.Refresh(); }
    public void Save() { if (LoadError == null) try { Json.Save(file, Projects.Select(p => p.Project).ToList()); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (Selected is { } s) s.Banner = new("The project list couldn’t be saved: " + Text.Say(e), true); } }
    public void Commit(Project p) {
        var s = Projects.FirstOrDefault(x => x.Project.Id == p.Id); var before = s?.Project;
        if (s != null) s.NewSettings(p); else { s = Make(p); Projects.Add(s); Selection = p.Id; }
        Relink(s, before); Save(); if (before == null) s.Refresh(); Changed?.Invoke();
    }
    /// Keeps the shared path in step with the project's settings.
    static void Relink(ProjectState s, Project? before) {
        try {
            if (before is { SamePath: true } && (!s.Project.SamePath || before.Name != s.Project.Name) && Core.Windows.IsLinked(before.Name, before.Source)) Core.Windows.Unlink(before.Name);
            if (s.Project.SamePath && Directory.Exists(s.Project.Source)) Core.Windows.Link(s.Project.Name, s.Project.Source);
        } catch (Exception e) { s.Banner = new("The shared path couldn’t be set up: " + Text.Say(e), true); }
    }
    /// Only forgets the project. Files on the PC and in Drive are untouched.
    public void Forget(ProjectState s) {
        try { if (s.Project.SamePath && Core.Windows.IsLinked(s.Project.Name, s.Project.Source)) Core.Windows.Unlink(s.Project.Name); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        s.Close(); Projects.Remove(s); if (Selection == s.Project.Id) Selection = Projects.FirstOrDefault()?.Project.Id;
        Save(); Changed?.Invoke();
    }
}

enum SignIn { NoKey, SignedOut, Waiting, Connected, Expired }

/// The Google sign-in. It is kept scrambled by Windows, so only this user on this PC can read it.
sealed class DriveAccount {
    sealed record Saved(ClientKey Key, string? Refresh = null, string? Email = null, string? SignIn = null);
    /// Something to show changed. Reopened: possibly another Google account.
    public event Action? Changed, Reopened;
    public SignIn Status { get; private set; } public DriveAccountInfo? Info { get; private set; } public string? Message; public bool Closing { get; private set; } public DriveApi Api { get; private set; } public Fleet Fleet { get; private set; } public List<Computer> Computers { get; private set; } = [];
    /// The screen should come forward with the account sheet open.
    public Action Show = () => { }, Front = () => { };
    public ClientKey? Key => saved?.Key; public string? Email => Info?.Email ?? saved?.Email;
    readonly string id, folder; readonly Hub hub; readonly GoogleEndpoints at; Saved? saved; double lastLook; CancellationTokenSource? signing; string KeyFile => Path.Combine(folder, "google.key"); string Cache => Path.Combine(folder, "computers.json");

    public DriveAccount(string id, string folder, Hub hub, ClientKey? key) {
        this.id = id; this.folder = folder; this.hub = hub; at = hub.Test == null ? new() : new(hub.Test);
        saved = hub.Test != null ? hub.TestSignedIn ? new(new("test", ""), "r") : null : Load(); var fresh = false;
        if (saved?.Refresh == null && key != null) { saved = new(key); fresh = true; }
        if (saved is { Refresh: not null, SignIn: null }) { saved = saved with { SignIn = NewID() }; fresh = true; }
        (Api, Fleet) = Make(); Status = saved == null ? SignIn.NoKey : saved.Refresh == null ? SignIn.SignedOut : SignIn.Connected;
        if (fresh) Store();
        Check(); _ = First(); async Task First() { Computers = await Fleet.Computers(); Changed?.Invoke(); }
    }
    static string NewID() => Guid.NewGuid().ToString().ToUpperInvariant();
    DriveApi MakeApi(Saved? s) => new(new(s?.Key ?? new("", ""), s?.Refresh ?? "", at), at);
    (DriveApi, Fleet) Make() { var a = MakeApi(saved); return (a, new(a, hub.ComputerID, hub.Computer, saved?.SignIn ?? "", Cache)); }
    void Apply() {
        lastLook = 0; Computers = [];
        // Possibly another Google account: start from what is in its Drive.
        try { File.WriteAllText(Cache, "{}"); } catch (IOException) { }
        (Api, Fleet) = Make(); Reopened?.Invoke(); Changed?.Invoke();
    }

    // MARK: Other computers

    /// Reads names and check outs, at most once a minute however many projects ask.
    public async Task Look(bool now = false) {
        if (Status != SignIn.Connected || (!now && Clock.Now - lastLook < 50)) return;
        lastLook = Clock.Now; var f = Fleet;
        try { await f.Refresh(); } catch (Exception e) { Note(e); return; }
        if (f != Fleet) return;
        Computers = await f.Computers();
        if (await f.IsLoggedOut()) { SignOut(); Message = "Depot was logged out on all computers. Sign in again to keep submitting."; Show(); }
        Changed?.Invoke();
    }
    public async void Rename(string n) { var f = Fleet; try { await f.Rename(n); Computers = await f.Computers(); Changed?.Invoke(); } catch (Exception e) { Note(e); } }
    public async void LogOutAll() {
        Closing = true; Message = null; Changed?.Invoke();
        try { await Fleet.LogOutAll(); SignOut(); } catch (Exception e) { Message = Text.Say(e); }
        Closing = false; Changed?.Invoke();
    }
    public async void Check() {
        if (Status != SignIn.Connected) return;
        var a = Api;
        try {
            var i = await a.Account(); if (a != Api) return; Info = i;
            if (saved != null && saved.Email != i.Email) { saved = saved with { Email = i.Email }; Store(); }
            hub.Know(id, i.Email, i.Limit is { } l ? Math.Max(0, l - i.Used) : null); Changed?.Invoke();
        } catch (Exception e) { Note(e); }
    }
    /// Lets any failed request flip the sign-in state.
    public void Note(Exception e) { if (Status == SignIn.Connected && e is DriveError { Kind: "signInExpired" or "missingPermission" }) { Status = SignIn.Expired; Changed?.Invoke(); } }

    public void UseKey(string file) {
        try { saved = new(ClientKey.From(File.ReadAllBytes(file))); Info = null; Message = null; Status = SignIn.SignedOut; Store(); hub.Know(id, null, null); Apply(); } catch (Exception e) { Message = Text.Say(e); Changed?.Invoke(); }
    }
    public async void Begin() {
        if (saved?.Key is not { } key) return;
        var before = Status; Status = SignIn.Waiting; Message = null; signing = new(); Changed?.Invoke();
        try {
            var r = await GoogleSignIn.SignIn(key, at, Core.Windows.OpenFile, signing.Token); var who = await MakeApi(new(key, r)).Account();
            if (hub.OwnerOf(who.Email) is { } o && o != id) { Status = before; Message = $"{who.Email} is already in Depot, in its own window."; } else {
                saved = new(key, r, who.Email, NewID()); Info = who; Status = SignIn.Connected; Store(); Apply(); Check();
            }
            Front();
        } catch (Exception e) { Status = before; if (e is not DriveError { Kind: "signInCancelled" }) Message = Text.Say(e); }
        Changed?.Invoke();
    }
    public void CancelSignIn() => signing?.Cancel();
    public void SignOut() { if (saved == null) return; saved = new(saved.Key); Info = null; Status = SignIn.SignedOut; Store(); hub.Know(id, null, null); Apply(); }

    Saved? Load() { try { return File.Exists(KeyFile) ? Json.Read<Saved>(Core.Windows.Unprotect(File.ReadAllBytes(KeyFile))) : null; } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return null; } }
    void Store() {
        if (hub.Test != null || saved == null) return;
        try { Disk.WriteWhole(KeyFile, Core.Windows.Protect(Json.Write(saved))); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { Message = "The sign-in couldn’t be saved, so you’ll need to sign in again next time."; }
    }
}

/// Every Google account in Depot. Each has its own window, project list and sign-in, and they work side by side.
sealed class Hub {
    public const string First = "main"; public sealed record Entry(string Id, string? Email = null, long? Free = null, bool Open = false); sealed record NameFile(string Name);
    public static bool Quiet;
    public readonly List<Entry> Entries; public string Computer { get; private set; } public readonly string ComputerID, Base; public readonly string? Test; public readonly bool TestSignedIn; public readonly Dictionary<string, AppModel> Models = []; public event Action? Changed;
    public Hub(string folder, string? test = null, string? computer = null, bool signedIn = true) {
        Base = folder; Test = test; TestSignedIn = signedIn; Directory.CreateDirectory(folder); Computer = computer ?? Json.Load<NameFile>(Path.Combine(folder, "computer.json"))?.Name ?? Environment.MachineName; ComputerID = computer != null ? string.Concat(computer.Where(char.IsLetter)) : Core.Windows.ComputerID();
        // The folders are what counts. The list only adds what is known about each account.
        var known = Json.Load<List<Entry>>(Path.Combine(folder, "accounts.json")) ?? []; var accounts = Path.Combine(folder, "accounts");
        var ids = Directory.Exists(accounts) ? Directory.GetDirectories(accounts).Select(d => Path.GetFileName(d)!).Where(d => Guid.TryParse(d, out _)).Order().ToArray() : [];
        Entries = [.. ids.Prepend(First).Select(i => known.FirstOrDefault(k => k.Id == i) ?? new(i)).Where(e => e.Id == First || e.Email != null || ProjectCount(e.Id) > 0)];
    }
    string FolderOf(string id) => id == First ? Base : Path.Combine(Base, "accounts", id);
    public int ProjectCount(string id) => Models.TryGetValue(id, out var m) ? m.Projects.Count : Json.Load<List<System.Text.Json.JsonElement>>(Path.Combine(FolderOf(id), "projects.json"))?.Count ?? 0;
    public AppModel Model(string id) => Models.TryGetValue(id, out var m) ? m : Models[id] = new(id, FolderOf(id), this);
    /// Starts with the same key file. The sign-in is its own.
    public string Add(DriveAccount like) { var id = Guid.NewGuid().ToString(); Entries.Add(new(id)); Models[id] = new(id, FolderOf(id), this, like.Key); return id; }
    public void Change(string id, Func<Entry, Entry> f) { var i = Entries.FindIndex(e => e.Id == id); if (i < 0) return; Entries[i] = f(Entries[i]); try { Json.Save(Path.Combine(Base, "accounts.json"), Entries); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } Changed?.Invoke(); }
    public void Know(string id, string? email, long? free) => Change(id, e => e with { Email = email, Free = free });
    public string? OwnerOf(string email) => Entries.FirstOrDefault(e => email.Equals(e.Email, StringComparison.OrdinalIgnoreCase))?.Id;
    public void Rename(string n) {
        n = n.Trim(); if (n.Length == 0 || n == Computer) return;
        Computer = n; try { Json.Save(Path.Combine(Base, "computer.json"), new NameFile(n)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var m in Models.Values) m.Account.Rename(n);
    }
}
