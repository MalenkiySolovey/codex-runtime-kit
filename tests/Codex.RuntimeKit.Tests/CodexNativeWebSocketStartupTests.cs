using Codex.RuntimeKit.AppServer;

namespace Codex.RuntimeKit.Tests;

public sealed class CodexNativeWebSocketStartupTests
{
    [Fact]
    public async Task VerifiedWorkerOwningListenerIsAccepted()
    {
        var checks = 0;
        await CodexNativeWebSocket.WaitForOwnedListenerAsync(42, () => null, () => ++checks > 0,
            () => 42, CancellationToken.None);
        Assert.Equal(2, checks);
    }

    [Fact]
    public async Task ForeignListenerIsRejectedWithoutWaitingForIt()
    {
        var failure = await Assert.ThrowsAsync<IOException>(() => CodexNativeWebSocket.WaitForOwnedListenerAsync(42,
            () => null, () => true, () => 43, CancellationToken.None));
        Assert.Contains("owned by another process", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EarlyExitReportsTheOwnedWorkerExitCodeWithoutReadingThePort()
    {
        var failure = await Assert.ThrowsAsync<IOException>(() => CodexNativeWebSocket.WaitForOwnedListenerAsync(42,
            () => 17, () => false, () => throw new InvalidOperationException("Must not read the listener table."),
            CancellationToken.None));
        Assert.Contains("exit code 17", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdentityLostDuringPortObservationIsRejected()
    {
        var verified = true;
        var failure = await Assert.ThrowsAsync<IOException>(() => CodexNativeWebSocket.WaitForOwnedListenerAsync(42,
            () => null, () => verified, () => { verified = false; return 42; }, CancellationToken.None));
        Assert.Contains("identity could not be reverified", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsAnInvalidListener()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CodexNativeWebSocket.WaitForOwnedListenerAsync(42,
            () => null, () => true, () => null, cancellation.Token));
    }
}
