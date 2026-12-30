namespace Depot.Core;

/// Compares the project folder with the history, and submits to a plain folder. Layout inside <destination>/<project>:
///   Current/       the latest submitted files, browsable as normal
///   Old versions/  replaced files
///   Deleted/       deleted files with all their versions, for 30 days
///   .depot/        history.json and half-finished copies
public sealed class Engine(Project project, SeenList? seen = null) {
    public Project Project => project;
    public SeenList? Seen => seen;
    string Store => project.Store;
    string Current => Path.Combine(Store, "Current");
    string Old => Path.Combine(Store, "Old versions");
    string BinFolder => Path.Combine(Store, "Deleted");
    string Meta => Path.Combine(Store, ".depot");
    string HistoryFile => Path.Combine(Meta, "history.json");
    string Src(string path) => Where(project.Source, path);
    /// The file, however its accents are stored. Macs and PCs spell them differently.
    public static string Where(string root, string path) {
        var f = Disk.At(root, path); if (System.Text.Ascii.IsValid(path) || File.Exists(f)) return f;
        foreach (var form in new[] { System.Text.NormalizationForm.FormC, System.Text.NormalizationForm.FormD }) { var g = Disk.At(root, path.Normalize(form)); if (File.Exists(g)) return g; }
        return f;
    }

    // MARK: Checks

    void CheckSource() { if (!Directory.Exists(project.Source)) throw DepotError.SourceMissing(project.Source); }
    void CheckFolders() {
        CheckSource();
        if (!Directory.Exists(project.Destination)) throw DepotError.DestinationMissing(project.Destination);
        if (Disk.Overlaps(project.Source, Store)) throw DepotError.Overlapping;
    }

    // MARK: History file

    public Manifest LoadManifest() {
        if (!Directory.Exists(project.Destination)) throw DepotError.DestinationMissing(project.Destination);
        if (!File.Exists(HistoryFile)) return project.HasSubmitted || Directory.Exists(Current) ? throw DepotError.HistoryMissing : new();
        Manifest? m; try { m = Manifest.Parse(File.ReadAllBytes(HistoryFile)); } catch (IOException) { m = null; }
        if (m == null) throw DepotError.HistoryUnreadable;
        return m.Format == 1 ? m : throw DepotError.NewerFormat;
    }
    void Save(Manifest m) => Disk.WriteWhole(HistoryFile, m.Bytes());

    // MARK: Scanning

    bool Skips(string path, string name) => project.Ignore.Any(p => p.Length > 0 && (Disk.Fits(p, name) || Disk.Fits(p, path)));
    public bool IsIgnored(string path) {
        for (int at = 0, end; at < path.Length; at = end + 1) {
            end = path.IndexOf('/', at); if (end < 0) end = path.Length;
            if (end > at && Skips(path[..end], path[at..end])) return true;
        }
        return false;
    }

