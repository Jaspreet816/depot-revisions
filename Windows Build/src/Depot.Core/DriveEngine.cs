using System.Security.Cryptography;

namespace Depot.Core;

/// Submits straight to Google Drive: Depot/<project>/{Current, Old versions, Depot history.json}, the same as the Mac app.
/// Files are tracked by Drive ID, so they're still found if someone moves or renames them there.
public sealed class DriveEngine : Actor {
    sealed record Job(string Id, bool Trash, string Name, string From, string Folder);
    /// Kept on this PC, so a crash or lost connection can be picked up later.
    sealed class Local {
        public Manifest Manifest { get; set; } = new(); public bool Synced { get; set; }
        public string? Stamp { get; set; }   // checksum of the history in Drive that `Manifest` is based on
        public string? Sent { get; set; }    // checksum of the last one this PC tried to send, in case the answer got lost
        public bool Dirty { get; set; }      // `Manifest` has submits not yet written to Drive
        public Dictionary<string, UploadSession> Sessions { get; set => field = SamePath.Dictionary(value); } = new(SamePath.Is); public HashSet<string> Inflight { get; set; } = [];
        public List<Job> Jobs { get; set; } = [];   // tidying still to do in Drive
        public string? Journal { get; set; }        // which side file belongs to this state
    }
    /// One step of a submit, added to a side file. Writing the whole state after every photo of a big shoot would be far too much.
    sealed record Step(string? Inflight = null, string? Path = null, UploadSession? Session = null, FileRecord? Rec = null, Job[]? Jobs = null, Submit? Submit = null, string? Left = null, FileRecord? LeftRec = null, string[]? Reserved = null);
    const string HistoryName = "Depot history.json";

    readonly Project project; readonly DriveApi api; readonly string file; readonly Engine local; readonly Fleet? fleet;
    Local state = new(); FileStream? journal; double flushed; bool submitting; string? historyID;
    readonly Dictionary<string, string> folders = []; readonly Dictionary<string, Task<string>> making = []; readonly Stack<string> ids = [], folderIDs = [];
    readonly HashSet<string> fresh = [];   // folders made in this submit, so nothing is in them yet
    Task? asking, askingFolders;
    Run run = new(); Transfer transfer = new();

    public DriveEngine(Project p, DriveApi api, string stateFolder, Fleet? fleet = null, SeenList? seen = null) {
        project = p; this.api = api; this.fleet = fleet; local = new(p, seen); file = Path.Combine(stateFolder, $"drive-{p.Id.ToString().ToUpperInvariant()}.json");
        if (Json.Load<Local>(file) is { } s) state = s;
        Replay();
    }

    // MARK: State on this PC

    string JournalFile(string id) => file + "." + id + ".steps";
    void Keep() {
        var before = state.Journal; state.Journal = null; journal?.Dispose(); journal = null;
        Json.Save(file, state);
        if (before != null) Disk.DropOwn(JournalFile(before));
    }
    /// With `soon`, the disk is made to finish writing at most once a second: waiting for it after every small file would take longer than sending them.
    /// A file whose note is lost in a power cut is still in `Inflight`, so that copy is trashed and it's sent again.
    void Note(Step s, bool soon = false) {
        if (journal == null) {
            state.Journal = Guid.NewGuid().ToString("N"); Json.Save(file, state);
            journal = new(JournalFile(state.Journal), FileMode.Create, FileAccess.Write, FileShare.Read);
        }
        journal.Write([.. Json.Write(s), (byte)'\n']);
        if (!soon || Clock.Now - flushed > 1) { journal.Flush(true); flushed = Clock.Now; } else journal.Flush();
        Apply(s);
    }
    void Apply(Step s) {
        var m = state.Manifest;
        if (s.Inflight != null) state.Inflight.Add(s.Inflight);
        if (s.Reserved != null) state.Inflight.UnionWith(s.Reserved);
        if (s.Path != null) { if (s.Session != null) state.Sessions[s.Path] = s.Session; else state.Sessions.Remove(s.Path); if (s.Rec != null) m.Files[s.Path] = s.Rec; }
        if (s is { Left: { } a, LeftRec: { } old }) m.Files[a] = old;
        if (s.Jobs != null) state.Jobs.AddRange(s.Jobs);
        if (s.Submit is { } x) {
            if (m.Last is { } l && l.Number == x.Number) m.Submits[^1] = l with { Files = [.. l.Files, .. x.Files] }; else m.Submits.Add(x);
            state.Dirty = true;
        }
    }
    void Replay() {
        if (state.Journal is not { } id || !File.Exists(JournalFile(id))) return;
        foreach (var line in File.ReadAllBytes(JournalFile(id)).AsSpan().ToArray().Split((byte)'\n')) if (line.Length > 0) { if (Json.Read<Step>(line) is not { } s) break; Apply(s); }
        Keep();
    }

