using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Depot.Core;

public sealed record ClientKey(string Id, string Secret) {
    sealed record Inner([property: JsonPropertyName("client_id")] string? Id = null, [property: JsonPropertyName("client_secret")] string? Secret = null);
    sealed record Outer(Inner? Installed = null, Inner? Web = null);
    /// Reads the file downloaded from Google Cloud. Only the ID and secret are used; any addresses in it are ignored.
    public static ClientKey From(byte[] file) {
        const string wrong = "That isn’t a Google sign-in key file. Choose the JSON file you downloaded from Google Cloud.";
        var o = Json.Read<Outer>(file) ?? throw DriveError.BadKeyFile(wrong);
        return o.Installed?.Id is { } id ? new(id, o.Installed.Secret ?? "") : throw DriveError.BadKeyFile(o.Web != null ? "That key was made for a website. Create one with the type “Desktop app”." : wrong);
    }
}

public sealed class GoogleEndpoints {
    public string Auth = "https://accounts.google.com/o/oauth2/v2/auth", Token = "https://oauth2.googleapis.com/token", Api = "https://www.googleapis.com", Revoke = "https://oauth2.googleapis.com/revoke";
    public GoogleEndpoints() { }
    /// Everything on one test server.
    public GoogleEndpoints(string test) { Auth = test + "/auth"; Token = test + "/token"; Api = test; Revoke = test + "/revoke"; }
}

/// Hands out short-lived access tokens, renewing them with the saved sign-in.
public sealed class TokenSource(ClientKey key, string refreshToken, GoogleEndpoints? endpoints = null) {
    readonly GoogleEndpoints at = endpoints ?? new(); readonly Lock gate = new(); (string Token, double End)? current; Task<string>? renewing;
    internal Task<string> Token(string? rejected = null) {
        if (refreshToken.Length == 0) throw DriveError.NotSignedIn;
        lock (gate) {
            if (current is { } c && c.Token != rejected && c.End > Clock.Now) return Task.FromResult(c.Token);
            if (renewing is { IsCompleted: false }) return renewing;
            return renewing = Halt.Shield(Renew);
        }
    }
    async Task<string> Renew() {
        await Task.Yield();
        for (var i = 0; i < 4; i++) {
            if (i > 0) await Task.Delay(i * 1000).ConfigureAwait(false);
            if (await GoogleSignIn.Post(at.Token, ("client_id", key.Id), ("client_secret", key.Secret), ("refresh_token", refreshToken), ("grant_type", "refresh_token")).ConfigureAwait(false) is not { } r) continue;
            if (r.Error == "invalid_grant") throw DriveError.SignInExpired;
            if (r.Access is not { } t) throw DriveError.Refused(400, r.Error ?? "sign-in");
            lock (gate) current = (t, Clock.Now + (r.Expires ?? 3600) - 120);
            return t;
        }
        throw DriveError.Offline;
    }
    /// Asks Google to cancel this sign-in and the access that came with it.
    internal async Task Revoke() {
        var c = await GoogleSignIn.PostCode(at.Revoke, ("token", refreshToken)).ConfigureAwait(false);
        if (c == 0) throw DriveError.Offline;
        if (c is not (200 or 400)) throw DriveError.Refused(c, "log out");   // 400: already cancelled
        lock (gate) current = null;
    }
}

