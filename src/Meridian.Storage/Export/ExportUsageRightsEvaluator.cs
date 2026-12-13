using Meridian.Contracts.Export;
using Meridian.ProviderSdk;

namespace Meridian.Storage.Export;

/// <summary>
/// The permitted uses an operator has declared for one source. A null use list means nothing is declared.
/// </summary>
/// <param name="SourceId">Provider or provider-instance identity, matched case-insensitively.</param>
/// <param name="PermittedUses">Declared uses; null when undeclared.</param>
/// <param name="DeclarationBasis"><c>source-declaration</c> or <c>declarative-connector</c>.</param>
public sealed record ExportSourceEntitlement(
    string SourceId,
    IReadOnlyCollection<HistoricalDataUse>? PermittedUses,
    string DeclarationBasis);

/// <summary>
/// Supplies the operator's current usage-rights declarations to the export boundary. Implementations
/// must never widen a declaration: an unreadable or conflicting entry yields fewer uses, not more.
/// </summary>
public interface IExportEntitlementCatalog
{
    /// <summary>One consistent snapshot of every declared source, keyed case-insensitively by source ID.</summary>
    IReadOnlyDictionary<string, ExportSourceEntitlement> GetSnapshot();
}

/// <summary>
/// Judges whether retained records from each contributing source may leave Meridian for an intended use.
/// Uses the same rule as acquisition routing (<see cref="HistoricalSourceResolver.InternalUses"/>): an
/// undeclared source is assumed fit for internal research, backtest and display only. Redistribution and
/// valuation always need an explicit declaration, and records without a provider identity never satisfy
/// them. The result describes operator declarations; it is not a legal interpretation of any agreement.
/// </summary>
public static class ExportUsageRightsEvaluator
{
    /// <summary>Values written by sources that do not identify themselves.</summary>
    private static readonly HashSet<string> UnattributedSourceValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "unknown", "none", "null"
    };

    public const string Basis =
        "Judged from operator-entered declarations (Backfill.SourceDeclarations and declarative connector permittedUses) " +
        "against the provider identity recorded on each retained record. Meridian does not read or verify provider " +
        "agreements; a declaration is the operator's statement, not a confirmed licence. Undeclared sources are assumed " +
        "fit for internal research, backtest and display only, the same rule acquisition routing applies.";

    public const string Remediation =
        "Confirm the provider's terms, then record the use in Backfill.SourceDeclarations (permittedUses) for a built-in " +
        "provider or in the connector instance's permittedUses, or export for an internal use instead. Nothing was written.";

    /// <summary>True when a recorded source value carries no provider identity.</summary>
    public static bool IsUnattributed(string? source)
        => source is null || UnattributedSourceValues.Contains(source.Trim());

    /// <summary>Parses an intended-use name; null when it is not a known use.</summary>
    public static HistoricalDataUse? ParseUse(string? value)
    {
        var name = value?.Trim();
        // Enum.TryParse also accepts signed numbers and comma-separated names whose
        // combined value can denote a different use, including redistribution.
        return Enum.TryParse<HistoricalDataUse>(name, true, out var use)
            && string.Equals(name, Enum.GetName(use), StringComparison.OrdinalIgnoreCase) ? use : null;
    }

    /// <summary>
    /// Evaluates the intended use against every contributing source.
    /// </summary>
    /// <param name="use">Intended use of the exported data.</param>
    /// <param name="filesPerSource">Contributing source IDs with the number of retained files holding their records.</param>
    /// <param name="unattributedFiles">Retained files holding at least one record with no provider identity.</param>
    /// <param name="declarations">Declarations snapshot; an absent source is undeclared.</param>
    public static ExportUsageRightsAssessment Evaluate(
        HistoricalDataUse use,
        IReadOnlyDictionary<string, int> filesPerSource,
        int unattributedFiles,
        IReadOnlyDictionary<string, ExportSourceEntitlement>? declarations)
    {
        ArgumentNullException.ThrowIfNull(filesPerSource);
        var internalUse = HistoricalSourceResolver.InternalUses.Contains(use);
        var useName = Name(use);
        var sources = new List<ExportSourceUsageRights>();

        foreach (var (sourceId, fileCount) in filesPerSource.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            ExportSourceEntitlement? declared = null;
            declarations?.TryGetValue(sourceId, out declared);
            if (declared?.PermittedUses is { } uses)
            {
                var names = uses.Order().Select(Name).ToArray();
                sources.Add(uses.Contains(use)
                    ? new(sourceId, "entitled", names, declared.DeclarationBasis, fileCount, false,
                        $"Declared for {string.Join(", ", names)}.")
                    : new(sourceId, "not-entitled", names, declared.DeclarationBasis, fileCount, true,
                        names.Length == 0
                            ? $"The declaration permits no use, so {useName} is not permitted."
                            : $"Declared for {string.Join(", ", names)}, not {useName}."));
                continue;
            }

            sources.Add(internalUse
                ? new(sourceId, "assumed-internal", null, "undeclared", fileCount, false,
                    $"No usage rights are declared; internal {useName} is assumed.")
                : new(sourceId, "rights-not-established", null, "undeclared", fileCount, true,
                    $"No usage rights are declared, so {useName} is not established. Unknown rights are never treated as permission."));
        }

        if (unattributedFiles > 0)
        {
            sources.Add(internalUse
                ? new("(unattributed)", "unattributed", null, "unattributed", unattributedFiles, false,
                    $"Records carry no provider identity; internal {useName} is assumed.")
                : new("(unattributed)", "unattributed", null, "unattributed", unattributedFiles, true,
                    $"Records carry no provider identity, so no declaration can establish {useName}."));
        }

        var ordered = sources.OrderByDescending(static s => s.Blocking).ToArray();
        var blocking = ordered.Count(static s => s.Blocking);
        var assumed = ordered.Count(static s => !s.Blocking && s.Outcome is "assumed-internal" or "unattributed");
        var status = blocking > 0 ? "review-required" : assumed > 0 ? "permitted-with-assumptions" : "permitted";
        var summary = status switch
        {
            "review-required" => $"Export for {useName} needs review: {blocking} of {ordered.Length} source(s) are not established for it.",
            "permitted-with-assumptions" => $"Export for {useName} may proceed; {assumed} source(s) rely on the internal-use default.",
            _ => ordered.Length == 0
                ? $"Export for {useName}: no retained records contribute, so no source rights apply."
                : $"Export for {useName} may proceed; every source is declared for it."
        };

        return new(useName, status, blocking == 0, ordered, summary, blocking > 0 ? Remediation : null, Basis);
    }

    private static string Name(HistoricalDataUse use) => use.ToString().ToLowerInvariant();
}
