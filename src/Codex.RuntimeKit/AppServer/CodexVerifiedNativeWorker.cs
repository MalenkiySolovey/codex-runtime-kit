using System.Security.Cryptography;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;

namespace Codex.RuntimeKit.AppServer;

internal static class CodexVerifiedNativeWorker
{
    public static async Task<CodexNativeWebSocket> StartAsync(string executable, CodexManagedWorkspace workspace,
        CodexProfileRevisionStore store, CodexProfileRevision revision, string project, string privateDirectory,
        IAppServerProcessLifecycleObserver? observer,
        Func<CodexProfileRevision, ICodexAppServerRequests, CancellationToken, Task>? bindAuthorization,
        CancellationToken cancellationToken)
    {
        if ((revision.CatalogPath is null) != (bindAuthorization is not null))
            throw new InvalidDataException("The native authorization does not match the selected profile kind.");

        using (var source = File.OpenRead(executable))
        {
            if (Convert.ToHexStringLower(SHA256.HashData(source)) != revision.RuntimeIdentity)
                throw new InvalidDataException("The installed Codex runtime no longer matches the profile revision.");
        }

        var options = workspace.PrepareWorker(executable, project, privateDirectory, store, revision) with
        {
            ProcessLifecycleObserver = observer,
            ProcessStartTimeout = TimeSpan.FromSeconds(45),
        };
        using var startup = await workspace.AcquireStartupLeaseAsync(cancellationToken).ConfigureAwait(false);
        var native = await CodexNativeWebSocket.StartAsync(options, cancellationToken).ConfigureAwait(false);
        try
        {
            using var control = await OpenControlAsync(native, cancellationToken).ConfigureAwait(false);
            if (bindAuthorization is not null)
                await bindAuthorization(revision, control, cancellationToken).ConfigureAwait(false);
            if (!await CodexNativeProfileRefresh.VerifyWorkerAsync(control, store, revision, project, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The owned App Server did not confirm the connection's effective settings and model view.");
            return native;
        }
        catch
        {
            await native.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<CodexNativeWebSocketRequests> OpenControlAsync(ICodexMultiplexerProcess native,
        CancellationToken cancellationToken)
    {
        var control = new CodexNativeWebSocketRequests(await native.ConnectAsync(cancellationToken).ConfigureAwait(false));
        try
        {
            await control.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return control;
        }
        catch
        {
            control.Dispose();
            throw;
        }
    }
}
