namespace Depot.Core;

/// A saved list of paths. Depot keeps two: files removed from the workspace, and files marked for delete.
/// If either is ever lost, its files just show as they are on the PC and wait for a decision.
public sealed class AwayList {
    readonly string file; readonly Lock gate = new(); HashSet<string> set;
    public AwayList(string file) { this.file = file; set = new(Json.Load<HashSet<string>>(file) ?? [], SamePath.Is); }
    public HashSet<string> Paths { get { lock (gate) return new(set, SamePath.Is); } }
    void Change(Action<HashSet<string>> f) {
        lock (gate) { var n = new HashSet<string>(set, SamePath.Is); f(n); if (n.SetEquals(set)) return; Json.Save(file, n); set = n; }
    }
    public void Insert(IEnumerable<string> p) => Change(s => s.UnionWith(p));
    public void Remove(IEnumerable<string> p) => Change(s => s.ExceptWith(p));
}

/// The submitted version of each file that this computer last had. It tells a file that is new from another computer apart from one deleted here,
/// and an edit made here apart from a copy that is only out of date.
public sealed class SeenList {
    public sealed record Base(string Hash, long Size, long Mtime);
    readonly string file; readonly Lock gate = new(); Dictionary<string, Base> items; bool started, unsaved;
    public SeenList(string file) { this.file = file; var d = Json.Load<Dictionary<string, Base>>(file); items = SamePath.Dictionary(d ?? []); started = d != null; }
    public Dictionary<string, Base> All() { lock (gate) return new(items, SamePath.Is); }
    public void Change(Action<Dictionary<string, Base>> f) {
        lock (gate) {
            var n = new Dictionary<string, Base>(items, SamePath.Is); f(n);
            if (started && !unsaved && n.Count == items.Count && n.All(k => items.TryGetValue(k.Key, out var b) && b == k.Value)) return;
            Json.Save(file, n); items = n; started = true; unsaved = false;
        }
    }
    /// A project from before this list existed: this computer had everything in it.
    public void Start(Manifest m, Project p) {
        lock (gate) if (started) return;
        Change(l => { if (p.HasSubmitted) foreach (var (k, r) in m.Files) if (!r.Deleted) l[k] = new(r.Hash, r.Size, r.Mtime); });
    }
    /// Saved with the next check of the folder. Until then nothing is lost: the check works it out again from the files.
    public void Set(string path, string hash, FileStat st) { lock (gate) { items[path] = new(hash, st.Size, st.Mtime); unsaved = true; } }
    /// With this, a file another computer deleted counts as a new one.
    public void Forget(IEnumerable<string> paths) => Change(l => { foreach (var p in paths) l.Remove(p); });
}

/// Remembers content checks so a file that was only re-saved isn't read on every scan.
public sealed class HashCache {
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (FileStat Stat, string Hash)> items = new();
    public string Hash(string path, FileStat stat, Func<string> make) {
        if (items.TryGetValue(path, out var hit) && hit.Stat == stat) return hit.Hash;
        var h = make(); items[path] = (stat, h); return h;
    }
}
