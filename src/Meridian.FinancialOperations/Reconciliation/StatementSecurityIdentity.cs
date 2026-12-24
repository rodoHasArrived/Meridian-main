using System.Globalization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Microsoft.Extensions.Logging;
using Statuses = Meridian.DataIntegration.Reconciliation.StatementSecurityResolutionStatuses;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Lets a statement row and a book record match when they name one security by different identifiers.
/// Identifiers are resolved through the Security Master at each record's own date, then both sides are
/// given one shared label per security before the matcher runs. An identifier that is ambiguous or
/// could not be read keeps its text and matches only the same text, never a security it named on
/// another date. An unknown identifier is compared as text too, including with the same text that
/// was resolved on another date.
/// </summary>
internal static class StatementSecurityIdentity
{
    // Advances the comparison policy only for runs that used the Security Master.
    private const string PolicySuffix = "+security-identity-v1";

    /// <summary>
    /// Resolves every identifier in the statement and the book. Returns null, meaning "compare as
    /// text", when the host has no Security Master or the run compares booked bank activity.
    /// </summary>
    public static async Task<IReadOnlyList<StatementSecurityResolution>?> ResolveAsync(ISecurityResolver? securities,
        IReadOnlyList<CanonicalStatementRow> rows, InternalReconciliationPopulations populations,
        ILogger? logger, CancellationToken ct)
    {
        if (securities is null || populations.BankActivity is not null)
            return null;

        var wanted = rows.Where(row => !IsCash(row)).Select(row => Key(row.Symbol, row.TradeDate))
            .Concat(populations.Positions.Select(position => Key(position.SecurityId, position.AsOfDate)))
            .Concat(populations.LedgerTransactions.Select(transaction => Key(transaction.SecurityId, transaction.TradeDate)))
            .Where(key => key.Identifier.Length > 0).Distinct()
            .OrderBy(key => key.Identifier, StringComparer.Ordinal).ThenBy(key => key.AsOf).ToArray();
        var resolved = new List<StatementSecurityResolution>(wanted.Length);
        var available = true;
        foreach (var (identifier, asOf) in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (available)
            {
                try
                {
                    resolved.Add(await ResolveOneAsync(securities, identifier, asOf, ct).ConfigureAwait(false));
                    continue;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The run stays usable, but it must say that identities were not checked.
                    available = false;
                    logger?.LogWarning(exception,
                        "Security Master could not be read during statement matching; {RemainingCount} identifiers are compared as text",
                        wanted.Length - resolved.Count);
                }
            }

            resolved.Add(new(identifier, asOf, Statuses.Unavailable, null, null, []));
        }

        return resolved;
    }

