using System.Security.Cryptography;

namespace Depot.Core;

/// The file work every part of Depot shares. Paths inside a project always use "/", like in Drive and on the Mac.
public static class Disk {
    /// Where deleted things go. Set by the app to the Recycle Bin, and by the tests to something simpler.
    public static Action<string> Bin = Windows.Recycle;
    static readonly char[] bad = ['<', '>', ':', '"', '|', '?', '*', '\\'];
    static readonly HashSet<string> taken = new(["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })], StringComparer.OrdinalIgnoreCase);

    public static string At(string root, string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
    /// Whether Windows can store a file from the history under its own name, inside the project folder.
    public static bool CanStore(string path, bool? windows = null) => path.Length > 0 && path.Split('/').All(p => p is not ("" or "." or "..") &&
        (!(windows ?? OperatingSystem.IsWindows()) || (p.IndexOfAny(bad) < 0 && p.All(c => c >= ' ') && p[^1] is not ('.' or ' ') && !taken.Contains(p.Split('.')[0].TrimEnd()))));

    public static FileStat Stat(string file) {
        var i = new FileInfo(file);
        if (!i.Exists) throw new FileNotFoundException(null, file);
        return Of(i);
    }
    public static FileStat Of(FileInfo i) => new(i.Length, (i.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100);
    public static void SetMtime(string file, long ns) => File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch.AddTicks(ns / 100));

    /// Other apps may have the file open. Reading it is fine as long as they allow it.
    public static FileStream Open(string file, bool async = false) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, async ? FileOptions.Asynchronous | FileOptions.SequentialScan : FileOptions.SequentialScan);
    public static string Hex(ReadOnlySpan<byte> d) => Convert.ToHexStringLower(d);

    /// Reads a file once and gives its SHA-256, and its MD5 when asked.
    public static (string Sha, string Md5) Sums(string file, bool md5 = false, Action<long>? tick = null) {
        using var f = Open(file); using var a = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); using var b = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[1 << 20]; int n;
        while ((n = f.Read(buffer)) > 0) { Halt.Check(); a.AppendData(buffer, 0, n); if (md5) b.AppendData(buffer, 0, n); tick?.Invoke(n); }
        return (Hex(a.GetHashAndReset()), md5 ? Hex(b.GetHashAndReset()) : "");
    }
    public static string Hash(string file) => Sums(file).Sha;

    /// Copies, then reads the copy back to confirm it matches. Returns the content hash.
    public static string VerifiedCopy(string from, string to, Action<long> tick) {
        string sha;
        using (var i = Open(from)) using (var o = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1)) using (var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)) {
            var buffer = new byte[4 << 20]; int n;
            while ((n = i.Read(buffer)) > 0) { h.AppendData(buffer, 0, n); o.Write(buffer, 0, n); tick(n); }
            o.Flush(true); sha = Hex(h.GetHashAndReset());
        }
        return Hash(to) == sha ? sha : throw DepotError.CopyMismatch;
    }

    /// The file is either the old one or the new one, never half written.
    public static void WriteWhole(string file, byte[] d) {
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".new";
        try {
            using (var o = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { o.Write(d); o.Flush(true); }
            Retry(() => File.Move(tmp, file, true));
        } finally { DropOwn(tmp); }
    }
    /// Virus scanners and search can hold a new file for a moment.
    public static void Retry(Action f) {
        for (var i = 0; ; i++) try { f(); return; } catch (Exception e) when (i < 6 && OperatingSystem.IsWindows() && (e is UnauthorizedAccessException || (e is IOException && (e.HResult & 0xFFFF) is (32 or 33)))) { Thread.Sleep(20 << i); }
    }
    /// Only ever for a half-finished file that Depot itself made.
    public static void DropOwn(string file) { try { if (File.Exists(file)) File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    public static void MakeParent(string file) => Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    /// Fails if something is already there.
    public static void Move(string from, string to) => Retry(() => File.Move(from, to, false));
    /// The same file under two spellings: Windows ignores capitals.
    public static bool IsSame(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase) && File.Exists(a) && File.Exists(b);
    /// "name 2.txt", when "name.txt" is taken.
    public static string Free(string file) {
        var u = file; var ext = Path.GetExtension(file); var stem = file[..^ext.Length];
        for (var n = 2; File.Exists(u) || Directory.Exists(u); n++) u = $"{stem} {n}{ext}";
        return u;
    }
    /// "a (v1).txt"
    public static string Labelled(string path, string label) {
        var name = path[(path.LastIndexOf('/') + 1)..]; var dot = name.LastIndexOf('.');
        return dot <= 0 || dot == name.Length - 1 ? $"{path} ({label})" : $"{path[..^(name.Length - dot)]} ({label}){name[dot..]}";
    }

    public static bool Overlaps(string a, string b) {
        static string Norm(string p) => Path.TrimEndingDirectorySeparator(Real(Path.GetFullPath(p))).ToLowerInvariant() + Path.DirectorySeparatorChar;
        string x = Norm(a), y = Norm(b); return x.StartsWith(y, StringComparison.Ordinal) || y.StartsWith(x, StringComparison.Ordinal);
    }
    static string Real(string p) {
        try { return Directory.Exists(p) && new DirectoryInfo(p).ResolveLinkTarget(true) is { } t ? t.FullName : p; } catch (IOException) { return p; }
    }
    /// Room for new files, leaving a little spare.
    public static void CheckSpace(string folder, long need) {
        long have; try { have = new DriveInfo(Real(Path.GetFullPath(folder))).AvailableFreeSpace; } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return; }
        if (have < need + 200_000_000) throw DepotError.NoSpace(need, have);
    }

    /// The patterns in "Files to skip": * ? and [a-z], ignoring case.
    public static bool Fits(string pattern, string text) => Fits(pattern.ToLowerInvariant(), 0, text.ToLowerInvariant(), 0);
    static bool Fits(string p, int i, string t, int j) {
        int star = -1, mark = 0;
        while (j < t.Length) {
            if (i < p.Length && p[i] == '*') { star = i++; mark = j; continue; }
            if (i < p.Length && One(p, i, t[j], out var next)) { i = next; j++; continue; }
            if (star < 0) return false;
            i = star + 1; j = ++mark;
        }
        while (i < p.Length && p[i] == '*') i++;
        return i == p.Length;
    }
    static bool One(string p, int i, char c, out int next) {
        next = i + 1;
        if (p[i] == '?') return true;
        if (p[i] != '[') return p[i] == c;
        var end = p.IndexOf(']', Math.Min(p.Length, i + 2));
        if (end < 0) return c == '[';
        var k = i + 1; var not = p[k] is '!' or '^'; if (not) k++;
        var hit = false;
        for (; k < end; k++) if (k + 2 < end && p[k + 1] == '-') { hit |= c >= p[k] && c <= p[k + 2]; k += 2; } else hit |= p[k] == c;
        next = end + 1; return hit != not;
    }
}
