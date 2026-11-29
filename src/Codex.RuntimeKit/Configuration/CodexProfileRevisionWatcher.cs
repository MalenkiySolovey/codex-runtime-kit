using System.Threading.Channels;

namespace Codex.RuntimeKit.Configuration;

/// <summary>Coalesces writes and atomic replacements of a connection's canonical files.</summary>
public sealed class CodexProfileRevisionWatcher : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly FileSystemWatcher _watcher;
    private readonly Task _dispatch;

    public CodexProfileRevisionWatcher(CodexProfileFiles profile, Func<CancellationToken, Task> readCandidate)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(readCandidate);
        CodexProfileFiles.ValidateLocalPath(profile.DirectoryPath);
        _watcher = new FileSystemWatcher(profile.DirectoryPath)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Filters.Add("config.toml");
        if (profile.CatalogPath is not null) _watcher.Filters.Add("models.json");
        _watcher.Created += OnChanged;
        _watcher.Changed += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnChanged;
        _watcher.Error += OnWatchError;
        _dispatch = DispatchAsync(readCandidate, _stop.Token);
        _watcher.EnableRaisingEvents = true;
    }

    public void RequestRead() => _changes.Writer.TryWrite(true);

    private void OnChanged(object sender, FileSystemEventArgs args) => RequestRead();
    private void OnWatchError(object sender, ErrorEventArgs args) => RequestRead();

    private async Task DispatchAsync(Func<CancellationToken, Task> readCandidate, CancellationToken cancellationToken)
    {
        try
        {
            while (await _changes.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                _changes.Reader.TryRead(out _);
                await Task.Delay(TimeSpan.FromMilliseconds(180), cancellationToken).ConfigureAwait(false);
                if (_changes.Reader.TryPeek(out _)) continue;
                await readCandidate(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _watcher.Dispose();
        await _stop.CancelAsync().ConfigureAwait(false);
        _changes.Writer.TryComplete();
        try
        {
            await _dispatch.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
