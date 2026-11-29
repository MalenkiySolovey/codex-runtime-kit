using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Desktop.Lifecycle;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexDesktopBackendAdmissionTests
{
    [Fact]
    public async Task ReplacementWaitsForClientAndNativeResponsesAndExcludesNewDispatch()
    {
        var admission = new CodexDesktopBackendAdmission();
        var probes = 0;
        Task<CodexNativeWorkerReadiness> Probe(CancellationToken _)
        {
            probes++;
            return Task.FromResult(CodexNativeWorkerReadiness.Idle);
        }

        using (await admission.AcquireDispatchAsync())
        {
            admission.ObserveDesktopFrame(Frame("""{"id":"desktop-turn","method":"turn/start","params":{}}"""));
        }

        Assert.Null(await admission.TryAcquireReplacementAsync(Probe));
        Assert.Equal(0, probes);
        admission.ObserveNativeFrame(Frame("""{"id":"desktop-turn","result":{}}"""));
        admission.ObserveNativeFrame(Frame("""{"id":7,"method":"item/commandExecution/requestApproval","params":{}}"""));
        Assert.Null(await admission.TryAcquireReplacementAsync(Probe));

        using (await admission.AcquireDispatchAsync())
        {
            admission.ObserveDesktopFrame(Frame("""{"id":7,"result":{"decision":"decline"}}"""));
        }

        var replacement = await admission.TryAcquireReplacementAsync(Probe);
        Assert.NotNull(replacement);
        Assert.Equal(1, probes);
        var waiting = admission.AcquireDispatchAsync().AsTask();
        Assert.False(waiting.IsCompleted);
        replacement.Dispose();
        using var dispatch = await waiting.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task LostNativeTransportCannotIndicateAnIdleReplacement()
    {
        var admission = new CodexDesktopBackendAdmission();
        admission.MarkTransportUnverified();
        Assert.Null(await admission.TryAcquireReplacementAsync(_ => Task.FromResult(CodexNativeWorkerReadiness.Idle)));
    }

    private static JsonElement Frame(string text)
    {
        using var frame = JsonDocument.Parse(text);
        return frame.RootElement.Clone();
    }
}
