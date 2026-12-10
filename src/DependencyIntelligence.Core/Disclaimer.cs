namespace DependencyIntelligence.Core;

/// <summary>
/// Disclaimer text shown wherever the tool produces output people or AI agents may act on.
/// The full terms are in DISCLAIMER.md.
/// </summary>
public static class Disclaimer
{
    /// <summary>
    /// One line, for output that repeats on every PR comment, console run, MCP result and plugin call.
    /// Kept short on purpose: repeated long warnings are noise and cost AI agents tokens on every call.
    /// </summary>
    public const string Short =
        "Automated analysis; may be incomplete or wrong and is not a guarantee of safety. "
        + "Provided without warranty (see DISCLAIMER.md).";

    /// <summary>
    /// Fuller wording for one-off places such as the API documentation.
    /// </summary>
    public const string Long =
        "Automated decision support for dependency upgrades. Results can be wrong or incomplete, and a low risk "
        + "result does not mean a change is safe. Provided as is, without warranty, and the authors accept no liability "
        + "for its use to the extent the law allows. See DISCLAIMER.md.";
}
