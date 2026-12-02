using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.Lifecycle;

namespace Codex.RuntimeKit.Lifecycle;

// Evidence for a cold source, not an alternative source of thread ownership.
internal sealed record CodexRetiredProfile(int Version, CodexProfileRevision Revision, CodexThreadWriterIdentity Writer,
    Dictionary<Guid, CodexDesktopThreadScope.ModelSelection> Selections);

public sealed partial class CodexThreadBindings
{
    private const int RetirementVersion = 1;
    private const int MaxRetirementBytes = 256 * 1024;

    internal void RecordIdleRetirement(CodexProfileRevision revision, CodexThreadWriterIdentity writer,
        Dictionary<Guid, CodexDesktopThreadScope.ModelSelection> selections)
    {
        var path = RetirementPath(revision.ProfileId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteReplacementFile(path, new CodexRetiredProfile(RetirementVersion, revision, writer, selections),
            overwrite: true, MaxRetirementBytes);
    }

    internal void InvalidateIdleRetirement(Guid profile)
    {
        try { File.Delete(RetirementPath(profile)); }
        catch (DirectoryNotFoundException) { }
    }

    internal CodexRetiredProfile? ReadIdleRetirement(Guid profile)
    {
        try
        {
            using var stream = new FileStream(RetirementPath(profile), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > MaxRetirementBytes ||
                JsonSerializer.Deserialize<CodexRetiredProfile>(stream) is not { Version: RetirementVersion } receipt ||
                receipt.Revision?.ProfileId != profile || !IsValidReplacementWriter(receipt.Writer) ||
                receipt.Selections is not { Count: <= 512 })
                throw new InvalidDataException("The disabled connection's last idle exit could not be verified.");
            return receipt;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException error) { throw new InvalidDataException("The disabled connection's last idle exit could not be verified.", error); }
    }

    private string RetirementPath(Guid profile)
    {
        var path = Path.Combine(_workspace.BindingsDirectory, "retired-profiles", $"{profile:D}.json");
        CodexProfileFiles.ValidateLocalPath(path);
        return path;
    }
}
