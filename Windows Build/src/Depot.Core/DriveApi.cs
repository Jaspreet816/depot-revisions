using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Depot.Core;

public sealed record DriveAccountInfo(string Email, long Used, long? Limit);
public sealed record DriveFile(string Id, string? Name = null, string? Size = null, string? Md5Checksum = null, string? Sha256Checksum = null, bool? Trashed = null, string? ModifiedTime = null, string[]? Parents = null) {
    [JsonIgnore] public double? Modified => DateTime.TryParse(ModifiedTime, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? Clock.Of(d) : null;
}
public sealed record UploadSession(string Id, string Url, long Size, long Mtime, string Parent);

/// The few Google Drive calls Depot needs, with retries.
public sealed class DriveApi {
    internal readonly TokenSource Tokens; readonly string home; readonly int chunk; internal readonly long Small; internal readonly double RetryUnit; readonly HttpClient http; double ahead;
    /// Google asked for fewer requests at once.
    internal volatile bool Limited;
    /// No bytes either way for this long counts as a lost connection.
    static readonly TimeSpan silence = TimeSpan.FromSeconds(90);
    const string FolderType = "application/vnd.google-apps.folder", Fields = "id,name,size,md5Checksum,sha256Checksum,trashed,modifiedTime,parents";

    /// `chunk` must be a multiple of 256 KB. Files up to 5 MB, the most Google allows, are sent in one request.
    public DriveApi(TokenSource tokens, GoogleEndpoints? endpoints = null, int chunk = 16 << 20, double retryUnit = 1) {
        Tokens = tokens; home = (endpoints ?? new()).Api; this.chunk = chunk; Small = Math.Min(chunk, 5_000_000); RetryUnit = retryUnit;
        http = new(new SocketsHttpHandler { MaxConnectionsPerServer = 32, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30), PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = Timeout.InfiniteTimeSpan };
    }
    /// The time by Google's clock, so computers with wrong clocks still agree.
    internal double Now => Clock.Now + Volatile.Read(ref ahead);

    sealed record Reply(int Code, byte[] Body, string? Location, string? Range);
    sealed record Call(HttpMethod Method, string Url, byte[]? Body = null, int Length = -1, string? Type = null, (string Name, string Value)[]? Headers = null, Action<long>? Sent = null);
    enum Verdict { Ok, Retry, Reauth }

    string Url(string path, params (string Name, string Value)[] q) => $"{home}/{path}?{string.Join('&', q.Select(p => p.Name + "=" + Uri.EscapeDataString(p.Value)))}";
    Task Pause(int attempt) => Halt.Sleep(RetryUnit * Math.Min(Math.Pow(2, attempt), 30) * (0.7 + 0.6 * Random.Shared.NextDouble()));

    sealed record Problem(Problem.Inner? Error) { public sealed record Inner(string? Message, Reason[]? Errors); public sealed record Reason([property: JsonPropertyName("reason")] string? Name); }
    Verdict Judge(int code, byte[] body, params int[] ok) {
        if (ok.Contains(code)) return Verdict.Ok;
        var e = Json.Read<Problem>(body)?.Error; var why = e?.Errors?.FirstOrDefault()?.Name ?? "";
        if (code == 429 || code == 403 && why is "rateLimitExceeded" or "userRateLimitExceeded") Limited = true;
        return code switch {
            401 => Verdict.Reauth,
            403 when why is "rateLimitExceeded" or "userRateLimitExceeded" => Verdict.Retry,
            403 when why == "storageQuotaExceeded" => throw DriveError.StorageFull,
            403 when why == "insufficientPermissions" => throw DriveError.MissingPermission,
            408 or 429 or >= 500 => Verdict.Retry,
            _ => throw DriveError.Refused(code, e?.Message ?? "no details")
        };
    }

    /// Sends the pieces one after another, so progress can be shown and a dead line noticed.
    sealed class Pieces(byte[] d, int length, Action<long> sent) : HttpContent {
        protected override bool TryComputeLength(out long n) { n = length; return true; }
        protected override Task SerializeToStreamAsync(Stream s, TransportContext? c) => SerializeToStreamAsync(s, c, default);
        protected override async Task SerializeToStreamAsync(Stream s, TransportContext? c, CancellationToken stop) {
            for (var at = 0; at < length;) { var n = Math.Min(128 << 10, length - at); await s.WriteAsync(d.AsMemory(at, n), stop).ConfigureAwait(false); at += n; sent(at); }
        }
    }

