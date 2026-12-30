using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Depot.Core;

/// Times are seconds since 1970, exactly as the Mac app writes them, so both can read each other's files.
public static class Clock {
    public static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
    public static DateTime Local(double t) => DateTime.UnixEpoch.AddSeconds(t).ToLocalTime();
    public static double Of(DateTime d) => (d.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
}

/// Macs can store "é" as a plain e followed by an accent. To people it is the same name, so here it is too.
public sealed class SamePath : IEqualityComparer<string>, IComparer<string> {
    public static readonly SamePath Is = new();
    static string N(string s) => System.Text.Ascii.IsValid(s) || s.IsNormalized() ? s : s.Normalize();
    public bool Equals(string? a, string? b) => a == b || (a != null && b != null && !(System.Text.Ascii.IsValid(a) && System.Text.Ascii.IsValid(b)) && Norm(a) == Norm(b));
    public int GetHashCode(string s) => Norm(s).GetHashCode();
    public int Compare(string? a, string? b) => string.CompareOrdinal(a == null ? null : Norm(a), b == null ? null : Norm(b));
    static string Norm(string s) { try { return N(s); } catch (ArgumentException) { return s; } }
    public static Dictionary<string, T> Dictionary<T>(IEnumerable<KeyValuePair<string, T>> d) { var r = new Dictionary<string, T>(Is); foreach (var (k, v) in d) r[k] = v; return r; }
}

public static class Json {
    public static readonly JsonSerializerOptions Options = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    public static byte[] Write<T>(T v) => JsonSerializer.SerializeToUtf8Bytes(v, Options);
    /// Nil when the text isn't what was expected.
    public static T? Read<T>(ReadOnlySpan<byte> d) where T : class { try { return JsonSerializer.Deserialize<T>(d, Options); } catch (Exception e) when (e is JsonException or NotSupportedException) { return null; } }
    public static T? Load<T>(string file) where T : class { try { return Read<T>(File.ReadAllBytes(file)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } }
    public static void Save<T>(string file, T v) => Disk.WriteWhole(file, Write(v));
}

public sealed record Project {
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    /// Folder the user works in.
    public string Source { get; init; } = "";
    /// Folder that receives submits, when they don't go straight to Google Drive.
    public string Destination { get; init; } = "";
    /// How many older copies of each file to keep.
    public int KeepVersions { get; init; } = 5;
    public string[] Ignore { get; init; } = DefaultIgnore;
    /// Set after the first submit, so a missing history is an error and never looks like a new project.
    public bool HasSubmitted { get; init; }
    public bool UseDrive { get; init; } = true;
    /// The Google account this project belongs to, so it can't go to the wrong one.
    public string? DriveAccount { get; init; }
    /// Also reachable at C:\Depot\<name>, so other apps see the same path on every PC.
    public bool SamePath { get; init; }

