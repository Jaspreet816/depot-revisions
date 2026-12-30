using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Depot.Core;

namespace Depot.Tests;

/// A small test runner, so Depot needs no other packages. Every public method of a class ending in "Tests" is a test, with a fresh object for each.
/// Depot.Tests [part of a name]
static class Program {
    static async Task<int> Main(string[] args) {
        var pick = args.FirstOrDefault() ?? "";
        var tests = typeof(Program).Assembly.GetTypes().Where(t => t.Name.EndsWith("Tests") && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.GetParameters().Length == 0 && m.Name is not ("Dispose" or "Start"))).Where(m => $"{m.DeclaringType!.Name}.{m.Name}".Contains(pick, StringComparison.OrdinalIgnoreCase)).ToList();
        var failed = 0; var passed = 0; var t = Stopwatch.StartNew();
        await Parallel.ForEachAsync(tests, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 2, 2, 8) }, async (m, _) => {
            var name = $"{m.DeclaringType!.Name}.{m.Name}"; object? o = null;
            try {
                o = Activator.CreateInstance(m.DeclaringType!)!;
                var work = Task.Run(async () => { if (o is IStart s) await s.Start(); if (m.Invoke(o, null) is Task r) await r; });
                await work.WaitAsync(TimeSpan.FromSeconds(180)); Interlocked.Increment(ref passed);
            } catch (Exception e) { while (e is TargetInvocationException { InnerException: { } i }) e = i; Interlocked.Increment(ref failed); Console.WriteLine($"FAILED {name}: {(e is Wrong ? e.Message : e)}"); }
            finally { try { (o as IDisposable)?.Dispose(); } catch (Exception e) { Console.WriteLine($"cleanup of {name}: {e.Message}"); } }
        });
        Console.WriteLine($"{passed} passed, {failed} failed, {t.Elapsed.TotalSeconds:0} s"); return failed == 0 && passed > 0 ? 0 : 1;
    }
}
interface IStart { Task Start(); }
sealed class Wrong(string m) : Exception(m);

static class Check {
    public static void Eq<T>(T got, T want, string why = "", [CallerLineNumber] int line = 0, [CallerFilePath] string file = "") {
        if (!Same(got, want)) throw new Wrong($"{Path.GetFileName(file)}:{line} got {Show(got)}, wanted {Show(want)} {why}");
    }
    static bool Same(object? a, object? b) {
        if (a is string || b is string || a is not IEnumerable x || b is not IEnumerable y) return Equals(a, b);
        if (a is IDictionary d && b is IDictionary e) return d.Count == e.Count && (e.Keys.Cast<object>().All(k => d.Contains(k) && Same(d[k], e[k])) || d.Keys.Cast<object>().All(k => e.Contains(k) && Same(d[k], e[k])));
        return x.Cast<object?>().SequenceEqual(y.Cast<object?>());
    }
    static string Show(object? o) => o switch { null => "nothing", string s => $"\"{s}\"", IDictionary d => "{" + string.Join(", ", d.Keys.Cast<object>().Select(k => $"{k}: {d[k]}")) + "}", IEnumerable e => "[" + string.Join(", ", e.Cast<object>().Select(Show)) + "]", _ => o.ToString()! };
    public static void Yes(bool ok, string why = "", [CallerLineNumber] int line = 0, [CallerFilePath] string file = "", [CallerArgumentExpression(nameof(ok))] string what = "") { if (!ok) throw new Wrong($"{Path.GetFileName(file)}:{line} not true: {what} {why}"); }
    public static async Task Fails(DepotError want, Func<Task> f, [CallerLineNumber] int line = 0) {
        try { await f(); } catch (DepotError e) { Yes(e.Equals(want), $"got \"{e.Message}\"", line); return; }
        throw new Wrong($"line {line}: should have failed with \"{want.Message}\"");
    }
    public static Task Fails(DepotError want, Action f, [CallerLineNumber] int line = 0) => Fails(want, () => { f(); return Task.CompletedTask; }, line);
    public static void Throws(Action f, [CallerLineNumber] int line = 0) { try { f(); } catch (Exception e) when (e is not Wrong) { return; } throw new Wrong($"line {line}: should have failed"); }
}

/// An empty folder that is removed after the test.
abstract class Folder : IDisposable {
    protected readonly string Root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "depot-test-" + Guid.NewGuid().ToString("N"))).FullName;
    static Folder() => Disk.Bin = File.Delete;
    protected static readonly Action<string> Hard = File.Delete;
    protected static void Put(string file, string s) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, s); }
    protected static string? Get(string file) => File.Exists(file) ? File.ReadAllText(file) : null;
    public virtual void Dispose() => Directory.Delete(Root, true);
}

/// The pretend Google Drive, running for one test.
sealed class Server : IDisposable {
    public readonly string Url; readonly Process p; static readonly HttpClient http = new();
    public Server() {
        var dir = AppContext.BaseDirectory; while (!File.Exists(Path.Combine(dir, "tests", "fake_drive.py"))) dir = Path.GetDirectoryName(dir) ?? throw new Wrong("fake_drive.py not found");
        p = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3", [Path.Combine(dir, "tests", "fake_drive.py")]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.ErrorDataReceived += (_, e) => { if (e.Data != null && !e.Data.Contains("Connection") && Environment.GetEnvironmentVariable("SHOW") != null) Console.WriteLine(e.Data); }; p.BeginErrorReadLine();
        Url = "http://127.0.0.1:" + p.StandardOutput.ReadLine()!.Trim();
    }
    public async Task Post(string path, object body) { using var r = await http.PostAsync($"{Url}/{path}", new ByteArrayContent(Json.Write(body))); r.EnsureSuccessStatusCode(); }
    public Task Fault(object f) => Post("_fault", f);
    public sealed record State(string[] Live, string[] Trashed, string[] Folders, long[] Served, int Small);
    public async Task<State> Tree() => Json.Read<State>(await http.GetByteArrayAsync(Url + "/_tree"))!;
    public void Stop() { if (!p.HasExited) { p.Kill(true); p.WaitForExit(); } }
    public void Dispose() { Stop(); p.Dispose(); }
}