    void CheckSource() { if (!Directory.Exists(project.Source)) throw DepotError.SourceMissing(project.Source); }

    // MARK: Folders and history

    async Task<string?> Lookup(params string[] path) {
        var parent = "root";
        foreach (var p in path) { if (await api.Find(p, parent, true) is not { } f) return null; parent = f.Id; }
        return parent;
    }
    /// Finds or makes a folder. Uploads asking for the same one wait for the first, so it's only made once.
    async Task<string> Folder(IEnumerable<string> path) {
        string parent = "root", key = "";
        foreach (var name in path) {
            key += "/" + name;
            if (!folders.TryGetValue(key, out var id)) {
                if (!making.TryGetValue(key, out var t)) making[key] = t = Make(name, parent);
                try { folders[key] = id = await t; } finally { making.Remove(key); }
            }
            parent = id;
        }
        return parent;
    }
    async Task<string> Make(string name, string parent) {
        if (!fresh.Contains(parent) && await api.Find(name, parent, true) is { } f) return f.Id;
        while (folderIDs.Count == 0) await (askingFolders is { IsCompleted: false } t ? t : askingFolders = More(folderIDs, 50));
        var id = await api.Create(name, parent, true, folderIDs.Pop()); fresh.Add(id); return id;
    }
    async Task More(Stack<string> to, int n) { foreach (var i in await api.NewIDs(n)) to.Push(i); }
    string[] Home => ["Depot", project.Name];
    static (string[] Dir, string Name) Split(string path) { var p = path.Split('/', StringSplitOptions.RemoveEmptyEntries); return (p[..^1], p[^1]); }

    /// Reads the history from Drive if it changed there, or finishes writing ours if it didn't.
    public Task Sync() => On(() => submitting ? Task.CompletedTask : Sync(false));
    async Task Sync(bool own) {
        var h = await Lookup(Home); var f = h == null ? null : await api.Find(HistoryName, h, false);
        if (f == null) {
            if (project.HasSubmitted || state.Manifest.Submits.Count > 0) throw DepotError.HistoryMissing;
            if (h != null && await api.Find("Current", h, true) != null) throw DepotError.HistoryMissing;
            if (own || !submitting) { state.Synced = true; Keep(); }
            return;
        }
        if (!own && submitting) return;
        historyID = f.Id;
        if (state.Synced && state.Sent is { } sent && f.Md5Checksum == sent) state.Stamp = sent;
        if (!state.Synced || f.Md5Checksum != state.Stamp) {
            var d = await api.Load(f.Id);
            if (!own && submitting) return;
            if (d.Length == 0 && !project.HasSubmitted) state.Manifest = new(); else {
                var m = Manifest.Parse(d) ?? throw DepotError.HistoryUnreadable;
                if (m.Format != 1) throw DepotError.NewerFormat;
                if (state.Dirty) Unsee(state.Manifest, m);
                state.Manifest = m;
            }
            state.Stamp = f.Md5Checksum; state.Dirty = false; state.Synced = true; Keep();
        } else if (state.Dirty) { if (own) await Push(); else await InTurn(async () => { await Push(); return 0; }); }
    }
    /// Only one computer at a time may change the project in Drive.
    async Task<T> InTurn<T>(Func<Task<T>> work, Func<T, IReadOnlyCollection<string>>? release = null, Func<T, IReadOnlyDictionary<string, string>>? moved = null) {
        if (submitting) throw DepotError.HistoryMoved;
        submitting = true;
        try {
            if (fleet != null) await fleet.Lock(project.Name);
            using var beat = new CancellationTokenSource();
            _ = Task.Run(async () => { try { while (true) { await Task.Delay(60_000, beat.Token); if (fleet != null) await fleet.Renew(); } } catch (OperationCanceledException) { } });
            try { var r = await work(); if (fleet != null) await fleet.Unlock(project.Name, release?.Invoke(r) ?? [], moved?.Invoke(r)); return r; }
            catch { if (fleet != null) await fleet.Unlock(project.Name, []); throw; }
            finally { beat.Cancel(); }
        } finally { submitting = false; }
    }