    public static readonly string[] DefaultIgnore = [
        ".DS_Store", "._*", "Thumbs.db", "desktop.ini", "$RECYCLE.BIN", "System Volume Information", ".git", "*.blend[0-9]", "*.blend[0-9][0-9]", "*.blend@",
        "*.tmp", "*.swp", "~$*", "*.crdownload", "*.prlock", "*.lrcat.lock", "*.lrcat-lock",
    ];
    [JsonIgnore] public string Store => Path.Combine(Destination, Name);
}

public enum ChangeKind { Added, Updated, Deleted }

/// Size and the time of the last save, in nanoseconds since 1970.
public readonly record struct FileStat(long Size, long Mtime) { public double Date => Mtime / 1e9; }

public sealed record Change(string Path, ChangeKind Kind, long Size, double? Modified = null) {
    /// Chosen with Mark for Delete, so the file may still be on this PC until the submit.
    public bool Marked { get; init; }
    /// The file on this PC is an earlier submitted version, not an edit.
    public bool Behind { get; init; }
    /// Edited here, while another computer submitted a newer version.
    public bool Clash { get; init; }
    /// Whether the file is on this PC.
    public bool Here { get; init; } = true;
    /// The version in the history when this was noticed. 0: not there. -1: not known.
    public int Rev { get; init; } = -1;
    /// Where the same file was at the last submit, when it was moved or renamed since.
    public string? From { get; init; }
    public bool Renamed => Moves.IsRename(From, Path);
}

public sealed record Revision(int Rev, double Date, long Size, string Hash, string Archived, [property: JsonPropertyName("driveID")] string? DriveID = null);

public sealed record FileRecord(int Rev, long Size, long Mtime, string Hash, double Date, bool Deleted, Revision[] Older,
    [property: JsonPropertyName("driveID")] string? DriveID = null, double? Trashed = null, Moved? Moved = null) {
    /// Google Drive empties its bin after 30 days. Other submit folders follow the same rule.
    public const int BinDays = 30;
    public int DaysLeft(double? now = null) => Deleted && Trashed is { } t ? Math.Max(0, (int)Math.Ceiling(BinDays - ((now ?? Clock.Now) - t) / 86400)) : 0;
    [JsonIgnore] public bool CanBringBack => DaysLeft() > 0;
    public static readonly FileRecord Blank = new(0, 0, 0, "", 0, true, []);
    /// Every copy of it in Drive.
    [JsonIgnore] public IEnumerable<string> DriveIDs => Older.Select(r => r.DriveID).Prepend(DriveID).OfType<string>();
}

/// `Rev` is the version this submit created. For a delete, the last version before it.
/// `From` is the old path, when this submit moved or renamed the file. Its kind is then `Updated`, which older Depots understand.
public sealed record SubmittedFile(string Path, ChangeKind Kind, int Rev, long Size, string? From = null) { [JsonIgnore] public bool Renamed => Moves.IsRename(From, Path); }

public sealed record Submit(int Number, double Date, string Note, SubmittedFile[] Files, string? By = null) {
    /// "#11" and "11" find submit 11 (and 110). Anything else is looked for in the note and the file paths.
    public bool Matches(string text) {
        var t = text.Trim(); var n = t.StartsWith('#') ? t[1..] : t;
        if (t.Length == 0) return true;
        if (n.Length > 0 && n.All(char.IsAsciiDigit)) return Number.ToString().StartsWith(n, StringComparison.Ordinal);
        return Note.Contains(t, StringComparison.CurrentCultureIgnoreCase) || Files.Any(f => f.Path.Contains(t, StringComparison.CurrentCultureIgnoreCase) || f.From?.Contains(t, StringComparison.CurrentCultureIgnoreCase) == true);
    }
}

public sealed class Manifest {
    public int Format { get; set; } = 1;
    public Dictionary<string, FileRecord> Files { get; set => field = SamePath.Dictionary(value); } = new(SamePath.Is);
    public List<Submit> Submits { get; set; } = [];
    /// Records never change once made, so this is a true snapshot.
    public Manifest Copy() => new() { Format = Format, Files = Files, Submits = [.. Submits] };
    [JsonIgnore] public Submit? Last => Submits.Count > 0 ? Submits[^1] : null;
    [JsonIgnore] public int NextNumber => (Last?.Number ?? 0) + 1;
    public bool IsLive(string path) => Files.TryGetValue(path, out var r) && !r.Deleted;
    /// The computer that last submitted a file, or deleted it.
    public string? LastBy(string path) => Submits.LastOrDefault(s => s.Files.Any(f => SamePath.Is.Equals(f.Path, path) || SamePath.Is.Equals(f.From, path)))?.By;
    public byte[] Bytes() => Json.Write(this);
    /// Nil when it can't be read.
    public static Manifest? Parse(byte[] d) => Json.Read<Manifest>(d) is { Files: not null, Submits: not null } m ? m : null;
}

/// What a check of the project folder found.
public sealed class Scan {
    public List<Change> Changes = []; public required Manifest Manifest;
    /// Submitted by another computer and never on this one.
    public List<string> Fresh = [];
    /// Still on this computer, but deleted by another one.
    public List<Change> Gone = [];
    /// Moved by another computer. `Path` is the new place and `From` is where the copy on this computer still is.
    public List<Change> Moving = [];
}

public sealed record SubmitProgress(string Path, long DoneBytes, long TotalBytes);
public sealed record Failure(string Path, string Message);
public sealed record SubmitOutcome(Submit? Submit, List<Failure> Failures, bool Cancelled);
public sealed class TransferOutcome { public List<string> Done = []; public List<Failure> Failures = []; public bool Cancelled; }
