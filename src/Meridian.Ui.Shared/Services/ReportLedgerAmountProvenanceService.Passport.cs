using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using static Meridian.Ui.Shared.Services.AmountPassportFacts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ReportLedgerAmountProvenanceService
{
    private static AmountPassportIdentityDto ReportIdentity(string subjectId, LedgerAmountScopeDto scope,
        ReportingAuthoritativeSourceCheckpoint source)
        => new(LedgerKind, subjectId, new(scope.TenantId, scope.CompanyId, source.AccountingBasis,
            scope.FundProfileId, scope.LedgerBookId, scope.PeriodId, OrganizationId: source.OrganizationId),
            Timestamp(source.CutoffUtc), source.CheckpointHash);

    private static AmountPassportReferenceDto ReportReference(string subjectId, ReportLedgerAmountBindingDto amount,
        ReportingAuthoritativeSourceCheckpoint source)
        => new(ReportIdentity(subjectId, amount.Scope, source), amount.Currency, CurrencyUnit, "calculated",
            amount.Amount == 0m, ExactValue: Exact(amount.Amount));

    // List resolves every current row. Keep ambiguous identities unavailable even when only
    // one of the duplicates has a matching scope or currency.
    internal static Dictionary<string, ReportLedgerAmountBindingDto?>? IndexComparatives(
        ReportingLedgerPopulationSnapshot population)
    {
        if (population.Request.StatementControl?.Comparison is null)
            return null;

        var amounts = new Dictionary<string, ReportLedgerAmountBindingDto?>(StringComparer.Ordinal);
        foreach (var amount in population.ReportAmounts)
        {
            if (!amounts.TryAdd(amount.AmountId, amount))
                amounts[amount.AmountId] = null;
        }
        return amounts;
    }

    /// <summary>
    /// The comparative prior-period binding for the same statement row and measure in the same retained
    /// population, or null. Comparative rows themselves have no comparative.
    /// </summary>
    internal static ReportLedgerAmountBindingDto? Comparative(ReportLedgerAmountBindingDto amount,
        ReportingLedgerPopulationSnapshot population, IReadOnlyDictionary<string, ReportAmountStatementRowDto> rows,
        IReadOnlyDictionary<string, ReportLedgerAmountBindingDto?>? index = null)
    {
        if (population.Request.StatementControl?.Comparison is not { } prior
            || !rows.TryGetValue(amount.AmountId, out var row) || row.ComparisonPeriodId is not null)
            return null;
        var priorId = ReportAmountBindingBuilder.ComparativeIdentity(row, prior.PeriodId);
        // A single passport only needs one prior amount, so avoid building the list index for it.
        ReportLedgerAmountBindingDto? match;
        if (index is not null)
            match = index.GetValueOrDefault(priorId);
        else
        {
            var matches = population.ReportAmounts.Where(candidate => candidate.AmountId == priorId).Take(2).ToArray();
            match = matches.Length == 1 ? matches[0] : null;
        }
        return match is not null && match.Currency == amount.Currency && match.Scope == amount.Scope ? match : null;
    }

    /// <summary>Adds the Change group from the retained comparative figure; nothing is recomputed live.</summary>
    private static EvidencePacketDto WithRetainedChange(EvidencePacketDto packet, AmountPassportChangeDto? change)
    {
        if (change is null || packet.LedgerAmount?.AmountPassport is not { ExactValue: not null } passport)
            return packet;
        return packet with { LedgerAmount = packet.LedgerAmount with { AmountPassport = passport with { Change = change } } };
    }

    /// <summary>The Change group for a current-period amount, or null without a retained comparative.</summary>
    internal static AmountPassportChangeDto? RetainedChange(string runId, ReportLedgerAmountBindingDto amount,
        ReportingLedgerPopulationSnapshot population, ReportingAuthoritativeSourceCheckpoint source,
        IReadOnlyDictionary<string, ReportAmountStatementRowDto> rows)
    {
        if (population.Request.StatementControl?.Comparison is not { } prior
            || Comparative(amount, population, rows) is not { } comparative)
            return null;
        return new AmountPassportChangeDto("retained-comparative", Exact(comparative.Amount),
            Exact(amount.Amount - comparative.Amount), prior.PeriodId.ToString("D"), Date(prior.StartDate),
            Date(prior.EndDate), prior.CloseSnapshotVersion, prior.CloseSnapshotHashSha256,
            ReportIdentity($"report:{runId}:{comparative.AmountId}", comparative.Scope, source));
    }

    /// <summary>The passport identity keeps the report cutoff even when the figure describes an earlier close.</summary>
    internal static (DateOnly EffectiveDate, string Calculation) RetainedCalculation(ReportAmountStatementRowDto? row,
        DateOnly asOfDate, LedgerReportPackRequest request)
    {
        if (row is null)
            return (asOfDate, "Ledger trial-balance normal-side balance, rolled up across the account's hierarchy from retained functional postings through the certified cutoff.");

        var opening = row is { Statement: "Cash Bridge", RowKey: "opening-cash" }
            or { Statement: "Trial Balance" or "Partners' Capital", Measure: "Opening" };
        var effectiveDate = opening ? DateOnly.FromDateTime(request.PeriodStart.UtcDateTime) : asOfDate;
        if (row.ComparisonPeriodId is { } periodId)
        {
            if (request.StatementControl?.Comparison is not { } prior || periodId != prior.PeriodId.ToString("D"))
                throw new ReportingGovernanceException("A comparative statement amount lacks its retained close.");
            effectiveDate = opening ? prior.StartDate : prior.EndDate;
        }

        var calculation = row switch
        {
            { Statement: "Agreement Controls", RowKey: "cash-bridge", Measure: "Variance" } =>
                "Opening cash plus operating, investing and financing flows and exchange-rate effects, less ending cash. This control checks the retained ledger only.",
            { Statement: "Cash Bridge", RowKey: "opening-cash" } =>
                "Sum of retained cash account balances at the start of the statement period.",
            { Statement: "Cash Bridge", RowKey: "ending-cash" } =>
                "Sum of retained cash account balances at the end of the statement period.",
            { Statement: "Cash Bridge", RowKey: "exchange-rate-effects" } =>
                "Cash debits less credits on designated revaluation journals. These change the carrying value without a transaction-currency cash flow.",
            { Statement: "Cash Bridge", Measure: "Total" } =>
                "Net cash flows in this category, classified by retained activity or counterpart account type. Supporting journals cover all period cash activity.",
            { Statement: "Cash Bridge" } =>
                "Cash flows grouped by category, description and counterpart account type. Supporting journals cover all period cash activity.",
            _ => $"{row.Statement} ({row.Measure}) reproduced from the retained statement controls and their ledger population."
        };
        return (effectiveDate, calculation);
    }

    private static EvidencePacketDto WithPassport(EvidencePacketDto packet, AmountPassportReferenceDto reference,
        ReportingAuthoritativeSourceCheckpoint source, decimal? value, IReadOnlyList<AmountPassportRecordDto> sources,
        IReadOnlyList<AmountPassportRecordDto> history, bool allContributors, bool staleSupport,
        (DateOnly EffectiveDate, string Calculation)? explanation = null)
    {
        var proof = packet.LedgerAmount!;
        var verified = proof.Status == EvidenceStatusDto.Ready;
        var freshness = new AmountPassportFreshnessDto(staleSupport ? "stale" : verified ? "current" : "blocked",
            packet.GeneratedAt, LedgerEvidencePolicy, staleSupport
                ? "Stale supporting evidence was found on a contributing posting. Report amount proof is blocked."
                : verified
                ? "The certified ledger checkpoint and every contributing source were verified."
                : "The retained population or supporting evidence could not be fully verified.", source.CapturedAtUtc);
        var calculation = explanation?.Calculation;
        var passport = WithControl(Build(reference, packet.Subject.Label, value, Date(explanation?.EffectiveDate ?? source.AsOfDate),
            calculation, value is null ? null :
                "Functional amounts are read from the certified ledger population. Any retained conversion belongs to its original posting.",
            freshness, new("allowed", "read-only", "The retained report revision is inspectable. Changes require a new governed revision."),
            [
                Component("scope", true, "Exact certified tenant, company, organization, fund, book, basis, period and checkpoint."),
                Component("calculation", calculation is not null, calculation ?? "The retained calculation inputs are missing or invalid."),
                Component("freshness", verified, freshness.Detail),
                Component("source", allContributors, allContributors ? "All contributing journal identities are retained." : "Contributing journal records are incomplete."),
                Component("evidence", verified, verified ? "Guarded supporting links are available." : "Complete supporting evidence is unavailable."),
                Component("history", history.Count > 0, history.Count > 0 ? "Accessible revisions were checked." : "Report revision history is unavailable."),
                Component("permissions", true, "Inspection is allowed. The retained revision is read-only.")
            ],
            sources, EvidenceLinks(proof), history, proof.Warnings, !verified), proof);
        return packet with { LedgerAmount = proof with { AmountPassport = passport } };
    }
}