    /// Another computer's history replaced one that never reached Drive, so files recorded only there were not submitted after all.
    void Unsee(Manifest old, Manifest now) => local.Seen?.Change(l => {
        foreach (var (a, r) in old.Files) if (r is { Deleted: true, Moved: { } to } && now.IsLive(a) && !now.IsLive(to.To) && !l.ContainsKey(a) && l.Remove(to.To, out var was)) l[a] = was;
        foreach (var (p, r) in old.Files) if (l.TryGetValue(p, out var b) && b.Hash == r.Hash && !(now.Files.TryGetValue(p, out var n) && (n.Hash == r.Hash || n.Older.Any(o => o.Hash == r.Hash)))) {
            if (r.Older.LastOrDefault() is { } o) l[p] = new(o.Hash, -1, 0); else l.Remove(p);
        }
    });

    async Task Push() {
        var m = state.Manifest; int count = m.Files.Count, sentFiles = m.Last?.Files.Length ?? 0, last = m.Last?.Number ?? 0;
        var d = m.Bytes(); var sent = m.Files.Values.Select(r => r.DriveID).OfType<string>().ToList();
        if (historyID is { } id) {
            // Never write over a history that another computer changed after we read it.
            var now = (await api.Info(id))?.Md5Checksum;
            if (now != state.Stamp && now != state.Sent) throw DepotError.HistoryMoved;
        } else historyID = await api.Create(HistoryName, await Folder(Home), false);
        state.Sent = Disk.Hex(MD5.HashData(d)); Keep();
        state.Stamp = (await api.Replace(historyID!, d)).Md5Checksum;
        state.Inflight.ExceptWith(sent);
        // Another file may have finished while this was being sent.
        if (m == state.Manifest && m.Files.Count == count && (m.Last?.Number ?? 0) == last && (m.Last?.Files.Length ?? 0) == sentFiles) state.Dirty = false;
        Keep();
    }

    // MARK: Changes

    /// Works offline from the last known history once a project has been synced.
    public async Task<Scan> Changes(HashCache? cache = null, IReadOnlySet<string>? away = null, IReadOnlySet<string>? marked = null) {
        CheckSource();
        var m = await On(async () => { if (!state.Synced) await Sync(); return state.Manifest.Copy(); }).ConfigureAwait(false);
        return await Task.Run(() => local.Diff(m, cache ?? new(), away, marked)).ConfigureAwait(false);
    }

    // MARK: Submit

    /// The submit in progress, shared by its workers.
    sealed class Run {
        public Queue<Change> Big = [], Small = []; public int Number; public string Note = ""; public double Now; public string? By; public Dictionary<string, string> Taken = [];
        public List<SubmittedFile> Files = []; public List<Failure> Failures = []; public DriveError? Fatal; public bool Stopped; public double LastPush = Clock.Now;
    }

    async Task CheckAccount() {
        var who = (await api.Account()).Email;
        if (project.DriveAccount is { } want && !want.Equals(who, StringComparison.OrdinalIgnoreCase)) throw DriveError.WrongAccount(want, who);
    }

