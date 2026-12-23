namespace BOOBS.Web.Shell;

/// <summary>
/// Compact metric badge displayed in the header banner of <see cref="SptModPageShell"/>.
/// </summary>
public sealed record ModStatPill(
    string Label,
    string Value,
    string? AccentCssClass = null);
