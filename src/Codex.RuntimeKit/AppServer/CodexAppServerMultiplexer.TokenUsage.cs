using Codex.RuntimeKit.AppServer.Usage;

namespace Codex.RuntimeKit.AppServer;

public sealed partial class CodexAppServerMultiplexer
{
    /// <summary>Reports only live, bound API execution usage. Subscribers should enqueue work and return promptly.</summary>
    public event Action<CodexApiTokenObservation>? ApiTokenUsageObserved;

    private bool WantsApiTokenObservations => ApiTokenUsageObserved is not null;

    private void PublishApiTokenObservation(CodexApiTokenObservation observation)
    {
        try { ApiTokenUsageObserved?.Invoke(observation); }
        catch (Exception exception) when (IsManagedFailure(exception))
        {
            // An observation sink cannot own the native notification stream.
        }
    }
}
