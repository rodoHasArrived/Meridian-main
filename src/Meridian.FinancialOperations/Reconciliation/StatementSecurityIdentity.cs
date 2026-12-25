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
/// given one shared label per security before the matcher runs. An identifier that is ambiguous, could
/// not be read, or is recorded for other dates with no certain holder on this one keeps its text and matches
/// only the same text, never a security it named on another date. An unknown identifier is compared as text
/// too, including with the same text that was resolved on another date. An identifier recorded only from a later
/// day, as every load records it, names the one security ever recorded with it, and the run retains that this was assumed.
/// </summary>
internal static class StatementSecurityIdentity
{
    // Advances the comparison policy only for runs that used the Security Master.
    private const string PolicySuffix = "+security-identity-v1";

    private const string IdentityConflictCode = "TRANSACTION_IDENTITY_CONFLICT";

    /// <summary>Most Security Master reads one run may make; identifiers after that are compared as text.</summary>
    internal const int MaxLookups = 5_000;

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
        var lookups = new Lookups(securities);
        var available = true;
        foreach (var (identifier, asOf) in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (available)
            {
                try
                {
                    resolved.Add(await ResolveOneAsync(lookups, identifier, asOf, ct).ConfigureAwait(false));
                    continue;
                }
                catch (LookupLimitException)
                {
                    resolved.Add(new(identifier, asOf, Statuses.NotChecked, null, null, []));
                    continue;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The caller stops the run on an Unavailable answer, so nothing is compared or retained.
                    available = false;
                    logger?.LogWarning(exception,
                        "Security Master could not be read during statement matching; {RemainingCount} identifiers were not resolved",
                        wanted.Length - resolved.Count);
                }
            }

            resolved.Add(new(identifier, asOf, Statuses.Unavailable, null, null, []));
        }

