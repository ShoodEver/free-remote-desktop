using System.Text.RegularExpressions;

namespace AvantRD.Agent.Core;

// Finds the 10-char session key (see MD\1-Web-System.md).
// Normal case: the agent's own file name, e.g. "AvantRD-Support-ABCDE12345.exe" or "... (1).exe".
// Dev / fallback: the key itself, or the /Join/{key} page address.
public static partial class SessionKey
{
    [GeneratedRegex(@"AvantRD-Support-([0-9A-Za-z]{10})", RegexOptions.IgnoreCase)]
    private static partial Regex FileNameRegex();

    [GeneratedRegex(@"/Join/([0-9A-Za-z]{10})", RegexOptions.IgnoreCase)]
    private static partial Regex JoinUrlRegex();

    [GeneratedRegex(@"^[0-9A-Za-z]{10}$")]
    private static partial Regex BareKeyRegex();

    public static string? FromFileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        var match = FileNameRegex().Match(Path.GetFileName(path));
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    // Accepts a file name, a /Join/{key} address or the bare key.
    public static string? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var text = input.Trim();

        var match = FileNameRegex().Match(text);
        if (match.Success)
            return match.Groups[1].Value.ToUpperInvariant();

        match = JoinUrlRegex().Match(text);
        if (match.Success)
            return match.Groups[1].Value.ToUpperInvariant();

        return BareKeyRegex().IsMatch(text) ? text.ToUpperInvariant() : null;
    }
}
