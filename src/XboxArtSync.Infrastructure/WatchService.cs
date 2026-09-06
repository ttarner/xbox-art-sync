using System.Threading.Channels;

namespace XboxArtSync.Infrastructure;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Instance application service is resolved through dependency injection.")]
public sealed class WatchService
{
    public async Task RunAsync(string directory, TimeSpan reconciliation, int concurrency,
        Func<string?, CancellationToken, Task> process, CancellationToken ct)
    {
        var queue = Channel.CreateBounded<string?>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false });
        var debounce = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var sync = new object();
        using var watcher = new FileSystemWatcher(directory, "*.png")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            IncludeSubdirectories = true,
            EnableRaisingEvents = true
        };
        void Enqueue(string path)
        {
            lock (sync)
            {
                var now = DateTimeOffset.UtcNow;
                if (debounce.TryGetValue(path, out var previous) && now - previous < TimeSpan.FromSeconds(2)) return;
                debounce[path] = now;
            }
            queue.Writer.TryWrite(path);
        }
        watcher.Created += (_, e) => Enqueue(e.FullPath);
        watcher.Changed += (_, e) => Enqueue(e.FullPath);
        watcher.Renamed += (_, e) => Enqueue(e.FullPath);
        var workers = Enumerable.Range(0, Math.Clamp(concurrency, 1, 32)).Select(_ => Task.Run(async () =>
        {
            await foreach (var path in queue.Reader.ReadAllAsync(ct)) await process(path, ct);
        }, ct)).ToArray();
        try
        {
            await process(null, ct);
            using var timer = new PeriodicTimer(reconciliation);
            while (await timer.WaitForNextTickAsync(ct)) await queue.Writer.WriteAsync(null, ct);
        }
        finally
        {
            queue.Writer.TryComplete();
            await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}

public sealed class Debouncer(TimeSpan window)
{
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.OrdinalIgnoreCase);
    public bool ShouldProcess(string path, DateTimeOffset now)
    {
        if (_seen.TryGetValue(path, out var previous) && now - previous < window) return false;
        _seen[path] = now; return true;
    }
}
