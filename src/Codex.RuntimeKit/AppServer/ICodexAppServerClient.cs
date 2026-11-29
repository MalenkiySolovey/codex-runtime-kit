using System.Text.Json;

namespace Codex.RuntimeKit.AppServer;

/// <summary>Requests sent to a caller-owned native App Server.</summary>
public interface ICodexAppServerRequests
{
    Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
}

/// <summary>Bidirectional stdio client for the local Codex app-server.</summary>
public interface ICodexAppServerClient : ICodexAppServerRequests, IAsyncDisposable, IDisposable
{
    bool IsRunning { get; }
    event EventHandler<AppServerEventReceivedEventArgs>? EventReceived;
    event EventHandler<AppServerProcessExitedEventArgs>? ProcessExited;
    Task StartAsync(CancellationToken cancellationToken = default);
    new Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
    Task<JsonElement> ICodexAppServerRequests.RequestAsync(string method, object? parameters, TimeSpan? timeout, CancellationToken cancellationToken) =>
        RequestAsync(method, parameters, timeout, cancellationToken);
    Task NotifyAsync(string method, object? parameters = null, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}