    /// One request, with the sign-in added. Network trouble becomes null. `into` receives the answer's stream instead of it being read into memory.
    async Task<Reply?> Once(Call c, string token, Func<HttpResponseMessage, Action, Task>? into = null) {
        var stop = Halt.Token; using var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop); void Alive() => quiet.CancelAfter(silence); Alive();
        try {
            using var r = new HttpRequestMessage(c.Method, c.Url); r.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            if (c.Body != null) r.Content = new Pieces(c.Body, c.Length < 0 ? c.Body.Length : c.Length, n => { Alive(); c.Sent?.Invoke(n); });
            if (c.Type != null) r.Content!.Headers.TryAddWithoutValidation("Content-Type", c.Type);
            foreach (var (n, v) in c.Headers ?? []) if (!r.Headers.TryAddWithoutValidation(n, v)) r.Content!.Headers.TryAddWithoutValidation(n, v);
            using var a = await http.SendAsync(r, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false); Alive();
            if (a.Headers.Date is { } d) Volatile.Write(ref ahead, Clock.Of(d.UtcDateTime) - Clock.Now);
            var code = (int)a.StatusCode; var body = Array.Empty<byte>();
            if (into != null && code is 200 or 206) await into!(a, Alive).ConfigureAwait(false); else body = await a.Content.ReadAsByteArrayAsync(quiet.Token).ConfigureAwait(false);
            return new(code, body, One(a, "Location"), One(a, "Range"));
        } catch (Exception e) when (e is HttpRequestException or HttpIOException or OperationCanceledException or System.Net.Sockets.SocketException) { stop.ThrowIfCancellationRequested(); return null; }
    }
    static string? One(HttpResponseMessage a, string n) => a.Headers.NonValidated.TryGetValues(n, out var v) ? v.ToString() : null;

    async Task<Reply> Send(Call c, params int[] ok) {
        if (ok.Length == 0) ok = [200];
        var token = await Tokens.Token().ConfigureAwait(false); var again = false;
        for (var i = 0; i < 6; i++) {
            if (i > 0) await Pause(i - 1).ConfigureAwait(false);
            if (await Once(c, token).ConfigureAwait(false) is not { } r) continue;
            var v = Judge(r.Code, r.Body, ok);
            if (v == Verdict.Reauth) {
                if (again) throw DriveError.SignInExpired;
                again = true; token = await Tokens.Token(token).ConfigureAwait(false);
                if (await Once(c, token).ConfigureAwait(false) is not { } r2) continue;
                r = r2; v = Judge(r.Code, r.Body, ok);
                if (v == Verdict.Reauth) throw DriveError.SignInExpired;
            }
            if (v == Verdict.Ok) return r;
        }
        throw DriveError.Offline;
    }
    static T Read<T>(byte[] d) where T : class => Json.Read<T>(d) ?? throw DriveError.Refused(200, "an answer Depot didn’t understand");
    const string JsonType = "application/json; charset=UTF-8";

    // MARK: Calls

    sealed record About(About.Person User, About.Quota StorageQuota) { public sealed record Person(string EmailAddress); public sealed record Quota(string? Limit = null, string? Usage = null); }
    public async Task<DriveAccountInfo> Account() {
        var r = Read<About>((await Send(new(HttpMethod.Get, Url("drive/v3/about", ("fields", "user(emailAddress),storageQuota(limit,usage)")))).ConfigureAwait(false)).Body);
        return new(r.User.EmailAddress, long.TryParse(r.StorageQuota.Usage, out var u) ? u : 0, long.TryParse(r.StorageQuota.Limit, out var l) ? l : null);
    }
    sealed record IdList(string[] Ids);
    internal async Task<string[]> NewIDs(int n) => Read<IdList>((await Send(new(HttpMethod.Get, Url("drive/v3/files/generateIds", ("count", n.ToString()), ("space", "drive"), ("type", "files")))).ConfigureAwait(false)).Body).Ids;

