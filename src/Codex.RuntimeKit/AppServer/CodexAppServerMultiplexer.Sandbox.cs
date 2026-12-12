using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using static Codex.RuntimeKit.AppServer.CodexMultiplexerProtocol;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    private const string SandboxSetupStart = "windowsSandbox/setupStart";
    private const string SandboxSetupCompleted = "windowsSandbox/setupCompleted";
    private SandboxSetup? _sandboxSetup;

    private sealed record SandboxSetup(DesktopClient Desktop, Worker Worker, string Mode);

    private bool HasSandboxSetup(Worker? worker = null) => Volatile.Read(ref _sandboxSetup) is { } setup &&
        (worker is null || ReferenceEquals(worker, setup.Worker)) && !setup.Worker.Native.HasExited;

    private async Task<JsonElement> StartDesktopSandboxSetupAsync(JsonElement parameters, Guid? connection,
        CancellationToken cancellationToken)
    {
        if (_protocolVersion != "0.177.1" || connection is not { } id ||
            Volatile.Read(ref _desktop) is not { IsClosing: false, Initialized: true } desktop || desktop.Id != id)
            throw new CodexMultiplexerException("Windows setup requires the supported Managed Desktop connection.");
        if (parameters.ValueKind != JsonValueKind.Object ||
            parameters.EnumerateObject().Any(field => field.Name is not ("mode" or "cwd")) ||
            ReadString(parameters, "mode") is not ("elevated" or "unelevated"))
            throw new CodexMultiplexerException("The Windows setup request is invalid.");
        var mode = ReadString(parameters, "mode")!;
        if (Property(parameters, "cwd").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (ReadString(parameters, "cwd") is not { Length: > 0 } cwd || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd))
                throw new CodexMultiplexerException("Windows setup requires an existing local working directory.");
            CodexProfileFiles.ValidateLocalPath(cwd);
        }

        // Just like windowsSandbox/readiness, use the startup connection's configuration,
        // never the active editor's transient draft choice. Sandbox resources live in the shared managed home.
        var entry = GetProfile(DefaultProfileId);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<JsonElement> result;
        SandboxSetup setup;
        try
        {
            _workspace.ValidateCredentialStorage();
            RequireEnabled(entry.Id);
            await entry.PrepareAsync(cancellationToken).ConfigureAwait(false);
            var worker = await GetWorkerAsync(entry, cancellationToken).ConfigureAwait(false);
            if (DefaultProfileId != entry.Id || desktop.IsClosing || !ReferenceEquals(Volatile.Read(ref _desktop), desktop))
                throw new CodexMultiplexerException("The Desktop startup connection changed before Windows setup.");
            setup = new(desktop, worker, mode);
            var previous = Volatile.Read(ref _sandboxSetup);
            if (previous is not null && !previous.Worker.Native.HasExited ||
                Interlocked.CompareExchange(ref _sandboxSetup, setup, previous) != previous)
                throw new CodexMultiplexerException("Windows setup is already in progress or has no confirmed result.");
            // If the transport fails after admission, do not retry while the owning worker may still be provisioning.
            result = await worker.SendRequestAsync(SandboxSetupStart, PrepareParameters(SandboxSetupStart, parameters),
                null, CodexRpcScope.Workspace, null, cancellationToken).ConfigureAwait(false);
        }
        finally { entry.Gate.Release(); }

        var response = await AwaitResponseAsync(result, cancellationToken).ConfigureAwait(false);
        if (Property(response, "error").ValueKind == JsonValueKind.Object ||
            Property(Property(response, "result"), "started").ValueKind == JsonValueKind.False)
            Interlocked.CompareExchange(ref _sandboxSetup, null, setup);
        return response;
    }

    private void CompleteDesktopSandboxSetup(Worker worker, JsonElement parameters)
    {
        if (Volatile.Read(ref _sandboxSetup) is not { } setup || !ReferenceEquals(setup.Worker, worker) ||
            ReadString(parameters, "mode") != setup.Mode ||
            Property(parameters, "success").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            Property(parameters, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String) ||
            parameters.EnumerateObject().Any(field => field.Name is not ("mode" or "success" or "error")) ||
            Interlocked.CompareExchange(ref _sandboxSetup, null, setup) != setup) return;
        if (ReferenceEquals(Volatile.Read(ref _desktop), setup.Desktop))
            setup.Desktop.Publish(JsonSerializer.SerializeToElement(new { method = SandboxSetupCompleted, @params = parameters }), null);
        SignalIdleBoundary(worker.Revision.ProfileId);
    }
}