    static readonly EnumerationOptions everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
    /// Any unreadable folder fails the whole scan, so its files can never be mistaken for deleted ones.
    /// Windows ignores capitals in names, so a file whose capitals differ from the history keeps the history's spelling.
    Dictionary<string, FileStat> Files(Manifest m) {
        var found = new Dictionary<string, FileStat>(SamePath.Is);
        void Walk(DirectoryInfo dir, string at) {
            foreach (var i in dir.EnumerateFileSystemInfos("*", everything)) {
                var rel = at.Length == 0 ? i.Name : at + "/" + i.Name;
                if (Skips(rel, i.Name)) continue;
                if ((i.Attributes & FileAttributes.ReparsePoint) != 0 && i.LinkTarget != null) continue;   // shortcuts to other places are not part of the project
                if (i is DirectoryInfo d) Walk(d, rel); else if (i is FileInfo { Exists: true } f) found[rel] = Disk.Of(f);
            }
        }
        Walk(new(project.Source), "");
        // Capitals don't count on Windows, so a file or folder renamed only that way is still the same one.
        var odd = found.Keys.Where(p => !m.IsLive(p)).ToList();
        if (odd.Count > 0 && m.Files.Count > 0) {
            var spelled = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (p, r) in m.Files) if (!found.ContainsKey(p) && (!r.Deleted || !spelled.ContainsKey(p))) spelled[p] = p;
            foreach (var p in odd) if (spelled.TryGetValue(p, out var known) && (m.IsLive(known) || !m.Files.ContainsKey(p)) && !found.ContainsKey(known) && File.Exists(Src(known))) { found[known] = found[p]; found.Remove(p); }
        }
        return found;
    }

    public Scan Changes(HashCache? cache = null, IReadOnlySet<string>? away = null, IReadOnlySet<string>? marked = null) {
        CheckFolders();
        var s = Diff(LoadManifest(), cache ?? new(), away, marked);
        CheckFolders();   // the drive could have been unplugged halfway through the scan
        return s;
    }

    public Scan Diff(Manifest m, HashCache cache, IReadOnlySet<string>? away = null, IReadOnlySet<string>? marked = null) {
        away ??= new HashSet<string>(); marked ??= new HashSet<string>();
        seen?.Start(m, project);
        var files = Files(m); var had = seen?.All() ?? new(SamePath.Is); var follow = ToFollow(m); var leaving = follow.Values.ToHashSet(SamePath.Is); away = new HashSet<string>(away.Concat(m.Follow(away)), SamePath.Is); var s = new Scan { Manifest = m }; var same = new Dictionary<string, SeenList.Base>(SamePath.Is);
        foreach (var (path, st) in files) {
            if (leaving.Contains(path)) continue;
            if (!m.Files.TryGetValue(path, out var rec) || rec.Deleted) {
                var c = new Change(path, ChangeKind.Added, st.Size, st.Date) { Rev = 0 };
                (rec != null && had.ContainsKey(path) ? s.Gone : s.Changes).Add(c); continue;
            }
            if (marked.Contains(path)) { s.Changes.Add(new(path, ChangeKind.Deleted, st.Size, st.Date) { Marked = true, Rev = rec.Rev }); continue; }
            var last = had.GetValueOrDefault(path) ?? (follow.TryGetValue(path, out var o) ? had.GetValueOrDefault(o) : null); var now = new SeenList.Base(rec.Hash, st.Size, st.Mtime);
            // The second half matters for files from a Mac, whose clocks are finer than what Windows can store.
            if (rec.Size == st.Size && (rec.Mtime == st.Mtime || last == now)) { same[path] = now; continue; }
            var behind = false;
            if (last != null && last.Hash != rec.Hash && last.Size == st.Size && last.Mtime == st.Mtime) behind = true;
            else if (rec.Size == st.Size || last?.Size == st.Size || rec.Older.Any(r => r.Size == st.Size)) {
                var h = cache.Hash(path, st, () => Disk.Hash(Src(path)));
                if (h == rec.Hash) { same[path] = now; continue; }
                behind = (last != null && last.Hash != rec.Hash && last.Hash == h) || rec.Older.Any(r => r.Hash == h);
            }
            s.Changes.Add(new(path, ChangeKind.Updated, st.Size, st.Date) { Behind = behind, Clash = !behind && seen != null && last?.Hash != rec.Hash, Rev = rec.Rev });
        }
        foreach (var (path, rec) in m.Files) {
            if (rec.Deleted || files.ContainsKey(path) || IsIgnored(path) || (!marked.Contains(path) && away.Contains(path))) continue;
            if (follow.TryGetValue(path, out var a) && files.TryGetValue(a, out var st)) { s.Moving.Add(new(path, ChangeKind.Updated, st.Size, st.Date) { From = a, Rev = rec.Rev }); continue; }
            if (seen != null && !had.ContainsKey(path) && !marked.Contains(path)) { s.Fresh.Add(path); continue; }
            s.Changes.Add(new(path, ChangeKind.Deleted, rec.Size, rec.Mtime / 1e9) { Marked = marked.Contains(path), Here = false, Rev = rec.Rev });
        }
        s.Changes = Moves.Pair(s.Changes, m, had, files, (p, st) => cache.Hash(p, st, () => Disk.Hash(Src(p))));
        CheckSource();
        seen?.Change(l => {
            foreach (var (b, a) in follow) if (files.ContainsKey(b) && had.TryGetValue(a, out var w)) l.TryAdd(b, w);
            foreach (var (p, b) in same) l[p] = b;
            foreach (var p in had.Keys) if (!files.ContainsKey(p) && !m.IsLive(p)) l.Remove(p);
        });
        s.Changes.Sort((a, b) => Text.Natural.Compare(a.Path, b.Path)); s.Moving.Sort((a, b) => Text.Natural.Compare(a.Path, b.Path)); s.Gone.Sort((a, b) => Text.Natural.Compare(a.Path, b.Path)); s.Fresh.Sort(Text.Natural);
        return s;
    }

    // MARK: Moves

    /// Files another computer moved, whose copy is still in the old place here. New place first.
    public Dictionary<string, string> ToFollow(Manifest m) {
        var r = new Dictionary<string, string>(SamePath.Is); if (seen == null) return r;
        var had = seen.All();
        foreach (var a in had.Keys.Order(StringComparer.Ordinal)) if (m.Files.TryGetValue(a, out var rec) && rec.Deleted && m.Now(a) is { } b && !had.ContainsKey(b) && !r.ContainsKey(b)) {
            string x = Src(a), y = Src(b); if (File.Exists(x) && (!File.Exists(y) || Disk.IsSame(x, y))) r[b] = a;
        }
        return r;
    }
    /// Moves a file inside the project folder. Never replaces anything. `tidy` also removes folders this leaves empty.
    void MoveLocal(string a, string b, bool tidy) {
        if (!Disk.CanStore(b)) throw DepotError.BadName;
        string x = Src(a), y = Src(b);
        if (File.Exists(y) && !Disk.IsSame(x, y)) throw DepotError.PlaceTaken;
        Disk.MakeParent(y); Disk.Move(x, y);
        if (tidy) for (var d = Moves.Folder(a); d.Length > 0; d = Moves.Folder(d)) {
            var f = Path.GetDirectoryName(Disk.At(project.Source, d + "/x"))!;
            try { if (Directory.EnumerateFileSystemEntries(f).Any()) return; Directory.Delete(f, false); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        }
    }
    /// Moves this PC's copy to where another computer moved it. An edited file keeps its edits.
    /// True when that is all there is to do, false when the file in the new place still has to be brought up to date.
    public bool Follow(string a, string b, FileRecord rec) {
        var was = seen?.All().GetValueOrDefault(a); MoveLocal(a, b, true);
        seen?.Change(l => { l.Remove(a); if (was != null) l[b] = was; });
        if (was == null) return false;
        if (was.Hash == rec.Hash) return true;
        var st = Disk.Stat(Src(b));
        return !(st.Size == was.Size && st.Mtime == was.Mtime) && Disk.Hash(Src(b)) != was.Hash;
    }
    /// Undoes moves that weren't submitted: each file goes back to its old folder and name.
    public TransferOutcome MoveBack(IEnumerable<Change> list) {
        var o = new TransferOutcome();
        foreach (var c in list) if (c.From is { } a) try { MoveLocal(c.Path, a, false); o.Done.Add(c.Path); } catch (Exception e) { o.Failures.Add(new(c.Path, Text.Say(e))); }
        return o;
    }
    /// Someone else may have submitted either file since the list was made.
    public static FileRecord CheckMove(Change c, Manifest m) {
        if (!m.Files.TryGetValue(c.From!, out var r) || r.Deleted || (c.Rev >= 0 && c.Rev != r.Rev)) throw DepotError.NewerInDrive(m.LastBy(c.From!));
        return m.IsLive(c.Path) ? throw DepotError.NewerInDrive(m.LastBy(c.Path)) : r;
    }
    /// Whether a file listed as moved really is the submitted one. False: treat it as a new file.
    public bool IsMoved(Change c, FileRecord rec, Action<long> tick) {
        string x = Src(c.From!), y = Src(c.Path);
        if (File.Exists(x) && !Disk.IsSame(x, y)) return false;
        var st = Disk.Stat(y); if (st.Size != rec.Size) return false;
        var h = Disk.Sums(y, tick: tick).Sha;
        return Disk.Stat(y) == st ? h == rec.Hash : throw DepotError.ChangedWhileCopying;
    }
    public void NoteMoved(string a, string b, string hash) { var st = Disk.Stat(Src(b)); seen?.Forget([a]); seen?.Set(b, hash, st); }
    /// Moves the submitted copy along. False when there is none to move.
    bool MoveStored(string a, string b, string hash) {
        string x = Where(Current, a), y = Where(Current, b);
        if (!File.Exists(x)) return File.Exists(y) && Disk.Hash(y) == hash;   // moved just before a crash
        Disk.MakeParent(y);
        if (File.Exists(y) && !Disk.IsSame(x, y)) { var spare = Disk.Free(Disk.At(Old, Disk.Labelled(b, "unrecorded"))); Disk.MakeParent(spare); Disk.Move(y, spare); }
        Disk.Move(x, y); return true;
    }

    /// Someone else may have submitted the same file since the list was made.
    public static void CheckRev(Change c, Manifest m) {
        var now = m.Files.TryGetValue(c.Path, out var r) && !r.Deleted ? r.Rev : 0;
        if (c.Rev >= 0 && c.Rev != now) throw DepotError.NewerInDrive(m.LastBy(c.Path));
    }

    // MARK: Submit

    /// A delete moves the submitted copy and its older versions to "Deleted". If the file is still on this PC, it goes to the Recycle Bin.
    public SubmitOutcome Submit(IReadOnlyList<Change> chosen, string note, string? by = null, double? at = null, Action<string>? remove = null, Action<SubmitProgress>? progress = null, Func<bool>? cancelled = null) {
        CheckFolders();
        remove ??= Disk.Bin; cancelled ??= () => Halt.Asked; var now = at ?? Clock.Now; var m = LoadManifest(); var incoming = Path.Combine(Meta, "incoming");
        foreach (var d in new[] { Current, Old, incoming }) Directory.CreateDirectory(d);
        if (OperatingSystem.IsWindows()) new DirectoryInfo(Meta).Attributes |= FileAttributes.Hidden;
        Save(m);
        long total = chosen.Sum(c => c.Kind == ChangeKind.Deleted ? 0 : c.Size), done = 0;
        var files = new List<SubmittedFile>(); var failures = new List<Failure>(); var stopped = false;
        var purge = new List<(string Path, string File)>(); var bury = new List<(string Path, string File)>();
        var number = m.NextNumber; var saved = Clock.Now;
        Submit Record() => new(number, now, note, [.. files], by);
        void Checkpoint() {
            if (files.Count == 0) return;
            if (m.Last?.Number == number) m.Submits.RemoveAt(m.Submits.Count - 1);
            m.Submits.Add(Record()); Save(m); saved = Clock.Now;
        }
        foreach (var c in chosen) {
            if (cancelled()) { stopped = true; break; }
            // Stop if a drive disappears, rather than failing every remaining file.
            try { CheckFolders(); } catch (DepotError e) { failures.Add(new(c.Path, e.Message)); break; }
            var start = done;
            try {
                string src = Src(c.Path), dst = Where(Current, c.Path);
                m.Files.TryGetValue(c.Path, out var rec);
                if (c.Kind == ChangeKind.Deleted) {
                    if (!c.Marked && File.Exists(src)) throw DepotError.ChangedWhileCopying;
                    if (rec == null || rec.Deleted) continue;
                    CheckRev(c, m);
                    if (c.Marked) purge.Add((c.Path, src));
                    bury.AddRange(Stored(c.Path, rec).Select(f => (c.Path, f)));
                    m.Files[c.Path] = rec with { Deleted = true, Trashed = now };
                    seen?.Forget([c.Path]);
                    files.Add(new(c.Path, ChangeKind.Deleted, rec.Rev, rec.Size));
                } else if (c.From is { } a && CheckMove(c, m) is var was && IsMoved(c, was, n => {
                    if (cancelled()) throw new OperationCanceledException();
                    done += n; progress?.Invoke(new(c.Path, Math.Min(done, total), total));
                }) && MoveStored(a, c.Path, was.Hash)) {
                    if (rec?.Trashed != null) purge.AddRange(Stored(c.Path, rec).Select(f => (c.Path, InBin(f))));
                    var (now1, left) = m.Moving(a, c.Path, now); m.Files[c.Path] = now1; m.Files[a] = left; NoteMoved(a, c.Path, was.Hash);
                    files.Add(new(c.Path, ChangeKind.Updated, now1.Rev, now1.Size, a)); done = start + c.Size;
                } else {
                    done = start; if (c.From == null) CheckRev(c, m);
                    var kind = c.From == null ? c.Kind : ChangeKind.Added;   // it turned out to be another file
                    var tmp = Path.Combine(incoming, Guid.NewGuid().ToString("N"));
                    try {
                        var before = Disk.Stat(src);
                        var sha = Disk.VerifiedCopy(src, tmp, n => {
                            if (cancelled()) throw new OperationCanceledException();
                            done += n; progress?.Invoke(new(c.Path, Math.Min(done, total), total));
                        });
                        if (Disk.Stat(src) != before) throw DepotError.ChangedWhileCopying;
                        Disk.SetMtime(tmp, before.Mtime); Disk.MakeParent(dst);
                        rec ??= FileRecord.Blank;
                        if (!rec.Deleted) m.Files[c.Path] = rec = Archive(rec, c.Path, dst);   // still tracked if the next step fails
                        else if (rec.Trashed != null) {   // a new file with an old name
                            purge.AddRange(Stored(c.Path, rec).Select(f => (c.Path, InBin(f)))); rec = rec with { Older = [], Trashed = null };
                        }
                        if (File.Exists(dst)) {
                            // Something not put there by a recorded submit: keep it, out of the way.
                            var spare = Disk.Free(Disk.At(Old, Disk.Labelled(c.Path, "unrecorded"))); Disk.MakeParent(spare); Disk.Move(dst, spare);
                        }
                        Disk.Move(tmp, dst);
                        m.Files[c.Path] = rec = rec with { Rev = rec.Rev + 1, Size = before.Size, Mtime = before.Mtime, Hash = sha, Date = now, Deleted = false };
                        seen?.Set(c.Path, sha, before);
                        files.Add(new(c.Path, kind, rec.Rev, rec.Size)); done = start + c.Size;
                    } finally { Disk.DropOwn(tmp); }
                }
                if (Clock.Now - saved > 2) Checkpoint();
            } catch (OperationCanceledException) { stopped = true; break; } catch (Exception e) {
                done = start + (c.Kind == ChangeKind.Deleted ? 0 : c.Size); failures.Add(new(c.Path, Text.Say(e)));
            }
        }
        Checkpoint();
        // Trim old versions only after the new state is safely written.
        if (files.Count > 0) {
            foreach (var (p, f) in bury) if (File.Exists(f)) try { ToBin(f); } catch (Exception e) { failures.Add(new(p, Text.Say(e))); }
            foreach (var (p, f) in purge) if (File.Exists(f)) try { remove(f); } catch (Exception e) { failures.Add(new(p, Text.Say(e))); }
            foreach (var f in files) Trim(m, f.Path);
            EmptyBin(m, now, remove);
            Save(m);
        }
        return new(files.Count == 0 ? null : Record(), failures, stopped);
    }

    /// Every submitted copy of a file, latest first.
    IEnumerable<string> Stored(string path, FileRecord r) => r.Older.Select(o => Where(Old, o.Archived)).Prepend(Where(Current, path));
    string InBin(string file) => Path.Combine(BinFolder, Path.GetRelativePath(Store, file));
    void ToBin(string file) {
        var to = InBin(file); Disk.MakeParent(to);
        if (File.Exists(to)) Disk.Move(to, Disk.Free(to));   // from an earlier delete of the same name
        Disk.Move(file, to);
    }
    /// After 30 days a deleted file and all its versions go to the Recycle Bin. Anything that can't be moved is tried again next time.
    void EmptyBin(Manifest m, double now, Action<string> remove) {
        foreach (var (path, rec) in m.Files.Where(f => f.Value is { Deleted: true, Trashed: not null } && f.Value.DaysLeft(now) == 0).ToList()) {
            var ok = true;
            foreach (var f in Stored(path, rec).Select(InBin)) if (File.Exists(f)) try { remove(f); } catch (Exception) { ok = false; }
            if (ok) m.Files[path] = rec with { Older = [], Trashed = null };
        }
    }

    FileRecord Archive(FileRecord rec, string path, string dst) {
        // Missing means someone removed it by hand: there is nothing left to keep.
        if (!File.Exists(dst)) return rec;
        var to = Disk.Free(Disk.At(Old, Disk.Labelled(path, $"v{rec.Rev}"))); Disk.MakeParent(to); Disk.Move(dst, to);
        return rec with { Older = [.. rec.Older, new(rec.Rev, rec.Date, rec.Size, rec.Hash, Path.GetRelativePath(Old, to).Replace('\\', '/'))] };
    }

    /// Versions over the limit go to the Recycle Bin. If that isn't possible they stay where they are.
    void Trim(Manifest m, string path) {
        if (!m.Files.TryGetValue(path, out var rec)) return;
        while (rec.Older.Length > Math.Max(1, project.KeepVersions)) {
            var f = Where(Old, rec.Older[0].Archived);
            if (File.Exists(f)) try { Disk.Bin(f); } catch (Exception) { break; }
            rec = rec with { Older = rec.Older[1..] };
        }
        m.Files[path] = rec;
    }

    /// Undoes a delete, then copies the latest version to the project folder.
    public async Task<TransferOutcome> BringBack(IReadOnlyList<string> paths, AwayList away, Action<SubmitProgress>? progress = null) {
        CheckFolders();
        var m = LoadManifest(); var back = new List<SubmittedFile>(); var failed = new List<Failure>();
        bool Dig(string f) {
            if (File.Exists(f)) return true;
            if (!File.Exists(InBin(f))) return false;
            Disk.MakeParent(f); Disk.Move(InBin(f), f); return true;
        }
        foreach (var p in paths) try {
            if (!m.Files.TryGetValue(p, out var rec) || !rec.CanBringBack) throw DepotError.VersionGone;
            if (!Dig(Where(Current, p))) {
                // Removed from the bin by hand: stop offering it.
                m.Files[p] = rec with { Older = [], Trashed = null }; Save(m); throw DepotError.BinEmptied;
            }
            m.Files[p] = rec with { Older = [.. rec.Older.Where(o => Dig(Where(Old, o.Archived)))], Deleted = false, Trashed = null };
            back.Add(new(p, ChangeKind.Added, rec.Rev, rec.Size));
        } catch (Exception e) { failed.Add(new(p, Text.Say(e))); }
        if (back.Count == 0) return new() { Failures = failed };
        m.Submits.Add(new(m.NextNumber, Clock.Now, BackNote(back.Count), [.. back])); Save(m);
        var got = await Get([.. back.Select(f => f.Path)], away, progress: progress);
        got.Failures.InsertRange(0, failed); return got;
    }
    public static string BackNote(int n) => $"Brought back {(n == 1 ? "a deleted file" : $"{n} deleted files")}";

    // MARK: Restore

    public string? Location(string path, int rev, Manifest m) {
        if (m.Trace(path, rev) is not { } t) return null;
        (path, rev) = t; var rec = m.Files[path];
        var live = Where(Current, path);
        if (rec.Rev == rev && !rec.Deleted && File.Exists(live)) return live;
        return rec.Older.LastOrDefault(o => o.Rev == rev) is { } r ? Where(Old, r.Archived) : null;
    }
    /// Puts a version back in the project folder. Never replaces a file that is already there.
    /// `at` is where the file is now, when it was moved but not submitted yet.
    public string Restore(string path, int rev, string? at = null) {
        CheckFolders();
        var m = LoadManifest(); (path, rev) = m.Trace(path, rev) ?? throw DepotError.VersionGone; var from = Location(path, rev, m);
        if (from == null || !File.Exists(from)) throw DepotError.VersionGone;
        return Put(at ?? path, rev, m.Files[path], tmp => { Disk.VerifiedCopy(from, tmp, _ => { }); return Task.CompletedTask; }).GetAwaiter().GetResult();
    }
    public async Task<string> Put(string path, int rev, FileRecord rec, Func<string, Task> fetch) {
        if (!Disk.CanStore(path)) throw DepotError.BadName;
        var want = rec.Older.LastOrDefault(o => o.Rev == rev)?.Hash ?? rec.Hash; var to = Src(path); var tmp = Temp(to); Disk.MakeParent(to);
        try {
            await fetch(tmp).ConfigureAwait(false);
            if (Disk.Hash(tmp) != want) throw DepotError.CopyMismatch;
            if (File.Exists(to)) to = Disk.Free(Src(Disk.Labelled(path, $"restored v{rev}")));
            Disk.Move(tmp, to); return to;
        } finally { Disk.DropOwn(tmp); }
    }
    static string Temp(string to) => Path.Combine(Path.GetDirectoryName(to)!, "." + Guid.NewGuid().ToString("N") + ".tmp");

    // MARK: Get Latest and Remove from Workspace

    /// Fetches into a hidden file, checks it, then puts it in place with its original date.
    /// Without `replace`, the only file it replaces is an earlier submitted version. Whatever it replaces goes to the Recycle Bin.
    public async Task Place(string path, FileRecord rec, bool replace, Action<string> remove, Func<string, Task> fetch) {
        if (!Disk.CanStore(path)) throw DepotError.BadName;
        string to = Src(path), tmp = Temp(to); FileStat? was = null;
        if (File.Exists(to)) {
            was = Disk.Stat(to); var h = Disk.Hash(to);
            if (h == rec.Hash) { seen?.Set(path, h, was.Value); return; }
            if (!replace && rec.Older.All(o => o.Hash != h)) throw DepotError.AlreadyHere;
        }
        Disk.MakeParent(to);
        try {
            await fetch(tmp).ConfigureAwait(false);
            if (Disk.Hash(tmp) != rec.Hash) throw DepotError.CopyMismatch;
            Disk.SetMtime(tmp, rec.Mtime);
            if (OperatingSystem.IsWindows()) File.SetAttributes(tmp, FileAttributes.Normal);
            if (was != null && File.Exists(to)) { if (Disk.Stat(to) != was) throw DepotError.AlreadyHere; remove(to); }
            Disk.Move(tmp, to);   // refuses if something appeared there meanwhile
            seen?.Set(path, rec.Hash, Disk.Stat(to));
        } finally { Disk.DropOwn(tmp); }
    }

    /// Reads the whole local file and confirms it is exactly what was submitted.
    public (FileStat Stat, string Sha, string Md5) ConfirmLocal(string path, FileRecord rec) {
        var st = Disk.Stat(Src(path)); var (sha, md5) = Disk.Sums(Src(path), true);
        return st.Size == rec.Size && sha == rec.Hash ? (st, sha, md5) : throw DepotError.NotSubmitted;
    }
    /// The caller has listed the file as away first, so stopping halfway can never look like a delete.
    public void DropLocal(string path, FileStat was, Action<string> remove) {
        if (Disk.Stat(Src(path)) != was) throw DepotError.NotSubmitted;
        remove(Src(path));
    }

    /// With `replace` this is a revert: edits that aren't submitted go to the Recycle Bin.
    public async Task<TransferOutcome> Get(IReadOnlyList<string> paths, AwayList away, bool replace = false, Action<string>? remove = null, Action<SubmitProgress>? progress = null) {
        CheckFolders();
        var m = LoadManifest(); var list = paths.Where(m.IsLive).ToList(); var follow = ToFollow(m); var total = list.Sum(p => follow.ContainsKey(p) ? 0 : m.Files[p].Size);
        Disk.CheckSpace(project.Source, total);
        var meter = new Meter(total, progress ?? (_ => { })); var o = new TransferOutcome();
        foreach (var p in list) {
            if (Halt.Asked) { o.Cancelled = true; break; }
            try {
                CheckFolders(); long got = 0;
                if (follow.TryGetValue(p, out var a) && Follow(a, p, m.Files[p])) { o.Done.Add(p); continue; }
                await Place(p, m.Files[p], replace, remove ?? Disk.Bin, tmp => { Disk.VerifiedCopy(Where(Current, p), tmp, n => { Halt.Check(); got += n; meter.Set(p, got); }); return Task.CompletedTask; });
                o.Done.Add(p);
            } catch (OperationCanceledException) { o.Cancelled = true; break; } catch (Exception e) { o.Failures.Add(new(p, Text.Say(e))); }
        }
        away.Remove(o.Done); return o;
    }

    public TransferOutcome KeepOnlyStored(IReadOnlyList<string> paths, AwayList away, Action<string>? remove = null, Action<SubmitProgress>? progress = null) {
        CheckFolders();
        var m = LoadManifest(); var meter = new Meter(paths.Sum(p => m.Files.GetValueOrDefault(p)?.Size ?? 0), progress ?? (_ => { })); var o = new TransferOutcome();
        var listed = paths.Except(away.Paths).ToList(); away.Insert(listed);
        try {
            foreach (var p in paths) {
                if (Halt.Asked) { o.Cancelled = true; break; }
                try {
                    CheckFolders();
                    if (!m.IsLive(p)) throw DepotError.NotSubmitted;
                    var sums = ConfirmLocal(p, m.Files[p]); var stored = Where(Current, p);
                    if (!File.Exists(stored) || Disk.Hash(stored) != m.Files[p].Hash) throw DepotError.StoredCopyMissing;
                    DropLocal(p, sums.Stat, remove ?? Disk.Bin);
                    meter.Set(p, m.Files[p].Size); o.Done.Add(p);
                } catch (OperationCanceledException) { o.Cancelled = true; break; } catch (Exception e) { o.Failures.Add(new(p, Text.Say(e))); }
            }
        } finally { away.Remove(listed.Except(o.Done)); }
        return o;
    }
}