    sealed record FileList(DriveFile[] Files, string? NextPageToken = null);
    static string Quote(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
    internal async Task<DriveFile?> Find(string name, string parent, bool folder) {
        var q = $"name = {Quote(name)} and '{parent}' in parents and trashed = false and mimeType {(folder ? "=" : "!=")} '{FolderType}'";
        var r = Read<FileList>((await Send(new(HttpMethod.Get, Url("drive/v3/files", ("q", q), ("orderBy", "createdTime"), ("pageSize", "100"), ("fields", $"files({Fields})")))).ConfigureAwait(false)).Body);
        return r.Files.FirstOrDefault(f => f.Name == name);   // Drive's name search ignores case; our folders don't
    }
    async Task<List<DriveFile>> List(string q, string fields) {
        var all = new List<DriveFile>(); string? page = null;
        do {
            (string, string)[] p = [("q", q), ("orderBy", "createdTime"), ("pageSize", "200"), ("fields", $"nextPageToken,files({fields})")];
            var r = Read<FileList>((await Send(new(HttpMethod.Get, Url("drive/v3/files", page == null ? p : [.. p, ("pageToken", page)]))).ConfigureAwait(false)).Body);
            all.AddRange(r.Files); page = r.NextPageToken;
        } while (page != null);
        return all;
    }
    /// Names of the projects already in Drive.
    public async Task<List<string>> ProjectNames() {
        if (await Find("Depot", "root", true).ConfigureAwait(false) is not { } depot) return [];
        var r = await List($"'{depot.Id}' in parents and trashed = false and mimeType = '{FolderType}'", "id,name").ConfigureAwait(false);
        return [.. r.Select(f => f.Name).OfType<string>().Order(Text.Natural)];
    }
    /// Every file directly inside a folder, oldest first.
    internal Task<List<DriveFile>> FilesIn(string parent) => List($"'{parent}' in parents and trashed = false and mimeType != '{FolderType}'", Fields);
    /// Null when the file no longer exists.
    internal async Task<DriveFile?> Info(string id) { var r = await Send(new(HttpMethod.Get, Url($"drive/v3/files/{id}", ("fields", Fields))), 200, 404).ConfigureAwait(false); return r.Code == 404 ? null : Read<DriveFile>(r.Body); }

    /// Uses an ID made beforehand, so a repeated request can't create two.
    internal async Task<string> Create(string name, string parent, bool folder, string? id = null) {
        id ??= (await NewIDs(1).ConfigureAwait(false))[0];
        await Send(new(HttpMethod.Post, Url("drive/v3/files", ("fields", "id")), Json.Write(new { id, name, parents = new[] { parent }, mimeType = folder ? FolderType : "application/json" }), Type: JsonType), 200, 409).ConfigureAwait(false);
        return id;
    }
    /// False when the file no longer exists in Drive.
    async Task<bool> Patch(string id, object change, params (string, string)[] q) => (await Send(new(HttpMethod.Patch, Url($"drive/v3/files/{id}", [.. q, ("fields", "id")]), Json.Write(change), Type: JsonType), 200, 404).ConfigureAwait(false)).Code == 200;
    internal Task<bool> Move(string id, string from, string to, string name) => from == to ? Patch(id, new { name }) : from.Length == 0 ? Patch(id, new { name }, ("addParents", to)) : Patch(id, new { name }, ("addParents", to), ("removeParents", from));
    internal Task<bool> Trash(string id) => Patch(id, new { trashed = true });
    internal Task<bool> Untrash(string id) => Patch(id, new { trashed = false });
    internal async Task<byte[]> Load(string id) => (await Send(new(HttpMethod.Get, Url($"drive/v3/files/{id}", ("alt", "media")))).ConfigureAwait(false)).Body;
    internal async Task<DriveFile> Replace(string id, byte[] d) => Read<DriveFile>((await Send(new(HttpMethod.Patch, Url($"upload/drive/v3/files/{id}", ("uploadType", "media"), ("fields", Fields)), d, Type: "application/json")).ConfigureAwait(false)).Body);

    /// Carries on from what already arrived when the line drops.
    internal async Task Download(string id, string to, Action<long>? got = null) {
        var token = await Tokens.Token().ConfigureAwait(false); long have = 0;
        await using var f = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
        for (int stuck = 0, reauths = 0; stuck < 6;) {
            Halt.Check(); var before = have;
            var r = await Once(new(HttpMethod.Get, Url($"drive/v3/files/{id}", ("alt", "media")), Headers: have > 0 ? [("Range", $"bytes={have}-")] : null), token, async (a, alive) => {
                if (a.StatusCode != HttpStatusCode.PartialContent || a.Content.Headers.ContentRange?.From != have) have = 0;
                f.SetLength(have); f.Position = have;
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(Halt.Token); await using var s = await a.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false); var buffer = new byte[256 << 10];
                while (true) {
                    stop.CancelAfter(silence); var n = await s.ReadAsync(buffer, stop.Token).ConfigureAwait(false); alive();
                    if (n == 0) break;
                    await f.WriteAsync(buffer.AsMemory(0, n), Halt.Token).ConfigureAwait(false); have += n; got?.Invoke(have);
                }
                if (a.Content.Headers.ContentLength is { } want && have < want + (a.StatusCode == HttpStatusCode.PartialContent ? a.Content.Headers.ContentRange!.From!.Value : 0)) throw new HttpRequestException("cut short");
            }).ConfigureAwait(false);
            if (r != null) {
                if (r.Code == 404) throw DepotError.VersionGone;
                if (r.Code == 416) { have = 0; stuck++; continue; }
                switch (Judge(r.Code, r.Body, 200, 206)) {
                    case Verdict.Ok: await f.FlushAsync().ConfigureAwait(false); f.Flush(true); return;
                    case Verdict.Reauth: if (++reauths > 3) throw DriveError.SignInExpired; token = await Tokens.Token(token).ConfigureAwait(false); continue;
                }
            }
            stuck = have > before ? 1 : stuck + 1; await Pause(stuck - 1).ConfigureAwait(false);
        }
        throw DriveError.Offline;
    }

