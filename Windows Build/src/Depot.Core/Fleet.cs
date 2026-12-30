namespace Depot.Core;

public sealed record Computer(string Id, string Name, double Used, bool Mine, bool LoggedOut);
/// Who has a file checked out.
public sealed record Holder(string Name, double Since, bool Mine);

/// The computers sharing one Google account: their names, what each has checked out, and whose turn it is to submit.
/// Each computer writes only its own small file in Drive ("Depot/Computer <id>.json") and reads the others', so two can never overwrite each other.
/// To claim something, a computer writes its claim and then reads the others' files. Whoever writes second is sure to see the first one and steps back.
public sealed class Fleet : Actor {
    sealed record Claim(string Id, double Since);
    /// Shared with the Mac app: don't rename anything here.
    sealed class Page {
        public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string SignIn { get; set; } = "";
        public SortedDictionary<string, SortedDictionary<string, Claim>> Out { get; set { field = new(SamePath.Is); foreach (var (p, o) in value) { var n = field[p] = new(SamePath.Is); foreach (var (k, c) in o) n[k] = c; } } } = new(SamePath.Is);   // project, then path
        public SortedSet<string> Over { get; set; } = new(StringComparer.Ordinal);                       // claims of other computers that this one took over
        public SortedDictionary<string, string> Submitting { get; set; } = new(StringComparer.Ordinal);  // project, and a mark for this submit
        public SortedSet<string> Ended { get; set; } = new(StringComparer.Ordinal);                      // sign-ins closed with Log Out All Computers
        public bool Same(Page o) => Json.Write(this).AsSpan().SequenceEqual(Json.Write(o));
        public Page Copy() => new() { Id = Id, Name = Name, SignIn = SignIn, Out = Out, Over = new(Over, StringComparer.Ordinal), Submitting = new(Submitting, StringComparer.Ordinal), Ended = new(Ended, StringComparer.Ordinal) };
        public void Drop(string project, IEnumerable<string> paths) { if (!Out.TryGetValue(project, out var o)) return; foreach (var p in paths) o.Remove(p); if (o.Count == 0) Out.Remove(project); }
        /// A check out goes along with its file.
        public void Follow(string project, IReadOnlyDictionary<string, string>? moved) { if (moved != null && Out.TryGetValue(project, out var o)) foreach (var (a, b) in moved) if (o.Remove(a, out var c)) o[b] = c; }
    }
    sealed record Known(string File, string? Md5, double Used, Page Page);

    /// A submit renews its turn every minute. After five quiet minutes (a crash, or a PC that went to sleep) others may go ahead.
    const double Quiet = 300, Touch = 600;

    readonly DriveApi api; readonly string me, cache, signIn; string name;
    Dictionary<string, Known> pages; readonly HashSet<string> held = []; string? depot; Task tail = Task.CompletedTask;

    public Fleet(DriveApi api, string id, string name, string signIn, string cache) {
        this.api = api; me = id; this.name = name; this.signIn = signIn; this.cache = cache;
        pages = Json.Load<Dictionary<string, Known>>(cache) ?? [];
    }
    public Task<string> Name() => On(() => Task.FromResult(name));

    // MARK: What is known, without asking Drive

    HashSet<string> Voided() => [.. pages.Values.SelectMany(k => k.Page.Over)];
    List<(Page Page, Claim Claim)> Others(string project, string path, HashSet<string> voided) =>
        [.. pages.Values.Where(k => k.Page.Id != me && k.Page.Out.TryGetValue(project, out var o) && o.TryGetValue(path, out var c) && !voided.Contains(c.Id)).Select(k => (k.Page, k.Page.Out[project][path]))];
    public Task<Dictionary<string, Holder>> Holders(string project) => On(() => {
        var voided = Voided(); var best = new Dictionary<string, (string Id, Holder Holder)>(SamePath.Is);
        foreach (var k in pages.Values) if (k.Page.Out.TryGetValue(project, out var o)) foreach (var (path, c) in o)
            if (!voided.Contains(c.Id) && (!best.TryGetValue(path, out var b) || string.CompareOrdinal(c.Id, b.Id) < 0)) best[path] = (c.Id, new(k.Page.Id == me ? name : k.Page.Name, c.Since, k.Page.Id == me));
        return Task.FromResult(best.ToDictionary(b => b.Key, b => b.Value.Holder, SamePath.Is));
    });
    public Task<List<Computer>> Computers() => On(() => {
        var ended = pages.Values.SelectMany(k => k.Page.Ended).ToHashSet();
        return Task.FromResult(pages.Values.Select(k => new Computer(k.Page.Id, k.Page.Id == me ? name : k.Page.Name, k.Used, k.Page.Id == me, ended.Contains(k.Page.SignIn))).OrderByDescending(c => c.Mine).ThenByDescending(c => c.Used).ToList());
    });
    bool LoggedOut => signIn.Length > 0 && pages.Values.Any(k => k.Page.Ended.Contains(signIn));
    /// Another computer pressed Log Out All Computers.
    public Task<bool> IsLoggedOut() => On(() => Task.FromResult(LoggedOut));