    /// <summary>Gives every record of one resolved security the same label. Nothing else changes.</summary>
    public static (IReadOnlyList<CanonicalStatementRow> Rows, InternalReconciliationPopulations Populations) Apply(
        IReadOnlyList<CanonicalStatementRow> rows, InternalReconciliationPopulations populations,
        IReadOnlyList<StatementSecurityResolution>? resolutions)
    {
        if (resolutions is null)
            return (rows, populations);

        var byKey = Index(resolutions);
        var bookText = populations.Positions.Select(position => Normalize(position.SecurityId))
            .Concat(populations.LedgerTransactions.Select(transaction => Normalize(transaction.SecurityId)))
            .ToHashSet(StringComparer.Ordinal);
        var owners = resolutions.Where(item => item.SecurityId.HasValue)
            .GroupBy(item => item.Identifier, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => item.SecurityId!.Value).Distinct().ToArray(), StringComparer.Ordinal);
        // Text kept as stated may not double as a security's label, or it would match that security.
        var keptAsText = resolutions.Where(IsUnsettled).Select(item => item.Identifier).ToHashSet(StringComparer.Ordinal);
        // Prefer the book's own identifier as the label. A ticker that named two securities on
        // different dates cannot label either of them.
        var labels = resolutions.Where(item => item.SecurityId.HasValue).GroupBy(item => item.SecurityId!.Value)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Identifier)
                .Where(identifier => owners[identifier].Length == 1 && !keptAsText.Contains(identifier))
                .OrderBy(identifier => bookText.Contains(identifier) ? 0 : 1).ThenBy(identifier => identifier, StringComparer.Ordinal)
                .FirstOrDefault() ?? group.Key.ToString("D"));

        return (rows.Select(row => IsCash(row) || string.IsNullOrWhiteSpace(row.Symbol) ? row
                    : row with { Symbol = Label(row.Symbol, row.TradeDate) }).ToArray(),
            populations with
            {
                Positions = populations.Positions.Select(position => string.IsNullOrWhiteSpace(position.SecurityId) ? position
                    : position with { SecurityId = Label(position.SecurityId, position.AsOfDate) }).ToArray(),
                LedgerTransactions = populations.LedgerTransactions.Select(transaction => string.IsNullOrWhiteSpace(transaction.SecurityId) ? transaction
                    : transaction with { SecurityId = Label(transaction.SecurityId, transaction.TradeDate) }).ToArray()
            });

        string Label(string text, DateOnly asOf)
        {
            var key = Key(text, asOf);
            if (byKey.TryGetValue(key, out var item))
            {
                if (item.SecurityId is { } id)
                    return labels[id];
                if (IsUnsettled(item))
                    return text;
            }

            // Unknown text still matches the same text on the other side, which may have been
            // resolved on its own date and relabelled.
            return owners.TryGetValue(key.Identifier, out var known) && known.Length == 1 ? labels[known[0]] : text;
        }
    }

    /// <summary>
    /// Restores the statement rows as imported, and marks an unmatched record whose identifier the
    /// Security Master could not settle as a security-mapping break that says why.
    /// </summary>
    public static StatementRunMatchResult Explain(StatementRunMatchResult result,
        IReadOnlyList<CanonicalStatementRow> rows, InternalReconciliationPopulations populations,
        IReadOnlyList<StatementSecurityResolution>? resolutions)
    {
        if (resolutions is null)
            return result;

        var byKey = Index(resolutions);
        var original = rows.GroupBy(row => row.SourceRowNumber).ToDictionary(group => group.Key, group => group.First());
        var book = populations.Positions.Select(position => (position.EvidenceReference, Key: Key(position.SecurityId, position.AsOfDate)))
            .Concat(populations.LedgerTransactions.Select(transaction =>
                (transaction.EvidenceReference, Key: Key(transaction.SecurityId, transaction.TradeDate))))
            .GroupBy(item => item.EvidenceReference, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Key).First(), StringComparer.OrdinalIgnoreCase);
        return result with { Breaks = result.Breaks.Select(ExplainBreak).ToArray() };

        StatementRunBreak ExplainBreak(StatementRunBreak item)
        {
            if (item.StatementRow is { } compared && original.TryGetValue(compared.SourceRowNumber, out var imported))
                item = item with { StatementRow = imported };
            if (item.EngineResult.MatchTier != StatementMatchTier.Unmatched || item.EngineResult.Kind == StatementMatchKind.Cash)
                return item;

            var key = item.StatementRow is { } row ? Key(row.Symbol, row.TradeDate)
                : item.EngineResult.InternalEvidenceReference is { } reference && book.TryGetValue(reference, out var known) ? known
                : default;
            if (key.Identifier is not { Length: > 0 } || !byKey.TryGetValue(key, out var resolution) || Reason(resolution) is not { } reason)
                return item;

            var explanation = string.IsNullOrWhiteSpace(item.EngineResult.Explanation) ? reason : $"{item.EngineResult.Explanation} {reason}";
            return item with
            {
                // An unreadable Security Master says nothing about the mapping, so it is only explained.
                Record = resolution.Status == Statuses.Unavailable ? item.Record : item.Record with
                {
                    Classification = item.Record.Classification ?? ReconciliationBreakClassifications.SecurityMapping
                },
                EngineResult = item.EngineResult with { Explanation = explanation },
                MatchEvidence = item.MatchEvidence with { Explanation = explanation }
            };
        }
    }

    /// <summary>The comparison policy of a run: <paramref name="matcherPolicy"/>, marked when identifiers were resolved.</summary>
    public static string PolicyFingerprint(string matcherPolicy, IReadOnlyList<StatementSecurityResolution>? resolutions)
        => resolutions is null ? matcherPolicy : Sha256Digest.ComputeUtf8(matcherPolicy + PolicySuffix);

    /// <summary>Records what was resolved, and separates the run's comparison policy from text-only runs.</summary>
    public static StatementRunMatchArtifact Retain(StatementRunMatchArtifact artifact,
        IReadOnlyList<StatementSecurityResolution>? resolutions)
    {
        if (resolutions is null)
            return artifact;
        var policy = artifact.SourceComparisonPolicyFingerprint is { } fingerprint
            ? PolicyFingerprint(fingerprint, resolutions) : null;
        return artifact with
        {
            SecurityResolutions = resolutions,
            SourceComparisonPolicyFingerprint = policy,
            ExecutedTolerancePolicy = artifact.ExecutedTolerancePolicy is { } executed && policy is not null
                ? executed with { ComparisonPolicyFingerprint = policy } : artifact.ExecutedTolerancePolicy
        };
    }

    private static async Task<StatementSecurityResolution> ResolveOneAsync(ISecurityResolver securities,
        string identifier, DateOnly asOf, CancellationToken ct)
    {
        foreach (var kind in Kinds(identifier))
        {
            // A row states a date, not a time. Noon UTC falls after a change that took effect that
            // day; the previous day covers a row that still names the identifier that just ended.
            var noon = new DateTimeOffset(asOf.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var found = await ClaimAsync(securities, kind, identifier, noon, ct).ConfigureAwait(false);
            if (found.Status == SecurityResolutionStatus.NotFound && asOf > DateOnly.MinValue)
                found = await ClaimAsync(securities, kind, identifier, noon.AddDays(-1), ct).ConfigureAwait(false);
            if (found.Status == SecurityResolutionStatus.Resolved && found.SecurityId is { } id)
                return new(identifier, asOf, Statuses.Resolved, kind.ToString(), id, []);
            if (found.Status == SecurityResolutionStatus.Ambiguous)
                return new(identifier, asOf, Statuses.Ambiguous, kind.ToString(), null, found.CandidateSecurityIds.Order().ToArray());
        }

        return new(identifier, asOf, Statuses.NotFound, null, null, []);
    }

    /// <summary>
    /// Counts retired claimants too, because an old row may belong to one. A single claimant is then
    /// followed to the security it was merged into.
    /// </summary>
    private static async Task<SecurityCanonicalResolution> ClaimAsync(ISecurityResolver securities,
        SecurityIdentifierKind kind, string identifier, DateTimeOffset asOf, CancellationToken ct)
    {
        var claim = await securities.ResolveCanonicalAsync(new ResolveSecurityRequest(kind, identifier, null, asOf), ct).ConfigureAwait(false);
        if (claim.Status != SecurityResolutionStatus.Resolved)
            return claim;
        var active = await securities.ResolveCanonicalAsync(new ResolveSecurityRequest(kind, identifier, null, asOf, ActiveOnly: true), ct).ConfigureAwait(false);
        return active.Status == SecurityResolutionStatus.Resolved ? active : claim;
    }

    private static IEnumerable<SecurityIdentifierKind> Kinds(string identifier)
    {
        if (SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.Cusip, identifier, out _))
            yield return SecurityIdentifierKind.Cusip;
        if (SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.Isin, identifier, out _))
            yield return SecurityIdentifierKind.Isin;
        yield return SecurityIdentifierKind.Ticker;
    }

    private static string? Reason(StatementSecurityResolution item)
    {
        var date = item.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return item.Status switch
        {
            Statuses.Ambiguous => string.Create(CultureInfo.InvariantCulture,
                $"Security mapping: {item.IdentifierKind} '{item.Identifier}' names {item.CandidateSecurityIds.Count} securities on {date}, so it was compared as text."),
            Statuses.NotFound => $"Security mapping: '{item.Identifier}' is not in the Security Master on {date}, so it was compared as text.",
            Statuses.Unavailable => $"The Security Master could not be read, so '{item.Identifier}' was compared as text.",
            _ => null
        };
    }

    private static Dictionary<(string Identifier, DateOnly AsOf), StatementSecurityResolution> Index(
        IReadOnlyList<StatementSecurityResolution> resolutions)
        => resolutions.ToDictionary(item => (item.Identifier, item.AsOf));

    /// <summary>The Security Master named several securities or could not answer, so none may be assumed.</summary>
    private static bool IsUnsettled(StatementSecurityResolution item)
        => item.SecurityId is null && item.Status is (Statuses.Ambiguous or Statuses.Unavailable);

    private static bool IsCash(CanonicalStatementRow row)
        => row.ActivityType.Trim().ToLowerInvariant() is "cash" or "cashbalance";

    private static (string Identifier, DateOnly AsOf) Key(string? identifier, DateOnly asOf) => (Normalize(identifier), asOf);

    private static string Normalize(string? identifier) => identifier?.Trim().ToUpperInvariant() ?? string.Empty;
}
