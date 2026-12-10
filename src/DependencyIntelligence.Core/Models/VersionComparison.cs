namespace DependencyIntelligence.Core.Models;

/// <summary>
/// Approximate version parsing and ordering shared by the risk engine and fix-version suggestions.
/// Handles dotted numeric versions ("1.2.3"), range prefixes ("^1.2", "~1.2", ">=1.2") and
/// pre-release suffixes ("1.0.0-beta.1"). Exotic schemes (calendar versions with letters, epochs) are
/// compared on their numeric parts only, so treat results as a best effort.
/// </summary>
public static class VersionComparison
{
    /// <summary>
    /// Numeric components of the version core, e.g. "^18.2.0-rc.1" gives [18, 2, 0].
    /// </summary>
    public static int[] ParseParts(string version)
    {
        var core = version.Trim().TrimStart('^', '~', '>', '<', '=', 'v', 'V', ' ');
        var suffixAt = core.IndexOfAny(['-', '+']);
        if (suffixAt >= 0)
            core = core[..suffixAt];

        return core.Split('.')
            .Select(part =>
            {
                var digits = new string(part.TakeWhile(char.IsDigit).ToArray());
                return int.TryParse(digits, out var value) ? value : 0;
            })
            .ToArray();
    }

    /// <summary>
    /// Negative when a is older than b, zero when equal, positive when newer. A pre-release sorts before its release.
    /// </summary>
    public static int Compare(string a, string b)
    {
        var left = ParseParts(a);
        var right = ParseParts(b);

        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var l = i < left.Length ? left[i] : 0;
            var r = i < right.Length ? right[i] : 0;
            if (l != r) return l.CompareTo(r);
        }

        var leftPre = IsPreRelease(a);
        var rightPre = IsPreRelease(b);
        return leftPre == rightPre ? 0 : leftPre ? -1 : 1;
    }

    private static bool IsPreRelease(string version)
        => version.Trim().TrimStart('^', '~', '>', '<', '=', 'v', 'V', ' ').Contains('-');
}
