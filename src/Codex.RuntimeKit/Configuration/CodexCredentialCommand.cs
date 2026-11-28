using System.Globalization;

namespace Codex.RuntimeKit.Configuration;

/// <summary>A local command that supplies a provider credential through its inherited stdout.</summary>
public sealed record CodexCredentialCommand(string ExecutablePath, IReadOnlyList<string> Arguments, int TimeoutMs = 5000)
{
    internal static void AppendToml(List<string> lines, string providerId, string executable, IReadOnlyList<string> arguments, int timeoutMs)
    {
        var escapedCommand = CodexRoutingConfigStore.TomlEscape(executable);
        var escapedArgs = string.Join(", ", arguments.Select(arg => $"\"{CodexRoutingConfigStore.TomlEscape(arg)}\""));
        lines.Add(string.Empty);
        lines.Add($"[model_providers.{providerId}.auth]");
        lines.Add($"command = \"{escapedCommand}\"");
        lines.Add($"args = [{escapedArgs}]");
        lines.Add($"timeout_ms = {timeoutMs.ToString(CultureInfo.InvariantCulture)}");
    }
}
