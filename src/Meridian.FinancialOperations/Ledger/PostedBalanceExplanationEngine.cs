using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>
/// Pure explanation of an already authorized, stable posted population. No source lookup, ledger
/// mutation, classification inference, valuation model or external verification occurs here.
/// </summary>
public static partial class PostedBalanceExplanationEngine
{
    public const string EngineVersion = "posted-balance-explanation-v2";
    public const int MaximumContributingEntries = 2000;

    private static readonly string[] Limitations =
    [
        "Driver labels are retained posting activity types, not independently established economic causes.",
        "Arithmetic reconciliation does not independently verify the journals or their referenced evidence. Open journal proof to inspect source support.",
        "Only the selected posted book, accounting basis, functional currency, dimensions and knowledge cutoff are explained. Unposted or hypothetical changes are excluded.",
        "Distinct unclassified or unsupported entries remain visible when their signed amounts offset to zero.",
        "Amount-bound evidence references apply only to their exact fund, book, period, journal, line and debit or credit side. Other journal references remain unverified pointers."
    ];

    public static PostedBalanceExplanationDto Build(
        PostedPeriodComparisonDto comparison,
        string accountKey,
        IReadOnlyList<LedgerJournalEntryRecord> currentSource,
        IReadOnlyList<LedgerJournalEntryRecord> priorSource,
        IReadOnlyList<LedgerJournalEntryDto> currentProjected,
        IReadOnlyList<LedgerJournalEntryDto> priorProjected)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountKey);
        if (comparison.Status != "Ready" || comparison.Baseline is null || comparison.PopulationHash is null)
            return Unavailable(comparison, accountKey, "Unavailable", "A complete comparable posted source population is required.");
        var accounts = comparison.Lines.Where(row => row.AccountKey == accountKey).ToArray();
        if (accounts.Length != 1)
            return Unavailable(comparison, accountKey, "Unavailable", "The selected account row is absent or ambiguous in this exact comparison.");

        try
        {
            var current = SelectSources(comparison, accountKey, currentSource, currentProjected);
            var prior = SelectSources(comparison, accountKey, priorSource, priorProjected);
            if (current.Keys.Concat(prior.Keys).GroupBy(key => key.EntryId)
                .Any(group => group.Select(key => key.JournalId).Distinct().Count() > 1))
                throw new InvalidDataException("The same posted line identity belongs to conflicting journals across the comparison.");
            var keys = current.Keys.Concat(prior.Keys).Distinct().OrderBy(key => key.JournalId).ThenBy(key => key.EntryId);
            var entries = new List<PostedBalanceExplanationEntryDto>();
            var inherited = 0;
            foreach (var key in keys)
            {
                current.TryGetValue(key, out var currentLine);
                prior.TryGetValue(key, out var priorLine);
                if (currentLine is not null && priorLine is not null)
                {
                    if (currentLine.SourceFingerprint != priorLine.SourceFingerprint)
                        throw new InvalidDataException("The same retained journal identity has conflicting content in the compared populations.");
                    // Immutable cumulative history belongs to both closes; never count it twice.
                    inherited++;
                    continue;
                }

                var source = currentLine ?? priorLine!;
                var record = source.Record;
                var line = source.Line;
                var activity = string.IsNullOrWhiteSpace(record.Entry.Metadata.ActivityType)
                    ? null : record.Entry.Metadata.ActivityType.Trim();
                var priorAmount = priorLine?.Amount ?? 0m;
                var currentAmount = currentLine?.Amount ?? 0m;
                entries.Add(new(
                    DriverKey(activity), record.Entry.JournalEntryId, line.EntryId, record.PeriodId,
                    record.GlobalSequence, record.CreatedAt,
                    record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime),
                    line.Description, activity, record.PostingKind, record.RuleId, record.RuleVersion,
                    record.SourceEventId, record.SourceJournalEntryId, line.Account.SecurityId, line.Account.Symbol,
                    line.Account.FinancialAccountId, priorAmount, currentAmount, checked(currentAmount - priorAmount),
                    source.EvidenceReferences.Select(ToEvidence)
                        .OrderBy(item => item.EvidenceId, StringComparer.Ordinal)
                        .ThenBy(item => item.Uri, StringComparer.Ordinal)
                        .ThenBy(item => item.SourceReference, StringComparer.Ordinal).ToArray()));
                if (entries.Count > MaximumContributingEntries)
                    return Unavailable(comparison, accountKey, "Unavailable",
                        $"The explanation exceeds the supported limit of {MaximumContributingEntries} contributing entries. Narrow the comparison scope; no partial source population is presented.");
            }

            entries = entries.OrderBy(item => item.EffectiveDate).ThenBy(item => item.GlobalSequence)
                .ThenBy(item => item.JournalEntryId).ThenBy(item => item.EntryId).ToList();
            var drivers = entries.GroupBy(item => item.DriverKey, StringComparer.Ordinal).Select(group =>
            {
                var activity = group.First().ActivityType;
                return new PostedBalanceExplanationDriverDto(group.Key, activity ?? "Unclassified posted activity",
                    activity, activity is not null, group.Sum(item => item.PriorAmount),
                    group.Sum(item => item.CurrentAmount), group.Sum(item => item.Change), group.Count(),
                    group.Count(item => item.EvidenceReferences.Count == 0));
            }).OrderByDescending(item => item.IsClassified).ThenBy(item => item.Key, StringComparer.Ordinal).ToArray();
            var account = accounts[0];
            var classified = drivers.Where(item => item.IsClassified).Sum(item => item.Change);
            var unclassified = drivers.Where(item => !item.IsClassified).Sum(item => item.Change);
            var change = checked(account.CurrentBalance - account.PriorBalance);
            var residual = checked(change - classified - unclassified);
            var unclassifiedCount = entries.Count(item => item.ActivityType is null);
            var complete = residual == 0m && unclassifiedCount == 0;
            var result = new PostedBalanceExplanationDto(complete ? "Ready" : "Incomplete",
                complete ? null : $"{unclassifiedCount} contributing entries lack retained activity classification; any reconciliation residual remains explicit.",
                EngineVersion, accountKey, comparison.PopulationHash, null, comparison.Measure,
                account.PriorBalance, account.CurrentBalance, change, classified, unclassified, residual,
                residual == 0m, "NotPerformed", entries.Count(item => item.EvidenceReferences.Count == 0),
                unclassifiedCount, inherited, entries.Count, drivers, entries, Limitations);
            var hash = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
            {
                comparison.LedgerBookId,
                comparison.FundProfileId,
                comparison.AccountingBasis,
                comparison.Currency,
                comparison.AccountingPolicyId,
                comparison.AccountingPolicyVersion,
                comparison.AsOf,
                comparison.Current,
                comparison.Baseline,
                comparison.Dimensions,
                Explanation = result
            }));
            return result with { ExplanationHash = hash };
        }
        catch (Exception exception) when (exception is InvalidDataException or OverflowException)
        {
            return Unavailable(comparison, accountKey, "Unavailable",
                exception is OverflowException
                    ? "The explanation exceeds supported exact decimal arithmetic. No partial financial result is presented."
                    : exception.Message);
        }
    }

    public static PostedBalanceExplanationDto Unavailable(PostedPeriodComparisonDto comparison, string accountKey,
        string status, string reason)
        => new(status, reason, EngineVersion, accountKey, comparison.PopulationHash ?? string.Empty, null,
            comparison.Measure, null, null, null, null, null, null, false, "NotPerformed", 0, 0, 0, 0,
            [], [], Limitations);

    private static string DriverKey(string? activity) => activity is null ? "unclassified" : $"activity:{activity}";

    private static PostedBalanceExplanationEvidenceDto ToEvidence(JournalEvidenceReference evidence)
        => new(evidence.EvidenceId, evidence.Uri, evidence.Kind, evidence.SourceSystem, evidence.SourceReference,
            evidence.ContentHash, evidence.RetainedAtUtc, evidence.RetainedBy, evidence.ReviewStatus,
            evidence.ReviewedBy, evidence.ReviewedAtUtc, evidence.EffectiveDate, evidence.EvidenceVersion,
            evidence.SubjectType, evidence.SubjectId);
}
