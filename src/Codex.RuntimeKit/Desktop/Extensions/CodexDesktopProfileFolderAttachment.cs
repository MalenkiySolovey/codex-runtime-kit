using System.Diagnostics;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Renderer;

namespace Codex.RuntimeKit.Desktop.Extensions;

/// <summary>Exposes one folder action to an owned, verified Codex Desktop renderer.</summary>
public sealed class CodexDesktopProfileFolderAttachment
{
    private const string ExtensionId = "ccc.profile-folder";
    private const string ScriptHash = "01DDA8C2D674569B4A5F2A0EDF04780F1CB26D154B27BF8E6EA205AB81C2B3E5";
    private const string ResourceName = "Codex.RuntimeKit.Desktop.Extensions.CodexDesktopProfileFolder.js";
    private static readonly Version VerifiedVersion = new(26, 1120, 6357, 0);
    private const string ConsumeFolderRequest = $$"""
        (() => {
            if (!{{CodexDesktopRendererVerifier.IsMainLocationExpression}}) return false;
            const buttons = document.querySelectorAll('[data-ccc-open-profile-folder][data-open-request="1"]');
            if (buttons.length !== 1) return false;
            buttons[0].removeAttribute('data-open-request');
            return true;
        })()
        """;

    public async Task<CodexDesktopExtensionResult> RunAsync(CodexDesktopDebugEndpoint endpoint, Version desktopVersion,
        CodexProfileFiles boundProfile, Action<string>? openFolder = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(desktopVersion);
        ArgumentNullException.ThrowIfNull(boundProfile);
        if (desktopVersion != VerifiedVersion)
        {
            return new(CodexDesktopExtensionResultState.Rejected, "desktop.profile-folder.version-unverified");
        }

        var transport = new CodexDesktopDebugTransport();
        var targets = await transport.GetTargetsAsync(endpoint, cancellationToken).ConfigureAwait(false);
        var attached = await transport.AttachToProfileFolderRendererAsync(endpoint, targets, cancellationToken).ConfigureAwait(false);
        if (attached.Session is not { } session)
        {
            return new(CodexDesktopExtensionResultState.Rejected, attached.DiagnosticCode);
        }

        await using var ownedSession = session;
        using var resource = typeof(CodexDesktopProfileFolderAttachment).Assembly.GetManifestResourceStream(ResourceName);
        if (resource is null)
        {
            return new(CodexDesktopExtensionResultState.Failed, "desktop.profile-folder.resource-missing");
        }

        using var reader = new StreamReader(resource);
        var source = (await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).ReplaceLineEndings("\n");
        var host = new CodexDesktopExtensionHost(new Dictionary<string, string> { [ExtensionId] = ScriptHash });
        var package = new CodexDesktopExtensionPackage(ExtensionId, new(1, 0), VerifiedVersion, VerifiedVersion, ScriptHash, source)
        {
            RequiresProfileFolderToolbar = true,
        };
        var installed = await host.InstallOrUpdateAsync(package, desktopVersion, session, cancellationToken).ConfigureAwait(false);
        if (!installed.Succeeded) return installed;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await session.ExtensionChannel.EvaluateExtensionAsync(ConsumeFolderRequest, cancellationToken).ConfigureAwait(false))
                {
                    CodexProfileFiles.ValidateLocalPath(boundProfile.DirectoryPath);
                    if (Directory.Exists(boundProfile.DirectoryPath))
                    {
                        (openFolder ?? OpenInShell)(boundProfile.DirectoryPath);
                    }
                }
            }

            return installed;
        }
        finally
        {
            using var detach = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await host.RemoveAsync(ExtensionId, session, detach.Token).ConfigureAwait(false);
        }
    }

    private static void OpenInShell(string directory)
    {
        using var process = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
    }
}
