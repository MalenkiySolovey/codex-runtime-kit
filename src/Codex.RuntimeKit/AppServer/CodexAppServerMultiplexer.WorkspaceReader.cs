using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Lifecycle;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private readonly Func<string, CancellationToken, Task<ICodexMultiplexerProcess>>? _startWorkspaceReader;
    private readonly SemaphoreSlim _workspaceReaderGate = new(1, 1);
    private ICodexMultiplexerProcess? _workspaceReader;

    private static Func<string, CancellationToken, Task<ICodexMultiplexerProcess>> CreateWorkspaceReaderStarter(
        CodexDesktopInstallation installation, CodexManagedWorkspace workspace, string project,
        IAppServerProcessLifecycleObserver? observer)
    {
        var executable = Path.Combine(Path.GetDirectoryName(installation.ExecutablePath)!, "resources", "codex.exe");
        static byte[] Hash(string path)
        {
            using var stream = File.OpenRead(path);
            return SHA256.HashData(stream);
        }

        var expected = Hash(executable);
        return async (directory, token) =>
        {
            if (!CryptographicOperations.FixedTimeEquals(expected, Hash(executable)))
                throw new InvalidDataException("The installed Codex runtime changed.");
            // This process has no imported authorization or inference admission. Its workspace operations
            // are allowlisted, including project operations and native Desktop preferences.
            const string configuration = """
                sandbox_mode = "read-only"
                approval_policy = "on-request"
                """;
            var options = workspace.PrepareWorker(executable, project, directory, configuration) with
            {
                ProcessLifecycleObserver = observer,
                ProcessStartTimeout = TimeSpan.FromSeconds(45),
            };
            using var startup = await workspace.AcquireStartupLeaseAsync(token).ConfigureAwait(false);
            return await CodexNativeWebSocket.StartAsync(options, token).ConfigureAwait(false);
        };
    }

    private bool ShouldUseWorkspaceReader(string method, JsonElement parameters, Guid? thread, Guid? explicitProfile,
        Guid? contextThread, bool fromDesktop, Guid? accountDefault)
    {
        if (_startWorkspaceReader is null) return false;
        if (IsStoredThreadRead(method))
        {
            if (thread is not { } id) return false;
            if (_bindings.Find(id) is { } binding)
            {
                if (explicitProfile is { } selected && binding.ProfileId != selected) return false;
                if (_bindings.HasPendingReplacement(id) || _bindings.ReadLogicalThread(id)?.Pending is not null) return true;
                return !IsProfileEnabled(binding.ProfileId) &&
                    (!_profiles.TryGetValue(binding.ProfileId, out var entry) || Volatile.Read(ref entry.Worker)?.IsConnected != true);
            }
            return explicitProfile is null && (_workspace.UsesMainHistory ||
                method == "thread/read" && DefaultProfileId == Guid.Empty);
        }
        if (explicitProfile is not null || (accountDefault ?? DefaultProfileId) != Guid.Empty) return false;
        return method switch
        {
            "thread/list" => Property(parameters, "currentAccountOnly").ValueKind != JsonValueKind.True,
            "project/list" or "project/read" or "threadSection/list" or "skills/list" or "hooks/list" or
                "windowsSandbox/readiness" => true,
            "getAuthStatus" or "account/read" => contextThread is null,
            "account/gatewayOAuth/read" =>
                contextThread is null && (!fromDesktop || ReadDesktopThread() is null),
            _ => false,
        };
    }

    private Guid? ReadDesktopThread()
    {
        lock (_selection) return _desktopThread;
    }

    private async Task<JsonElement> ReadWorkspaceAsync(string method, JsonObject parameters, Guid? thread,
        CancellationToken cancellationToken)
    {
        if (method == "account/gatewayOAuth/read" && parameters["modelProvider"] is not null)
            throw new CodexMultiplexerException("Select an enabled connection before opening its gateway view.");
        return await WithWorkspaceReaderAsync(async (control, token) =>
        {
            try
            {
                var result = await control.RequestAsync(method, parameters, cancellationToken: token).ConfigureAwait(false);
                if (method == "thread/read" && ReadThreadId(result) != thread)
                    throw new InvalidDataException("The workspace reader returned a different thread.");
                var envelope = JsonSerializer.SerializeToElement(new { result });
                return method switch
                {
                    "thread/list" => await ProjectThreadListAsync(envelope, token, control: control).ConfigureAwait(false),
                    "getAuthStatus" => RedactCredentialFields(method, envelope),
                    _ => envelope,
                };
            }
            catch (CodexAppServerRpcException exception)
            {
                return JsonSerializer.SerializeToElement(new { error = new { code = exception.Code ?? -32600, message = exception.Message } });
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> WithWorkspaceReaderAsync<T>(Func<CodexNativeWebSocketRequests, CancellationToken, Task<T>> useControl,
        CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        if (!_workspaceReaderGate.Wait(0))
            await _workspaceReaderGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            var native = await GetWorkspaceReaderAsync(lifetime.Token).ConfigureAwait(false);
            using var control = await CodexVerifiedNativeWorker.OpenControlAsync(native, lifetime.Token).ConfigureAwait(false);
            return await useControl(control, lifetime.Token).ConfigureAwait(false);
        }
        finally { _workspaceReaderGate.Release(); }
    }

    private async Task<JsonElement> InitializeWorkspaceReaderAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        await _workspaceReaderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var native = await GetWorkspaceReaderAsync(cancellationToken).ConfigureAwait(false);
            using var handshake = new CodexNativeWebSocketRequests(await native.ConnectAsync(cancellationToken).ConfigureAwait(false));
            var result = await handshake.InitializeAsync(parameters, cancellationToken).ConfigureAwait(false);
            VerifyVersion(result);
            return result;
        }
        finally { _workspaceReaderGate.Release(); }
    }

    private async Task<ICodexMultiplexerProcess> GetWorkspaceReaderAsync(CancellationToken cancellationToken)
    {
        _workspace.ValidateCredentialStorage();
        if (_workspaceReader is { HasExited: false } reader) return reader;
        if (_workspaceReader is { } exited) await exited.DisposeAsync().ConfigureAwait(false);
        var start = _startWorkspaceReader ?? throw new CodexMultiplexerException("The workspace reader is unavailable.");
        var directory = Path.Combine(_privateDirectory, "workspace-reader", Guid.NewGuid().ToString("N"));
        _workspaceReader = await start(directory, cancellationToken).ConfigureAwait(false);
        return _workspaceReader;
    }

    private async ValueTask DisposeWorkspaceReaderAsync()
    {
        await _workspaceReaderGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_workspaceReader is { } reader) await reader.DisposeAsync().ConfigureAwait(false);
            _workspaceReader = null;
        }
        finally { _workspaceReaderGate.Release(); }
    }
}