    static byte[] AboutFile(string id, string name, string parent, FileStat st) =>
        Json.Write(new { id, name, parents = new[] { parent }, modifiedTime = DateTime.UnixEpoch.AddTicks(st.Mtime / 100).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) });

    // MARK: Small upload

    /// Sends a small file in one request, name and contents together. The ID is made beforehand, so a repeated request can't create two.
    internal async Task<(DriveFile File, string Sha)> UploadSmall(string file, string id, string name, string parent, FileStat st, Action<long> sent) {
        sent(0);
        var edge = "depot-" + Guid.NewGuid().ToString("N"); var size = (int)st.Size;
        byte[] head = [.. System.Text.Encoding.ASCII.GetBytes($"--{edge}\r\nContent-Type: {JsonType}\r\n\r\n"), .. AboutFile(id, name, parent, st), .. System.Text.Encoding.ASCII.GetBytes($"\r\n--{edge}\r\n\r\n")];
        var tail = System.Text.Encoding.ASCII.GetBytes($"\r\n--{edge}--\r\n"); var b = new byte[head.Length + size + tail.Length];
        head.CopyTo(b, 0); tail.CopyTo(b, head.Length + size);
        await using (var f = Disk.Open(file, true)) if (f.Length != size || await f.ReadAtLeastAsync(b.AsMemory(head.Length, size), size, false, Halt.Token).ConfigureAwait(false) != size) throw DepotError.ChangedWhileCopying;
        var r = await Send(new(HttpMethod.Post, Url("upload/drive/v3/files", ("uploadType", "multipart"), ("fields", Fields)), b, Type: $"multipart/related; boundary={edge}", Sent: n => sent(Math.Clamp(n - head.Length, 0, size))), 200, 409).ConfigureAwait(false);
        // 409: it did arrive, but the answer got lost.
        var got = r.Code == 409 ? await Info(id).ConfigureAwait(false) ?? throw DriveError.Checksum : Read<DriveFile>(r.Body);
        var mine = Disk.Hex(SHA256.HashData(b.AsSpan(head.Length, size)));
        if (!(got.Sha256Checksum is { } s ? s == mine : got.Md5Checksum is { } m && m == Disk.Hex(MD5.HashData(b.AsSpan(head.Length, size))))) throw DriveError.Checksum;
        sent(size); return (got, mine);
    }

    // MARK: Resumable upload

    internal async Task<UploadSession> StartUpload(string id, string name, string parent, FileStat st) {
        var r = await Send(new(HttpMethod.Post, Url("upload/drive/v3/files", ("uploadType", "resumable"), ("fields", Fields)), AboutFile(id, name, parent, st), Type: JsonType,
            Headers: [("X-Upload-Content-Length", st.Size.ToString())])).ConfigureAwait(false);
        return new(id, r.Location ?? throw DriveError.Refused(200, "no upload address"), st.Size, st.Mtime, parent);
    }
    /// Sends the file, carrying on from wherever Google says it got to. Null means the session is too old to continue.
    internal async Task<(DriveFile File, string Sha)?> Upload(string file, UploadSession s, bool resuming, Action<long> sent) {
        await using var f = Disk.Open(file, true); using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long hashed = 0, offset = 0; DriveFile? finished = null; int stuck = 0, reauths = 0; var buffer = new byte[(int)Math.Min(chunk, Math.Max(1, s.Size))]; var token = await Tokens.Token().ConfigureAwait(false);
        void Take(ReadOnlySpan<byte> d, long start) {   // each byte is counted once even if it is sent twice
            var skip = hashed - start; if (skip < 0 || skip >= d.Length) return;
            var fresh = d[(int)skip..]; sha.AppendData(fresh); md5.AppendData(fresh); hashed += fresh.Length;
        }
        async Task HashUp(long end) {
            if (hashed >= end) return;
            f.Position = hashed; var b = new byte[1 << 20];
            while (hashed < end) { var n = await f.ReadAsync(b.AsMemory(0, (int)Math.Min(b.Length, end - hashed)), Halt.Token).ConfigureAwait(false); if (n == 0) throw DepotError.ChangedWhileCopying; Take(b.AsSpan(0, n), hashed); }
        }
        // False when the session is gone.
        async Task<bool> Apply(Reply r) {
            if (r.Code is 200 or 201) { finished = Read<DriveFile>(r.Body); return true; }
            if (r.Code != 308) return false;
            var at = r.Range?.Split('-') is { Length: 2 } p && long.TryParse(p[1], out var n) ? n + 1 : 0;
            if (at > offset) stuck = 0;
            offset = Math.Min(at, s.Size); await HashUp(offset).ConfigureAwait(false); return true;
        }
        Task<Reply> Position() => Send(new(HttpMethod.Put, s.Url, [], Headers: [("Content-Range", $"bytes */{s.Size}")]), 200, 201, 308, 404, 410);

        if (resuming && !await Apply(await Position().ConfigureAwait(false)).ConfigureAwait(false)) return null;
        while (finished == null) {
            Halt.Check(); var start = offset; sent(start);
            var want = (int)Math.Min(chunk, s.Size - start); f.Position = start;
            if (await f.ReadAtLeastAsync(buffer.AsMemory(0, want), want, false, Halt.Token).ConfigureAwait(false) != want) throw DepotError.ChangedWhileCopying;
            Take(buffer.AsSpan(0, want), start);
            var r = await Once(new(HttpMethod.Put, s.Url, buffer, want, Headers: s.Size > 0 ? [("Content-Range", want == 0 ? $"bytes */{s.Size}" : $"bytes {start}-{start + want - 1}/{s.Size}")] : null, Sent: n => sent(start + n)), token).ConfigureAwait(false);
            if (r != null) switch (Judge(r.Code, r.Body, 200, 201, 308, 404, 410)) {
                case Verdict.Ok:
                    if (!await Apply(r).ConfigureAwait(false)) return null;
                    if (finished != null || offset > start) continue;
                    break;
                case Verdict.Reauth:
                    if (++reauths >= 3) throw DriveError.SignInExpired;
                    token = await Tokens.Token(token).ConfigureAwait(false); continue;
            }
            if (++stuck >= 6) throw DriveError.Offline;
            await Pause(stuck - 1).ConfigureAwait(false);
            if (!await Apply(await Position().ConfigureAwait(false)).ConfigureAwait(false)) return null;
        }
        await HashUp(s.Size).ConfigureAwait(false); sent(s.Size);
        string mine = Disk.Hex(sha.GetHashAndReset()), other = Disk.Hex(md5.GetHashAndReset());
        return (finished.Sha256Checksum is { } a ? a == mine : finished.Md5Checksum is { } b && b == other) ? (finished, mine) : throw DriveError.Checksum;
    }
}