public static class GoogleSignIn {
    public const string Scope = "https://www.googleapis.com/auth/drive.file";
    internal sealed record Reply([property: JsonPropertyName("access_token")] string? Access = null, [property: JsonPropertyName("refresh_token")] string? Refresh = null, [property: JsonPropertyName("expires_in")] double? Expires = null, string? Scope = null, string? Error = null);
    static readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    static async Task<HttpResponseMessage?> Ask(string url, (string, string)[] form) {
        try { return await http.PostAsync(url, new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Item1, f.Item2)))).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return null; }
    }
    internal static async Task<int> PostCode(string url, params (string, string)[] form) { using var r = await Ask(url, form).ConfigureAwait(false); return (int?)r?.StatusCode ?? 0; }
    /// Null when Google couldn't be reached.
    internal static async Task<Reply?> Post(string url, params (string, string)[] form) {
        using var r = await Ask(url, form).ConfigureAwait(false);
        return r == null || (int)r.StatusCode >= 500 ? null : Json.Read<Reply>(await r.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
    }
    static string Url64(byte[] d) => Convert.ToBase64String(d).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// Opens Google's page in the browser and waits for the answer on this PC only. Returns the refresh token.
    public static async Task<string> SignIn(ClientKey key, GoogleEndpoints at, Action<string> open, CancellationToken stop = default) {
        string verifier = Url64(RandomNumberGenerator.GetBytes(32)), state = Url64(RandomNumberGenerator.GetBytes(32));
        using var door = new TcpListener(IPAddress.Loopback, 0); door.Start();
        var back = $"http://127.0.0.1:{((IPEndPoint)door.LocalEndpoint).Port}";
        (string, string)[] q = [("client_id", key.Id), ("redirect_uri", back), ("response_type", "code"), ("scope", Scope), ("state", state), ("code_challenge", Url64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
            ("code_challenge_method", "S256"), ("access_type", "offline"), ("prompt", "select_account consent")];
        open(at.Auth + "?" + string.Join('&', q.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2))));
        string code;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop)) {
            limit.CancelAfter(TimeSpan.FromMinutes(10));
            try { code = await Catch(door, state, limit.Token).ConfigureAwait(false); } catch (OperationCanceledException) { throw DriveError.SignInCancelled; }
        }
        var r = await Post(at.Token, ("client_id", key.Id), ("client_secret", key.Secret), ("code", code), ("code_verifier", verifier), ("grant_type", "authorization_code"), ("redirect_uri", back)).ConfigureAwait(false) ?? throw DriveError.Offline;
        if (r.Error != null || r.Refresh == null) throw DriveError.Refused(400, r.Error ?? "no sign-in returned");
        return (r.Scope ?? "").Split(' ').Contains(Scope) ? r.Refresh : throw DriveError.MissingPermission;
    }

    /// Waits for the browser to come back with Google's answer. Browsers also open spare connections, so each gets its own turn.
    static async Task<string> Catch(TcpListener door, string state, CancellationToken stop) {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var over = stop.Register(() => answer.TrySetCanceled());
        async Task Serve(TcpClient c) {
            using (c) try {
                using var slow = CancellationTokenSource.CreateLinkedTokenSource(stop); slow.CancelAfter(TimeSpan.FromMinutes(2));
                var s = c.GetStream(); var b = new byte[16384]; var n = 0;
                while (n < b.Length && !b.AsSpan(0, n).Contains((byte)'\n')) { var k = await s.ReadAsync(b.AsMemory(n), slow.Token).ConfigureAwait(false); if (k == 0) return; n += k; }
                var parts = Encoding.ASCII.GetString(b, 0, n).Split('\n')[0].Split(' '); var at = parts.Length > 1 ? parts[1].IndexOf('?') : -1;
                var q = at < 0 ? [] : parts[1][(at + 1)..].Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(p => p.Key, p => Uri.UnescapeDataString(p.First()[1].Replace('+', ' ')));
                var text = "Nothing to see here."; var ours = q.GetValueOrDefault("state") == state; var code = q.GetValueOrDefault("code");   // anything else is not from our sign-in
                if (ours) text = code != null ? "Depot is connected. You can close this page." : "Sign-in was not finished. You can close this page.";
                var html = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Depot</title><body style='font:17px Segoe UI,system-ui;margin:20vh auto;max-width:28em;text-align:center'>{text}");
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n"), slow.Token).ConfigureAwait(false);
                await s.WriteAsync(html, slow.Token).ConfigureAwait(false); await s.FlushAsync(slow.Token).ConfigureAwait(false); c.Client.Shutdown(SocketShutdown.Send);
                if (ours) { if (code != null) answer.TrySetResult(code); else answer.TrySetCanceled(); }
            } catch (Exception e) when (e is IOException or SocketException or OperationCanceledException) { }
        }
        _ = Task.Run(async () => { try { while (!answer.Task.IsCompleted) _ = Serve(await door.AcceptTcpClientAsync(stop).ConfigureAwait(false)); } catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { } }, CancellationToken.None);
        return await answer.Task.ConfigureAwait(false);
    }
}