    /// A delete sends the submitted copy and its older versions to Drive's bin, which Google empties after 30 days. If the file is still on this PC, it goes to the Recycle Bin.
    public Task<SubmitOutcome> Submit(IReadOnlyList<Change> chosen, string note, bool keepOut = false, double? now = null, int parallel = 24, Action<string>? remove = null, Action<SubmitProgress>? progress = null, CancellationToken stop = default) =>
        Halt.With(stop, () => On(async () => {
            CheckSource(); await CheckAccount();
            return await InTurn(() => Send(chosen, note, now ?? Clock.Now, parallel, remove ?? Disk.Bin, progress ?? (_ => { })), r => keepOut ? [] : [.. r.Submit?.Files.SelectMany(f => f.From == null ? new[] { f.Path } : [f.Path, f.From]) ?? []],
                r => keepOut ? SamePath.Dictionary((r.Submit?.Files ?? []).Where(f => f.From != null).Select(f => KeyValuePair.Create(f.From!, f.Path))) : new(SamePath.Is));
        }));
    async Task<SubmitOutcome> Send(IReadOnlyList<Change> chosen, string note, double now, int parallel, Action<string> remove, Action<SubmitProgress> progress) {
        folders.Clear(); fresh.Clear(); ids.Clear(); historyID = null; api.Limited = false;
        await Sync(true);
        // Leftovers from an interrupted submit that never made it into the history.
        var known = state.Manifest.Files.Values.SelectMany(r => r.DriveIDs).ToHashSet(); var resumable = state.Sessions.Values.Select(s => s.Id).ToHashSet();
        await Each(state.Inflight.Where(i => !known.Contains(i) && !resumable.Contains(i)).ToList(), id => api.Trash(id));
        state.Inflight.IntersectWith(resumable); Keep();
        await Tidy();
        if (historyID == null) await Push();

        var meter = new Meter(chosen.Sum(c => c.Kind == ChangeKind.Deleted ? 0 : c.Size), progress);
        bool IsBig(Change c) => c.Kind != ChangeKind.Deleted && c.Size > api.Small;
        run = new() { Big = new(chosen.Where(IsBig)), Small = new(chosen.Where(c => !IsBig(c))), Number = state.Manifest.NextNumber, Note = note, Now = now, By = fleet == null ? null : await fleet.Name(),
            Taken = fleet == null ? [] : (await fleet.Holders(project.Name)).Where(h => !h.Value.Mine).ToDictionary(h => h.Key, h => h.Value.Name, SamePath.Is) };
        await Task.WhenAll(Enumerable.Range(0, Math.Max(1, parallel)).Select(n => Work(meter, n)));
        if (Halt.Asked) run.Stopped = true;
        if (run.Fatal != null) run.Failures.Add(new("Google Drive", run.Fatal.Message));

        // Runs even after Stop, so what did upload is recorded.
        try { await Halt.Shield(() => Finish(run.Files.Select(f => f.Path).ToList())); }
        catch (DepotError e) when (e.Kind == "historyMoved") { if (run.Fatal == null) throw; }
        catch (Exception) when (run.Fatal != null) { }
        catch (Exception) { run.Failures.Add(new("History", "The files are in Drive. The history will finish saving next time.")); }
        // Only now that the delete is recorded. If one can't be removed it shows up as a new file.
        var marked = chosen.Where(c => c.Marked).Select(c => c.Path).ToHashSet(SamePath.Is);
        foreach (var f in run.Files.Where(f => f.Kind == ChangeKind.Deleted && marked.Contains(f.Path))) {
            var u = Engine.Where(project.Source, f.Path); if (!File.Exists(u)) continue;
            try { await Task.Run(() => remove(u)); } catch (Exception e) { run.Failures.Add(new(f.Path, Text.Say(e))); }
        }
        return new(run.Files.Count == 0 ? null : state.Manifest.Last, run.Failures, run.Stopped && run.Fatal == null);
    }

    /// Small files spend their time waiting for Google's answer, so many go at once. Four big ones already fill the line.
    /// If Google asks to slow down, only the first four carry on.
    async Task Work(Meter meter, int n) {
        while (run.Fatal == null && !run.Stopped && !Halt.Asked && (n < 4 || !api.Limited) && (n < 4 && run.Big.TryDequeue(out var c) || run.Small.TryDequeue(out c))) {
            try { if (await One(c, meter) is { } f) run.Files.Add(f); }
            catch (Exception e) {
                if (e is OperationCanceledException || Halt.Asked) run.Stopped = true;
                else if (e is DriveError { StopsSubmit: true } d) run.Fatal ??= d;
                else run.Failures.Add(new(c.Path, Text.Say(e)));
            }
            // Often enough that others see progress, but not so often that a long history slows the files down.
            if (Clock.Now - run.LastPush > Math.Max(20, state.Manifest.Files.Count / 200.0) && state.Dirty) {
                run.LastPush = Clock.Now;
                try { await Push(); } catch (DepotError e) when (e.Kind == "historyMoved") { run.Stopped = true; } catch (Exception) { }
            }
        }
    }