    // MARK: Reading and writing

    /// One at a time: every window of this account shares the same file. Stopping a submit doesn't stop this halfway.
    Task<T> InTurn<T>(Func<Task<T>> work) => On(() => {
        var before = tail;
        var t = Halt.Shield(async () => { try { await before; } catch { } return await work(); });
        tail = t; return t;
    });
    Task InTurn(Func<Task> work) => InTurn(async () => { await work(); return 0; });
    async Task<string?> Folder(bool make) {
        depot ??= (await api.Find("Depot", "root", true))?.Id;
        if (depot == null && make) depot = await api.Create("Depot", "root", true);
        return depot;
    }
    void Save() { try { Json.Save(cache, pages); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    /// `sure` reads every file itself instead of trusting the list, which can be a moment behind.
    async Task Pull(bool sure = false, bool make = false) {
        depot = null;
        if (await Folder(make) is not { } d) { pages = pages.Where(p => p.Key == me).ToDictionary(p => p.Key, p => p.Value with { File = "" }); Save(); return; }
        var now = new Dictionary<string, Known>();
        foreach (var f in await api.FilesIn(d)) {
            if (f.Name is not { } n || !n.StartsWith("Computer ", StringComparison.Ordinal) || !n.EndsWith(".json", StringComparison.Ordinal)) continue;
            var id = n[9..^5]; if (now.ContainsKey(id)) continue;
            if (pages.TryGetValue(id, out var k) && k.File == f.Id && k.Md5 == f.Md5Checksum && (!sure || id == me)) { now[id] = k with { Used = f.Modified ?? k.Used }; continue; }
            try { if (Json.Read<Page>(await api.Load(f.Id)) is { } p && p.Id == id) now[id] = new(f.Id, f.Md5Checksum, f.Modified ?? 0, p); } catch (DriveError e) when (e.Kind == "refused") { }
        }
        // Not in the list: gone, or so new that the list doesn't have it yet.
        foreach (var (id, k) in pages) if (!now.ContainsKey(id) && k.File.Length > 0) {
            if (await api.Info(k.File) is { } f && f.Trashed != true) now[id] = k; else if (id == me) now[id] = k with { File = "" };
        }
        pages = now; Save();
    }
    Page Mine() {
        var p = pages.TryGetValue(me, out var k) ? k.Page.Copy() : new Page { Id = me };
        p.Name = name; p.SignIn = signIn;
        foreach (var s in p.Submitting.Keys.Where(s => !held.Contains(s)).ToList()) p.Submitting.Remove(s);   // left over from a crash
        var gone = Voided();
        foreach (var (project, o) in p.Out.ToList()) p.Drop(project, o.Where(c => gone.Contains(c.Value.Id)).Select(c => c.Key).ToList());
        return p;
    }
    async Task Put(Page p) {
        p = p.Copy(); var d = Json.Write(p);
        for (var again = false; ; again = true) {
            if (!pages.TryGetValue(me, out var k) || k.File.Length == 0) pages[me] = new(await api.Create($"Computer {me}.json", (await Folder(true))!, false), null, api.Now, p);
            try { var f = await api.Replace(pages[me].File, d); pages[me] = new(f.Id, f.Md5Checksum, api.Now, p); Save(); return; }
            catch (DriveError e) when (e is { Kind: "refused", Code: 404 } && !again) { pages[me] = pages[me] with { File = "" }; }
        }
    }

    /// Reads what the other computers are doing, and shows them this one is in use.
    public Task Refresh() => InTurn(async () => {
        await Pull();
        if (depot == null || LoggedOut) return;
        var p = Mine(); var k = pages.GetValueOrDefault(me);
        if (k == null || k.File.Length == 0 || !k.Page.Same(p) || api.Now - k.Used > Touch) await Put(p);
    });
    public Task Rename(string n) => On(() => { name = n; return InTurn(async () => { await Pull(); await Put(Mine()); }); });

    // MARK: Check Out

    static string NewID() => Guid.NewGuid().ToString().ToUpperInvariant();
    Task StepBack() => Task.Delay(TimeSpan.FromSeconds(api.RetryUnit * (0.2 + 1.8 * Random.Shared.NextDouble())));

    /// Returns the files that couldn't be checked out, with the computer that has each.
    public Task<Dictionary<string, string>> CheckOut(IReadOnlyCollection<string> paths, string project, bool takeOver = false) => InTurn(async () => {
        var want = paths.ToList(); var refused = new Dictionary<string, string>();
        for (var i = 0; i < 4 && want.Count > 0; i++) {
            await Pull(true, true);
            var p = Mine(); var added = new List<string>(); var voided = Voided(); var now = api.Now;
            foreach (var path in want) {
                var theirs = Others(project, path, voided);
                if (theirs.Count > 0) {
                    if (!takeOver || i > 0) { refused[path] = theirs[0].Page.Name; continue; }
                    p.Over.UnionWith(theirs.Select(t => t.Claim.Id));
                } else if (p.Out.TryGetValue(project, out var o) && o.ContainsKey(path)) continue;
                if (!p.Out.ContainsKey(project)) p.Out[project] = new(SamePath.Is);
                p.Out[project][path] = new(NewID(), now); added.Add(path);
            }
            if (added.Count == 0) break;
            await Put(p); await Pull(true);
            var after = Voided();
            want = [.. added.Where(a => Others(project, a, after).Count > 0)];
            if (want.Count == 0) break;
            // Another computer did the same at the same moment: both step back, wait a little and try again.
            foreach (var path in want) refused[path] = Others(project, path, after)[0].Page.Name;
            p.Drop(project, want); await Put(p);
            if (i == 3) break;
            await StepBack(); foreach (var path in want) refused.Remove(path);
        }
        return refused;
    });
    public Task UndoCheckOut(IReadOnlyCollection<string> paths, string project) => InTurn(async () => {
        await Pull(); var p = Mine(); p.Drop(project, paths);
        if (!pages.TryGetValue(me, out var k) || !k.Page.Same(p)) await Put(p);
    });

    // MARK: Taking turns to submit

    string? Busy(string project) => pages.Values.FirstOrDefault(k => k.Page.Id != me && k.Page.Submitting.ContainsKey(project) && api.Now - k.Used < Quiet)?.Page.Name;
    internal Task Lock(string project) => On(async () => {
        while (held.Contains(project)) await Task.Delay(100);
        held.Add(project);
        try {
            await InTurn(async () => {
                var other = "";
                for (var i = 0; i < 4; i++) {
                    await Pull(true, true);
                    if (Busy(project) is { } n) throw DepotError.SubmittingElsewhere(n);
                    var p = Mine(); p.Submitting[project] = NewID();
                    await Put(p); await Pull(true);
                    if (Busy(project) is not { } o) return;
                    other = o; p.Submitting.Remove(project); await Put(p); await StepBack();
                }
                throw DepotError.SubmittingElsewhere(other);
            });
        } catch { held.Remove(project); throw; }
    });
    /// Keeps the turn during a long submit.
    internal async Task Renew() { try { await InTurn(() => Put(Mine())); } catch (DepotError) { } }
    /// If this can't be sent, the turn runs out by itself.
    internal async Task Unlock(string project, IReadOnlyCollection<string> release, IReadOnlyDictionary<string, string>? moved = null) {
        try { await On(() => { held.Remove(project); return InTurn(async () => { var p = Mine(); p.Drop(project, release); p.Follow(project, moved); await Put(p); }); }); } catch (DepotError) { }
    }

    // MARK: Log Out All Computers

    /// Tells every computer to forget its sign-in, then asks Google to cancel Depot's access.
    public async Task LogOutAll() {
        await InTurn(async () => {
            await Pull(true, true);
            var p = Mine(); p.Ended.UnionWith(pages.Values.Select(k => k.Page.SignIn).Append(signIn).Where(s => s.Length > 0)); await Put(p);
        });
        await api.Tokens.Revoke();
    }
}
