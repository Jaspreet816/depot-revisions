namespace Depot.Core;

/// The Stop button's reach. It follows the work into everything it starts, except what runs under Shield.
public static class Halt {
    static readonly AsyncLocal<CancellationToken> now = new();
    public static CancellationToken Token => now.Value;
    public static bool Asked => now.Value.IsCancellationRequested;
    public static void Check() => now.Value.ThrowIfCancellationRequested();
    public static async Task<T> With<T>(CancellationToken t, Func<Task<T>> f) { now.Value = t; return await f().ConfigureAwait(false); }
    public static Task<T> Shield<T>(Func<Task<T>> f) => With(default, f);
    public static Task Shield(Func<Task> f) => With(default, async () => { await f().ConfigureAwait(false); return 0; });
    public static Task Sleep(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds), now.Value);
}

/// Its methods never run at the same moment, but can take turns whenever one of them waits. So its data needs no locks.
public abstract class Actor {
    readonly TaskScheduler one = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
    protected Task<T> On<T>(Func<Task<T>> f) => TaskScheduler.Current == one ? f() : Task.Factory.StartNew(f, CancellationToken.None, TaskCreationOptions.DenyChildAttach, one).Unwrap();
    protected Task On(Func<Task> f) => On(async () => { await f(); return 0; });
}

/// Adds up progress from several files at once.
public sealed class Meter(long total, Action<SubmitProgress> report) {
    readonly Dictionary<string, long> sent = []; long sum; readonly Lock gate = new();
    public void Set(string path, long n) {
        long s; lock (gate) { sum += n - sent.GetValueOrDefault(path); sent[path] = n; s = sum; }
        report(new(path, Math.Max(0, Math.Min(s, total)), total));
    }
}