        if (resolved.Count(static item => item.Status == Statuses.NotChecked) is var skipped and > 0)
        {
            logger?.LogWarning("Statement matching needs more than {MaxLookups} Security Master lookups; {UncheckedCount} identifiers are compared as text",
                MaxLookups, skipped);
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
    /// Restores the statement rows as imported, and marks an unmatched record, or a pair that shares an
    /// external ID, whose identifier the Security Master could not settle as a security-mapping break that
    /// says why.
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
            var engine = item.EngineResult;
            // Records paired by a shared external ID disagree on what they name, so either side may be the gap.
            var conflict = engine.BreakCode == IdentityConflictCode;
            if (engine.Kind == StatementMatchKind.Cash || (engine.MatchTier != StatementMatchTier.Unmatched && !conflict))
                return item;

            var stated = item.StatementRow is { } row ? Key(row.Symbol, row.TradeDate) : default;
            var booked = engine.InternalEvidenceReference is { } reference && book.TryGetValue(reference, out var known) ? known : default;
            var gaps = (conflict ? new[] { stated, booked } : [item.StatementRow is null ? booked : stated])
                .Where(static key => key.Identifier is { Length: > 0 }).Distinct()
                .Select(key => byKey.GetValueOrDefault(key)).OfType<StatementSecurityResolution>()
                .Where(static answer => Reason(answer) is not null).ToArray();
            if (gaps.Length == 0)
                return item;

            var explanation = string.Join(" ", gaps.Select(Reason).Prepend(engine.Explanation).Where(static text => !string.IsNullOrWhiteSpace(text)));
            // Only a missing or contested mapping can be corrected by adding one. A Security Master that was not
            // read, or an identifier recorded for other dates, is explained and nothing more.
            var mapping = gaps.Any(static gap => gap.Status is Statuses.Ambiguous or Statuses.NotFound) && (!conflict || NamesOnlyTheInstrumentDifferently(engine));
            return item with
            {
                Record = !mapping ? item.Record : item.Record with
                {
                    Classification = item.Record.Classification ?? ReconciliationBreakClassifications.SecurityMapping
                },
                EngineResult = engine with { Explanation = explanation },
                MatchEvidence = item.MatchEvidence with { Explanation = explanation }
            };
        }
    }

    /// <summary>The conflict code also covers a different currency or transaction type, which no mapping settles.</summary>
    private static bool NamesOnlyTheInstrumentDifferently(StatementMatchResult engine)
        => engine.BrokerRecords is [NormalizedStatementTransaction stated] && engine.InternalRecords is [InternalLedgerTransaction booked]
            && Normalize(stated.Currency) == Normalize(booked.Currency) && Normalize(stated.TransactionType) == Normalize(booked.TransactionType);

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

    private static async Task<StatementSecurityResolution> ResolveOneAsync(Lookups lookups,
        string identifier, DateOnly asOf, CancellationToken ct)
    {
        // A row states a date, not a time. Noon UTC falls after a change that took effect that
        // day; the previous day covers a row that still names the identifier that just ended.
        var noon = new DateTimeOffset(asOf.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var kinds = Kinds(identifier);
        foreach (var kind in kinds)
        {
            var found = await lookups.OnAsync(kind, identifier, noon, ct).ConfigureAwait(false);
            if (found.Status == SecurityResolutionStatus.NotFound && asOf > DateOnly.MinValue)
                found = await lookups.OnAsync(kind, identifier, noon.AddDays(-1), ct).ConfigureAwait(false);
            if (found.Status == SecurityResolutionStatus.Resolved && found.SecurityId is { } id)
                return new(identifier, asOf, Statuses.Resolved, kind.ToString(), id, []);
            if (found.Status == SecurityResolutionStatus.Ambiguous)
                return new(identifier, asOf, Statuses.Ambiguous, kind.ToString(), null, found.CandidateSecurityIds.Order().ToArray());
        }

        // Nothing is recorded for the date. Every load dates an identifier from itself, so look at the other dates.
        foreach (var kind in kinds)
        {
            if (await lookups.WindowsAsync(kind, identifier, ct).ConfigureAwait(false) is not { Count: > 0 } windows)
                continue;
            DateOnly? recordedFrom = windows.Min(static window => window.ValidFrom) is { } first ? DateOnly.FromDateTime(first.UtcDateTime) : null;
            // A ticker passes from one security to another, so it needs a record that leaves no room for an
            // earlier holder. The other kinds stay with one security for good.
            var claims = SecurityIdentityClaims.AtAnyTime(windows);
            var assumed = kind == SecurityIdentifierKind.Ticker
                ? SecurityIdentityClaims.RecordedOnlyAfter(windows, noon)?.Claim
                : claims is [var only] ? only : null;
            return new(identifier, asOf, assumed is null ? Statuses.NotRecordedOnDate : Statuses.AssumedFromCurrentRecord, kind.ToString(),
                assumed is null ? null : SecurityIdentityClaims.CurrentId(windows, assumed), assumed is null ? [.. claims.Select(static claim => claim.SecurityId)] : [])
            { RecordedFrom = recordedFrom };
        }

        return new(identifier, asOf, Statuses.NotFound, null, null, []);
    }

    /// <summary>
    /// The Security Master reads of one run. A resolver that lists an identifier's recorded windows is asked
    /// once per identifier, however many dates name it; one that answers single dates is asked per date.
    /// </summary>
    private sealed class Lookups(ISecurityResolver securities)
    {
        private readonly Dictionary<(SecurityIdentifierKind Kind, string Identifier), IReadOnlyList<SecurityIdentityClaimWindow>?> _windows = [];
        private readonly Dictionary<(SecurityIdentifierKind Kind, string Identifier, DateTimeOffset AsOf), SecurityCanonicalResolution> _dated = [];
        private bool _listsWindows = true;
        private int _reads;

        public async Task<IReadOnlyList<SecurityIdentityClaimWindow>?> WindowsAsync(SecurityIdentifierKind kind, string identifier, CancellationToken ct)
        {
            if (!_listsWindows)
                return null;
            if (_windows.TryGetValue((kind, identifier), out var known))
                return known;
            CountRead();
            var windows = await securities.FindClaimWindowsAsync(kind, identifier, ct).ConfigureAwait(false);
            _listsWindows = windows is not null;
            return _windows[(kind, identifier)] = windows;
        }

        /// <summary>
        /// Counts retired claimants too, because an old row may belong to one. A single claimant is then
        /// followed to the security it was merged into.
        /// </summary>
        public async Task<SecurityCanonicalResolution> OnAsync(SecurityIdentifierKind kind, string identifier, DateTimeOffset asOf, CancellationToken ct)
        {
            if (await WindowsAsync(kind, identifier, ct).ConfigureAwait(false) is { } windows)
            {
                var claims = SecurityIdentityClaims.InWindow(windows, asOf, asOf);
                return claims is [var only]
                    ? SecurityCanonicalResolution.Resolve(SecurityIdentityClaims.CurrentId(windows, only))
                    : SecurityCanonicalResolution.FromClaims(claims, activeOnly: false);
            }

            if (_dated.TryGetValue((kind, identifier, asOf), out var known))
                return known;
            CountRead();
            var claim = await securities.ResolveCanonicalAsync(new ResolveSecurityRequest(kind, identifier, null, asOf), ct).ConfigureAwait(false);
            if (claim.Status == SecurityResolutionStatus.Resolved)
            {
                CountRead();
                var active = await securities.ResolveCanonicalAsync(new ResolveSecurityRequest(kind, identifier, null, asOf, ActiveOnly: true), ct).ConfigureAwait(false);
                if (active.Status == SecurityResolutionStatus.Resolved)
                    claim = active;
            }

            return _dated[(kind, identifier, asOf)] = claim;
        }

        private void CountRead()
        {
            if (_reads >= MaxLookups)
                throw new LookupLimitException();
            _reads++;
        }
    }

    private sealed class LookupLimitException : Exception;

    /// <summary>The kinds that name one security, whoever states them, and whose format the text has. A ticker has none to check.</summary>
    private static readonly SecurityIdentifierKind[] FormattedKinds =
    [
        SecurityIdentifierKind.Cusip, SecurityIdentifierKind.Isin, SecurityIdentifierKind.Sedol, SecurityIdentifierKind.Figi,
        SecurityIdentifierKind.OccOptionSymbol
    ];

    private static IReadOnlyList<SecurityIdentifierKind> Kinds(string identifier) =>
        [.. FormattedKinds.Where(kind => SecurityIdentifierNormalizer.TryValidateFormat(kind, identifier, out _)), SecurityIdentifierKind.Ticker];

    private static string? Reason(StatementSecurityResolution item)
    {
        var date = Day(item.AsOf);
        return item.Status switch
        {
            Statuses.Ambiguous => string.Create(CultureInfo.InvariantCulture,
                $"Security mapping: {item.IdentifierKind} '{item.Identifier}' names {item.CandidateSecurityIds.Count} securities on {date}, so it was compared as text."),
            Statuses.NotFound => $"Security mapping: '{item.Identifier}' is not in the Security Master as a {string.Join(" or ", Kinds(item.Identifier).Select(Name))} on {date}, so it was compared as text.",
            Statuses.NotRecordedOnDate => string.Create(CultureInfo.InvariantCulture,
                $"{item.IdentifierKind} '{item.Identifier}' is recorded in the Security Master, but for no security on {date} (it is recorded for {item.CandidateSecurityIds.Count} {(item.CandidateSecurityIds.Count == 1 ? "security" : "securities")}{(item.RecordedFrom is { } from ? $", first from {Day(from)}" : "")}), so it was compared as text."),
            Statuses.NotChecked => string.Create(CultureInfo.InvariantCulture,
                $"The run reached its limit of {MaxLookups} Security Master lookups, so '{item.Identifier}' was compared as text."),
            Statuses.Unavailable => $"The Security Master could not be read, so '{item.Identifier}' was compared as text.",
            _ => null
        };

        static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string Name(SecurityIdentifierKind kind) => kind switch
        {
            SecurityIdentifierKind.Ticker => "ticker",
            SecurityIdentifierKind.OccOptionSymbol => "OCC option symbol",
            _ => kind.ToString().ToUpperInvariant()
        };
    }

    private static Dictionary<(string Identifier, DateOnly AsOf), StatementSecurityResolution> Index(
        IReadOnlyList<StatementSecurityResolution> resolutions)
        => resolutions.ToDictionary(item => (item.Identifier, item.AsOf));

    /// <summary>
    /// The Security Master named several securities, could not answer, or records the identifier for other dates
    /// only, so none may be assumed. A reused ticker must not name its later or earlier holder.
    /// </summary>
    private static bool IsUnsettled(StatementSecurityResolution item)
        => item.SecurityId is null
            && item.Status is (Statuses.Ambiguous or Statuses.NotRecordedOnDate or Statuses.Unavailable or Statuses.NotChecked);

    private static bool IsCash(CanonicalStatementRow row)
        => row.ActivityType.Trim().ToLowerInvariant() is "cash" or "cashbalance";

    internal static (string Identifier, DateOnly AsOf) Key(string? identifier, DateOnly asOf) => (Normalize(identifier), asOf);

    private static string Normalize(string? identifier) => identifier?.Trim().ToUpperInvariant() ?? string.Empty;
}
