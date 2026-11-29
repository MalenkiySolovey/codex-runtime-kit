using System.Security.Cryptography;
using System.Text;

namespace Codex.RuntimeKit.Configuration;

public sealed record CodexProfileRevision(
    Guid ProfileId,
    Guid CredentialReference,
    string CredentialRevision,
    string RouteRevision,
    string RuntimeIdentity,
    string SourceHash,
    string EffectiveConfigurationHash,
    string? CatalogHash,
    string? CatalogPath,
    string EffectiveConfigurationPath,
    string RevisionId);

/// <summary>Publishes the effective configuration only after its source and selected catalog are stable.</summary>
public sealed class CodexProfileRevisionStore(string runtimeRevisionsRoot, string apiCatalogRevisionsRoot, ICodexConfigFileSystem files)
{
    private readonly string _runtimeRevisionsRoot = Path.GetFullPath(runtimeRevisionsRoot);
    private readonly string _apiCatalogRevisionsRoot = Path.GetFullPath(apiCatalogRevisionsRoot);
    private readonly ICodexConfigFileSystem _files = files ?? throw new ArgumentNullException(nameof(files));

    public CodexProfileRevision Prepare(CodexProfileFiles profile, CodexIsolatedConfig trustedLaunch, Guid credentialReference,
        string credentialRevision, string routeRevision, string runtimeIdentity)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(trustedLaunch);
        if (credentialReference == Guid.Empty)
        {
            throw new InvalidDataException("No active credential is bound to this profile.");
        }

        ValidateRevision(credentialRevision);
        ValidateRevision(routeRevision);
        ValidateRevision(runtimeIdentity);
        var sourceBytes = ReadStable(profile.ConfigurationPath, 1024 * 1024);
        var sourceHash = Hash(sourceBytes);
        var config = CodexProfileConfiguration.Compose(profile, new UTF8Encoding(false, true).GetString(sourceBytes), trustedLaunch);
        var catalogRevision = ResolveCatalog(profile, trustedLaunch.CatalogPath, CodexProfileConfiguration.ReadModelSettings(config));
        if (catalogRevision is { } catalog && trustedLaunch.DesktopVersion is { } version)
            config = CodexProfileConfiguration.ApplyDesktopPickerDefaults(config, catalog.Bytes, version);
        var effectiveHash = Hash(Encoding.UTF8.GetBytes(config));
        var catalogHash = catalogRevision?.Hash;
        var revisionId = Hash(Encoding.UTF8.GetBytes(string.Join('\n',
            profile.ProfileId.ToString("D"), credentialReference.ToString("D"), credentialRevision,
            routeRevision, runtimeIdentity, sourceHash, effectiveHash, catalogHash)));
        var directory = Path.Combine(_runtimeRevisionsRoot, profile.ProfileId.ToString("D"), revisionId);
        var effective = Path.Combine(directory, "config.toml");
        CodexProfileFiles.ValidateLocalPath(effective);
        _files.CreateDirectory(directory);
        if (_files.FileExists(effective))
        {
            if (Hash(_files.ReadAllBytes(effective)) != effectiveHash)
            {
                throw new InvalidDataException("The immutable configuration revision could not be verified.");
            }
        }
        else
        {
            _files.WriteAllTextAtomic(effective, config);
        }

        return new(profile.ProfileId, credentialReference, credentialRevision, routeRevision, runtimeIdentity,
            sourceHash, effectiveHash, catalogHash, trustedLaunch.CatalogPath, effective, revisionId);
    }

    public string ReadEffectiveConfiguration(CodexProfileRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ValidateRevision(revision.RevisionId);
        var directory = Path.Combine(_runtimeRevisionsRoot, revision.ProfileId.ToString("D"), revision.RevisionId);
        var path = Path.Combine(directory, "config.toml");
        if (!PathEquals(path, revision.EffectiveConfigurationPath))
        {
            throw new InvalidDataException("The effective configuration path does not belong to this revision.");
        }

        var bytes = ReadStable(path, 1024 * 1024);
        if (!StringComparer.Ordinal.Equals(Hash(bytes), revision.EffectiveConfigurationHash))
        {
            throw new InvalidDataException("The immutable configuration revision could not be verified.");
        }

        if (revision.CatalogPath is { } catalog &&
            !StringComparer.Ordinal.Equals(ReadCatalogHash(revision.ProfileId, catalog), revision.CatalogHash))
        {
            throw new InvalidDataException("The immutable catalog revision could not be verified.");
        }

        return new UTF8Encoding(false, true).GetString(bytes);
    }

    private (string Hash, byte[] Bytes)? ResolveCatalog(CodexProfileFiles profile, string? path, CodexProfileModelSettings selectedModel)
    {
        if (path is null || profile.CatalogPath is null) return null;
        var canonicalBytes = ReadStable(profile.CatalogPath, 16 * 1024 * 1024);
        var expectedHash = ReadCatalogHash(profile.ProfileId, path);
        if (!StringComparer.Ordinal.Equals(Hash(canonicalBytes), expectedHash))
        {
            throw new InvalidDataException("The API catalog is a generated file. Publish its changes from Control Center.");
        }

        CodexModelCatalog.ValidateSelection(canonicalBytes, selectedModel);
        return (expectedHash, canonicalBytes);
    }

    private string ReadCatalogHash(Guid profileId, string path)
    {
        var root = Path.Combine(_apiCatalogRevisionsRoot, profileId.ToString("D"));
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !PathEquals(Path.GetFileName(relative), "models.json"))
        {
            throw new InvalidDataException("The effective API catalog belongs to another profile or store.");
        }

        return Hash(ReadStable(path, 16 * 1024 * 1024));
    }

    private byte[] ReadStable(string path, int maximumBytes)
    {
        CodexProfileFiles.ValidateLocalPath(path);
        var bytes = _files.ReadAllBytes(path);
        if (bytes.Length > maximumBytes || !bytes.AsSpan().SequenceEqual(_files.ReadAllBytes(path)))
        {
            throw new InvalidDataException("The managed file is too large or was changed while it was read.");
        }

        return bytes;
    }

    internal static bool PathEquals(string? left, string? right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static void ValidateRevision(string revision)
    {
        if (revision is not { Length: 64 } || !revision.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("The managed runtime requires an opaque revision fingerprint.");
        }
    }
}
