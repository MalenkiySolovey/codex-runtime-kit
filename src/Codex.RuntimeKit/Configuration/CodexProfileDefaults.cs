using System.Text;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Codex.RuntimeKit.Configuration;

internal static class CodexProfileDefaults
{
    private const int MaximumConfigBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Write(CodexProfileFiles files, string expectedHash, IReadOnlyDictionary<string, string> changes)
    {
        var path = files.ConfigurationPath;
        CodexProfileFiles.ValidateLocalPath(path);
        var original = Read(path);
        if (CodexProfileRevisionStore.Hash(original) != expectedHash)
            throw new InvalidOperationException("The profile changed on disk. Reload its defaults before saving.");
        var bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var source = Utf8.GetString(original.AsSpan(bom));
        var updated = Edit(source, changes);
        if (source == updated) return expectedHash;

        return Replace(files, original, Encode(updated, bom != 0));
    }

    internal static byte[] Encode(string source, bool bom)
    {
        var bytes = Utf8.GetBytes(source);
        return bom ? [.. Encoding.UTF8.Preamble, .. bytes] : bytes;
    }

    internal static string Replace(CodexProfileFiles files, byte[] original, byte[] replacement)
    {
        var path = files.ConfigurationPath;
        if (replacement.Length > MaximumConfigBytes) throw new InvalidDataException("Profile configuration is too large.");
        var stage = Path.Combine(files.DirectoryPath, $".defaults-{Guid.NewGuid():N}");
        var displaced = stage + ".previous";
        var savedHash = CodexProfileRevisionStore.Hash(replacement);
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(replacement);
                stream.Flush(flushToDisk: true);
            }
            CodexProfileFiles.ValidateLocalPath(path);
            if (!Read(path).AsSpan().SequenceEqual(original))
                throw new InvalidOperationException("The profile changed during save. Its external edits were kept.");
            // The replace captures the exact predecessor even if an external editor won the final race.
            File.Replace(stage, path, displaced);
            if (!Read(displaced).AsSpan().SequenceEqual(original))
            {
                if (Read(path).AsSpan().SequenceEqual(replacement))
                {
                    File.Replace(displaced, path, stage + ".conflict");
                }
                throw new InvalidOperationException("The profile changed during save. The competing version was retained.");
            }
            File.Delete(displaced);
            if (!Read(path).AsSpan().SequenceEqual(replacement))
                throw new InvalidOperationException("The profile changed again after save. Reload its defaults.");
            return savedHash;
        }
        finally
        {
            File.Delete(stage);
        }
    }

    internal static string Edit(string source, IReadOnlyDictionary<string, string> changes)
    {
        var syntax = SyntaxParser.Parse(source, sourceName: null, validate: true);
        if (syntax.HasErrors) throw new InvalidDataException("The profile's TOML is invalid.");
        foreach (var (key, value) in changes)
        {
            var field = syntax.KeyValues.SingleOrDefault(entry => entry.Key is { } path && path.DotKeys?.Any() != true &&
                path.Key?.ToString().Trim().Trim('"', '\'') == key);
            var next = new StringValueSyntax(value);
            if (field is null)
            {
                syntax.KeyValues.Add(new KeyValueSyntax(key, next));
            }
            else
            {
                var previous = field.Value ?? throw new InvalidDataException("A profile default has no value.");
                next.LeadingTrivia = previous.LeadingTrivia;
                next.TrailingTrivia = previous.TrailingTrivia;
                if (previous is StringValueSyntax { Token: { } previousToken } && next.Token is { } nextToken)
                {
                    nextToken.LeadingTrivia = previousToken.LeadingTrivia;
                    nextToken.TrailingTrivia = previousToken.TrailingTrivia;
                }
                field.Value = next;
            }
        }
        var updated = syntax.ToString();
        var document = TomlSerializer.Deserialize<TomlTable>(updated)
            ?? throw new InvalidDataException("The profile defaults could not be read back.");
        if (changes.Any(edit => !document.TryGetValue(edit.Key, out var value) || !Equals(value, edit.Value)))
            throw new InvalidDataException("The profile defaults could not be verified after editing.");
        return updated;
    }

    internal static byte[] Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > MaximumConfigBytes) throw new InvalidDataException("Profile configuration is too large.");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }
}