    async Task Finish(List<string> paths) {
        foreach (var p in paths) if (state.Manifest.Files.TryGetValue(p, out var rec)) {
            var over = Math.Max(0, rec.Older.Length - Math.Max(1, project.KeepVersions));
            foreach (var r in rec.Older.Take(over)) if (r.DriveID is { } id) state.Jobs.Add(new(id, true, "", "", ""));
            if (over > 0) state.Manifest.Files[p] = rec with { Older = rec.Older[over..] };
        }
        state.Inflight.ExceptWith(ids); ids.Clear();
        if (paths.Count > 0 && state.Manifest.Last is { } s) state.Manifest.Submits[^1] = s with { Files = [.. s.Files.OrderBy(f => f.Path, StringComparer.Ordinal)] };
        Keep();
        if (state.Dirty) await Push();
        await Tidy();
    }

    /// Moves replaced files to "Old versions" and trims past the limit (to Drive's bin).
    async Task Tidy() {
        // The history may have been replaced by a newer one from another computer: never trash what it still uses.
        var used = state.Manifest.Files.Values.Where(r => r.Trashed == null).SelectMany(r => r.DriveIDs).ToHashSet();
        var live = state.Manifest.Files.Values.Where(r => !r.Deleted).Select(r => r.DriveID).OfType<string>().ToHashSet();
        var saved = Clock.Now;
        while (state.Jobs.Count > 0) {
            // Several at once, but never two for the same file: those must stay in order.
            await Each(state.Jobs.Take(64).DistinctBy(j => j.Id).ToList(), async j => {
                if (j.Trash) { if (!used.Contains(j.Id)) await api.Trash(j.Id); }
                else if (!live.Contains(j.Id)) await api.Move(j.Id, j.From, await Folder(j.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries)), j.Name);
                state.Jobs.Remove(j);
            });
            if (state.Jobs.Count == 0 || Clock.Now - saved > 3) { Keep(); saved = Clock.Now; }   // doing one twice after a crash is harmless
        }
    }

    /// Eight at a time, or one at a time once Google asks to slow down.
    async Task Each<T>(List<T> list, Func<T, Task> work) {
        var next = 0; Exception? bad = null;
        async Task Run(int n) {
            while (bad == null && next < list.Count && (n == 0 || !api.Limited)) try { await work(list[next++]); } catch (Exception e) { bad ??= e; }
        }
        await Task.WhenAll(Enumerable.Range(0, 8).Select(Run));
        if (bad != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(bad);
    }
    /// All noted at once, before any is used, so a crash never leaves a stray file in Drive.
    async Task Reserve() { var more = await api.NewIDs(100); Note(new(Reserved: more)); foreach (var i in more) ids.Push(i); }
    async Task<string> TakeID() {
        while (ids.Count == 0) await (asking is { IsCompleted: false } t ? t : asking = Reserve());
        return ids.Pop();
    }

    async Task<SubmittedFile?> One(Change c, Meter meter) {
        Halt.Check(); CheckSource();
        if (run.Taken.TryGetValue(c.Path, out var n)) throw DepotError.CheckedOut(n);
        var src = Engine.Where(project.Source, c.Path); var m = state.Manifest;
        void Record(FileRecord rec, SubmittedFile f, IEnumerable<Job> jobs) => Note(new(Path: c.Path, Rec: rec, Jobs: [.. jobs], Submit: new(run.Number, run.Now, run.Note, [f], run.By)), true);
        if (c.Kind == ChangeKind.Deleted) {
            if (!c.Marked && File.Exists(src)) throw DepotError.ChangedWhileCopying;
            if (!m.Files.TryGetValue(c.Path, out var r) || r.Deleted) return null;
            Engine.CheckRev(c, m);
            var gone = new SubmittedFile(c.Path, ChangeKind.Deleted, r.Rev, r.Size);
            Record(r with { Deleted = true, Trashed = run.Now }, gone, r.DriveIDs.Select(i => new Job(i, true, "", "", "")));
            local.Seen?.Forget([c.Path]);
            return gone;
        }
        var kind = c.Kind;
        if (c.From is { } a) {
            if (run.Taken.TryGetValue(a, out var other)) throw DepotError.CheckedOut(other);
            if (await Relocate(c, a, meter) is { } moved) return moved;
            kind = ChangeKind.Added;   // it turned out to be another file
        } else Engine.CheckRev(c, m);
        var up = await Upload(c.Path, src, meter);
        // From here to the return nothing waits, so it's recorded all at once.
        var rec = state.Manifest.Files.GetValueOrDefault(c.Path) ?? FileRecord.Blank; var jobs = new List<Job>();
        if (rec.Trashed != null) rec = rec with { Older = [], Trashed = null };   // a new file with an old name
        if (!rec.Deleted && rec.DriveID is { } id) {
            var old = Disk.Labelled(c.Path, $"v{rec.Rev}"); var s = Split(old);
            rec = rec with { Older = [.. rec.Older, new(rec.Rev, rec.Date, rec.Size, rec.Hash, old, id)] };
            jobs.Add(new(id, false, s.Name, up.Parent, string.Join('/', [.. Home, "Old versions", .. s.Dir])));
        }
        rec = rec with { Rev = rec.Rev + 1, Size = up.Stat.Size, Mtime = up.Stat.Mtime, Hash = up.Sha, Date = run.Now, Deleted = false, DriveID = up.Id };
        var f = new SubmittedFile(c.Path, kind, rec.Rev, rec.Size);
        Record(rec, f, jobs);   // the ID stays in `Inflight` until the history in Drive has it
        local.Seen?.Set(c.Path, up.Sha, up.Stat);
        return f;
    }

    /// Moves a file inside Drive, after checking that it really is the same one. Nothing is uploaded. Null when it has to be uploaded after all.
    async Task<SubmittedFile?> Relocate(Change c, string a, Meter meter) {
        var was = Engine.CheckMove(c, state.Manifest); long n = 0;
        if (!await Task.Run(() => local.IsMoved(c, was, x => meter.Set(c.Path, n += x))) || was.DriveID is not { } id || await api.Info(id) is not { } f || f.Trashed == true) { meter.Set(c.Path, 0); return null; }
        var to = Split(c.Path); var parent = await Folder([.. Home, "Current", .. to.Dir]);
        if (!await api.Move(id, string.Join(',', f.Parents ?? []), parent, to.Name)) { meter.Set(c.Path, 0); return null; }
        // Nothing waits from here on, so it's recorded all at once.
        var (rec, left) = state.Manifest.Moving(a, c.Path, run.Now); var done = new SubmittedFile(c.Path, ChangeKind.Updated, rec.Rev, rec.Size, a);
        Note(new(Path: c.Path, Rec: rec, Left: a, LeftRec: left, Submit: new(run.Number, run.Now, run.Note, [done], run.By)));
        local.NoteMoved(a, c.Path, rec.Hash); meter.Set(c.Path, c.Size);
        return done;
    }

    async Task<(string Id, string Sha, FileStat Stat, string Parent)> Upload(string path, string src, Meter meter) {
        var before = Disk.Stat(src); var s = Split(path); var parent = await Folder([.. Home, "Current", .. s.Dir]);
        if (before.Size <= api.Small && !state.Sessions.ContainsKey(path)) {
            var id = await TakeID();
            try {
                var up = await Task.Run(() => api.UploadSmall(src, id, s.Name, parent, before, n => meter.Set(path, n)));
                if (Disk.Stat(src) != before) throw DepotError.ChangedWhileCopying;
                return (up.File.Id, up.Sha, before, parent);
            } catch (DepotError e) when (e.Kind is "checksum" or "changedWhileCopying") {
                try { await api.Trash(id); state.Inflight.Remove(id); } catch (Exception) { }   // if this fails, it's trashed next time
                throw;
            }
        }
        for (var i = 0; i < 3; i++) {
            var session = state.Sessions.GetValueOrDefault(path); var resuming = true;
            if (session == null || session.Size != before.Size || session.Mtime != before.Mtime || session.Parent != parent) {
                var id = await TakeID(); session = await api.StartUpload(id, s.Name, parent, before);
                Note(new(Inflight: id, Path: path, Session: session)); resuming = false;
            }
            try {
                if (await Task.Run(() => api.Upload(src, session, resuming, n => meter.Set(path, n))) is not { } up) { Note(new(Path: path)); continue; }   // too old to resume: start this file again
                if (Disk.Stat(src) != before) throw DepotError.ChangedWhileCopying;
                return (up.File.Id, up.Sha, before, parent);
            } catch (DepotError e) when (e.Kind is "checksum" or "changedWhileCopying") {
                Note(new(Path: path));   // stays in `Inflight`, so the bad copy is trashed next time even if this fails
                try { await api.Trash(session.Id); state.Inflight.Remove(session.Id); } catch (Exception) { }
                throw;
            }
        }
        throw DriveError.Offline;
    }

    // MARK: Get Latest and Remove from Workspace

    sealed class Transfer { public Queue<string> Queue = []; public TransferOutcome Out = new(); public DriveError? Fatal; }

    /// Downloads the latest submitted version. Only a revert (`replace`) replaces edits that aren't submitted: they go to the Recycle Bin.
    public Task<TransferOutcome> Get(IReadOnlyList<string> paths, AwayList away, int parallel = 4, bool replace = false, Action<string>? remove = null, Action<SubmitProgress>? progress = null, CancellationToken stop = default) =>
        Halt.With(stop, () => On(() => GetNow(paths, away, parallel, replace, remove, progress)));
    async Task<TransferOutcome> GetNow(IReadOnlyList<string> paths, AwayList away, int parallel, bool replace, Action<string>? remove, Action<SubmitProgress>? progress) {
        CheckSource();
        var m = state.Manifest; var list = paths.Where(m.IsLive).ToList(); var follow = local.ToFollow(m); var total = list.Sum(p => follow.ContainsKey(p) ? 0 : m.Files[p].Size);
        Disk.CheckSpace(project.Source, total);
        var meter = new Meter(total, progress ?? (_ => { })); transfer = new() { Queue = new(list) };
        async Task Fetch() {
            while (transfer.Fatal == null && !Halt.Asked && transfer.Queue.TryDequeue(out var p)) {
                if (!m.Files.TryGetValue(p, out var rec)) continue;
                await Attempt(p, async () => {
                    CheckSource(); if (follow.TryGetValue(p, out var a) && await Task.Run(() => local.Follow(a, p, rec))) return;
                    var id = rec.DriveID ?? throw DepotError.VersionGone;
                    await Task.Run(() => local.Place(p, rec, replace, remove ?? Disk.Bin, tmp => api.Download(id, tmp, n => meter.Set(p, n))));
                    meter.Set(p, rec.Size);
                });
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Max(1, parallel)).Select(_ => Fetch()));
        away.Remove(transfer.Out.Done);
        return EndTransfer();
    }
    async Task Attempt(string p, Func<Task> work) {
        try { await work(); transfer.Out.Done.Add(p); }
        catch (OperationCanceledException) { transfer.Out.Cancelled = true; }
        catch (DriveError e) when (e.StopsSubmit) { transfer.Fatal ??= e; }
        catch (Exception e) { if (Halt.Asked) transfer.Out.Cancelled = true; else transfer.Out.Failures.Add(new(p, Text.Say(e))); }
    }
    TransferOutcome EndTransfer() {
        if (Halt.Asked) transfer.Out.Cancelled = true;
        if (transfer.Fatal is { } f) { transfer.Out.Failures.Add(new("Google Drive", f.Message)); transfer.Out.Cancelled = false; }
        return transfer.Out;
    }

    /// Undoes a delete: takes the file and its older versions out of Drive's bin, then downloads the latest one.
    public Task<TransferOutcome> BringBack(IReadOnlyList<string> paths, AwayList away, Action<string>? remove = null, Action<SubmitProgress>? progress = null, CancellationToken stop = default) =>
        Halt.With(stop, () => On(async () => {
            CheckSource(); await CheckAccount();
            var (o, back) = await InTurn(() => Undelete(paths));
            if (back.Count == 0) return o;
            var got = await GetNow(back, away, 4, false, remove, progress);
            return new() { Done = got.Done, Failures = [.. o.Failures, .. got.Failures], Cancelled = o.Cancelled || got.Cancelled };
        }));
    async Task<(TransferOutcome, List<string>)> Undelete(IReadOnlyList<string> paths) {
        folders.Clear(); fresh.Clear(); historyID = null;
        await Sync(true); await Tidy();
        var back = new List<SubmittedFile>(); transfer = new();
        foreach (var p in paths) {
            if (transfer.Fatal != null || Halt.Asked) break;
            await Attempt(p, async () => {
                if (!state.Manifest.Files.TryGetValue(p, out var rec) || !rec.CanBringBack || rec.DriveID is not { } id) throw DepotError.VersionGone;
                if (!await api.Untrash(id)) {
                    // The bin was emptied by hand: stop offering it.
                    state.Manifest.Files[p] = rec with { Older = [], DriveID = null, Trashed = null }; state.Dirty = true; Keep();
                    throw DepotError.BinEmptied;
                }
                var kept = new List<Revision>();
                foreach (var r in rec.Older) if (r.DriveID is { } i && await api.Untrash(i)) kept.Add(r);
                state.Manifest.Files[p] = rec with { Older = [.. kept], Deleted = false, Trashed = null };
                back.Add(new(p, ChangeKind.Added, rec.Rev, rec.Size)); state.Dirty = true; Keep();
            });
        }
        var first = EndTransfer();
        if (back.Count > 0) { state.Manifest.Submits.Add(new(state.Manifest.NextNumber, Clock.Now, Engine.BackNote(back.Count), [.. back], fleet == null ? null : await fleet.Name())); Keep(); }
        // The files are safe in Drive by now, so a history that can't be sent yet is sent next time.
        if (state.Dirty) try { await Halt.Shield(Push); } catch (Exception) { }
        return (first, [.. back.Select(f => f.Path)]);
    }

    /// Removes local copies, but only of files whose exact contents are confirmed to be in Drive right now.
    public Task<TransferOutcome> KeepOnlyInDrive(IReadOnlyList<string> paths, AwayList away, Action<string>? remove = null, Action<SubmitProgress>? progress = null, CancellationToken stop = default) =>
        Halt.With(stop, () => On(async () => {
            CheckSource(); await CheckAccount();
            var m = state.Manifest; var meter = new Meter(paths.Sum(p => m.Files.GetValueOrDefault(p)?.Size ?? 0), progress ?? (_ => { })); transfer = new();
            // Listed first, so stopping halfway can never look like a delete. Files still here are never treated as away.
            var listed = paths.Except(away.Paths).ToList(); away.Insert(listed);
            try {
                foreach (var p in paths) {
                    if (transfer.Fatal != null || Halt.Asked) break;
                    await Attempt(p, async () => {
                        if (!m.Files.TryGetValue(p, out var rec) || rec.Deleted || rec.DriveID is not { } id) throw DepotError.NotSubmitted;
                        if (await api.Info(id) is not { } f || f.Trashed == true) throw DepotError.StoredCopyMissing;
                        await Task.Run(() => {
                            var s = local.ConfirmLocal(p, rec);
                            if (!(f.Sha256Checksum is { } a ? a == s.Sha : f.Md5Checksum is { } b && b == s.Md5)) throw DepotError.StoredCopyMissing;
                            local.DropLocal(p, s.Stat, remove ?? Disk.Bin);
                        });
                        meter.Set(p, rec.Size);
                    });
                }
            } finally { away.Remove(listed.Except(transfer.Out.Done)); }
            return EndTransfer();
        }));

    // MARK: Restore

    public static string? DriveID(string path, int rev, Manifest m) => m.Trace(path, rev) is not { } t ? null : m.Files[t.Path] is var r && r.Rev == t.Rev && !r.Deleted ? r.DriveID : r.Older.LastOrDefault(o => o.Rev == t.Rev)?.DriveID;

    /// Never replaces a file that is already there.
    public async Task<string> Restore(string path, int rev, string? at = null) {
        CheckSource();
        var (t, rec, id) = await On(() => { var t = state.Manifest.Trace(path, rev); return Task.FromResult((t, t == null ? null : state.Manifest.Files[t.Value.Path], DriveID(path, rev, state.Manifest))); }).ConfigureAwait(false);
        if (t == null || rec == null || id == null) throw DepotError.VersionGone;
        return await Task.Run(() => local.Put(at ?? t.Value.Path, t.Value.Rev, rec, tmp => api.Download(id, tmp))).ConfigureAwait(false);
    }
}

static class Pieces {
    public static IEnumerable<byte[]> Split(this byte[] d, byte at) {
        for (var i = 0; i < d.Length;) { var j = Array.IndexOf(d, at, i); if (j < 0) j = d.Length; yield return d[i..j]; i = j + 1; }
    }
}
