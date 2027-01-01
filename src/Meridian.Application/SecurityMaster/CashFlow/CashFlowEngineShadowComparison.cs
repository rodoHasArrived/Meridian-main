using Meridian.Contracts.CashFlows;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>How the two cash-flow engines compare for one security (review B1).</summary>
public enum CashFlowShadowOutcome
{
    Match,
    Differs,
    LegacyOnlyBlocked,
    ContractualOnlyBlocked,
    BothBlocked,
    NotFound
}

/// <summary>One payment date on which the engines disagree.</summary>
public sealed record CashFlowShadowDifference(
    DateOnly Date,
    decimal LegacyInterest,
    decimal ContractualInterest,
    decimal LegacyPrincipal,
    decimal ContractualPrincipal);

/// <summary>The comparison of one security.</summary>
public sealed record CashFlowShadowComparison(
    Guid SecurityId,
    CashFlowShadowOutcome Outcome,
    int LegacyPaymentDates,
    int ContractualPaymentDates,
    IReadOnlyList<CashFlowShadowDifference> Differences,
    string? LegacyBlocker,
    IReadOnlyList<string> ContractualBlockers)
{
    /// <summary>Opening face for the calculated bond leg. Difference tests still use the original cash rows.</summary>
    public BondOpeningPrincipal? OpeningPrincipal { get; init; }
}

/// <summary>A diff report across securities.</summary>
public sealed record CashFlowShadowReport(
    DateOnly ValuationDate,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<CashFlowShadowComparison> Securities)
{
    public int Count(CashFlowShadowOutcome outcome) => Securities.Count(security => security.Outcome == outcome);
}

/// <summary>
/// Review B1 (owner decision 2026-11-25: shadow-compare only). Runs the legacy
/// <c>SecurityMasterCashFlowService</c> and the declared <c>ContractualCashFlowEngine</c> preview over the
/// same securities and reports where they disagree, by payment date, without changing which engine any
/// consumer uses. The decision to route undeclared records through the contractual engine rests on this
/// report. Amounts are compared unsigned per date (interest and principal), at a cent tolerance, from the
/// valuation date forward.
/// </summary>
public sealed class CashFlowEngineShadowComparer
{
    private const decimal Tolerance = 0.01m;

    private readonly ISecurityMasterCashFlowService _legacy;
    private readonly IContractualCashFlowPreviewService _contractual;

    private readonly TimeProvider _clock;
    private readonly ISecurityTermsValidTimeReader? _validTime;

    public CashFlowEngineShadowComparer(ISecurityMasterCashFlowService legacy, IContractualCashFlowPreviewService contractual,
        TimeProvider? clock = null, ISecurityTermsValidTimeReader? validTime = null)
    {
        _clock = clock ?? TimeProvider.System;
        _validTime = validTime;
        _legacy = legacy ?? throw new ArgumentNullException(nameof(legacy));
        _contractual = contractual ?? throw new ArgumentNullException(nameof(contractual));
    }

    public async Task<CashFlowShadowReport> CompareAsync(IReadOnlyList<Guid> securityIds, DateOnly valuationDate, CancellationToken ct = default)
    {
        var cutoff = _clock.GetUtcNow();
        var rows = new List<CashFlowShadowComparison>(securityIds.Count);
        foreach (var securityId in securityIds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(await CompareAsync(securityId, valuationDate, cutoff, ct).ConfigureAwait(false));
        }

        return new CashFlowShadowReport(valuationDate, cutoff, rows);
    }

    public Task<CashFlowShadowComparison> CompareAsync(Guid securityId, DateOnly valuationDate, CancellationToken ct = default)
        => CompareAsync(securityId, valuationDate, _clock.GetUtcNow(), ct);

    private async Task<CashFlowShadowComparison> CompareAsync(Guid securityId, DateOnly valuationDate,
        DateTimeOffset cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var opening = new DateTimeOffset(valuationDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        CashFlowShadowComparison Unavailable(string reason) =>
            new(securityId, CashFlowShadowOutcome.BothBlocked, 0, 0, [], reason, [reason]);
        if (_validTime is null)
            return Unavailable("A valid-time reader is required for a historical comparison.");

        var periods = await _validTime.GetTimelineAsync(securityId, cutoff, ct).ConfigureAwait(false);
        var period = SecurityMasterValidTimeQuery.GoverningPeriod(periods, securityId, opening, cutoff);
        var source = await _legacy.GetCashFlowSourceAsync(securityId, ct).ConfigureAwait(false);
        if (period is null)
            return periods.Count == 0 && source is null
                ? new(securityId, CashFlowShadowOutcome.NotFound, 0, 0, [], null, [])
                : Unavailable("No retained terms govern the valuation date at this knowledge cutoff.");
        if (source is null || source.SecurityId != securityId || source.LastUpdatedUtc > cutoff)
            return Unavailable("No eligible source assignment at this knowledge cutoff.");
        var security = SecurityMasterValidTimeQuery.ToDetail(period.Definition);
        SecurityCashFlowCalculationReceipt calculation;
        try
        {
            calculation = await _legacy.EvaluateProjectionAsync(security, source, StructuredCashFlowScenario.Base,
                new BondCalculationContext(opening, KnownAt: cutoff, SecurityVersion: period.StreamVersion), ct).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return Unavailable("A read-only historical calculation is unavailable.");
        }

        var legacy = calculation.Projection;
        BondOpeningPrincipal? principal = null;
        var legacyBlocker = legacy.Blocker?.Reason ?? legacy.BlockedReason;
        if (legacyBlocker is null)
        {
            if (calculation.Security.SecurityId != securityId || calculation.Security.Version != period.StreamVersion
                || calculation.Source.SecurityId != securityId || calculation.Scenario != StructuredCashFlowScenario.Base
                || calculation.Context.KnownAt != cutoff || calculation.Context.AsOf != opening
                || calculation.Projection.SecurityId != securityId || calculation.Projection.AsOf != opening)
                legacyBlocker = "The calculated projection does not match the requested security and valuation date.";
            else if (string.Equals(calculation.Security.AssetClass, SecurityAssetClassNames.Bond, StringComparison.OrdinalIgnoreCase)
                && calculation.Projection is { TermsUsed: { HasLegs: false } terms, StripKind: null })
            {
                legacyBlocker = BondPrincipalEvidence.MissingInput(calculation.Security, terms, valuationDate);
                if (legacyBlocker is null)
                {
                    var openingFace = BondPrincipalEvidence.Describe(calculation.Security, terms, valuationDate, calculation.FactorObservations);
                    if (calculation.ModelVersion == SecurityMasterCashFlowService.ReconciledPrincipalContextCalculationVersion)
                    {
                        // V12 rounds the exact balance after applying completed installments.
                        openingFace = openingFace with { ScheduleOpening = decimal.Round(openingFace.OutstandingFace, 4, MidpointRounding.AwayFromZero) };
                    }
                    // Only legacy declared schedules preferred an older scheduled point to
                    // a newer dated scalar. From V11 the walk uses the quote's precedence.
                    if (legacy.ScheduleEvidence is not null
                        && calculation.ModelVersion is not (SecurityMasterCashFlowService.DeclaredFactorContextCalculationVersion
                            or SecurityMasterCashFlowService.ReconciledPrincipalContextCalculationVersion)
                        && SecurityPrincipalBalance.OpeningOutstanding(calculation.Security, terms, valuationDate) != openingFace.ScheduleOpening)
                        legacyBlocker = "The declared schedule and effective dated principal disagree at the opening.";
                    else
                        principal = openingFace;
                }
            }
        }

        // Opening principal belongs to one governing period. Forecasts crossing amendments
        // require a period-aware schedule on both sides, as with historical DCF.
        if (periods.Count > 1)
            return Unavailable(legacyBlocker ?? "The retained timeline spans multiple terms periods. A single revision cannot prove the forecast.")
                with
            { OpeningPrincipal = principal };

        var contractual = await _contractual.PreviewSecurityAsync(
            securityId, new ContractualCashFlowRequest(valuationDate, cutoff), ct).ConfigureAwait(false);
        var legacyBlocked = legacyBlocker is not null;
        var contractualBlockers = contractual is null
            ? ["No contractual preview."]
            : contractual.Blockers.Select(static blocker => $"{blocker.Code}: {blocker.Message}").ToArray();
        var contractualBlocked = contractualBlockers.Length > 0;

        var legacyByDate = legacyBlocked ? new Dictionary<DateOnly, (decimal Interest, decimal Principal)>()
            : legacy.Schedule
                .Where(entry => DateOnly.FromDateTime(entry.PeriodDate.UtcDateTime) >= valuationDate)
                .GroupBy(static entry => DateOnly.FromDateTime(entry.PeriodDate.UtcDateTime))
                .ToDictionary(static group => group.Key, static group => (
                    Interest: Math.Abs(group.Sum(static entry => entry.InterestAmount)),
                    Principal: Math.Abs(group.Sum(static entry => entry.PrincipalAmount))));
        var contractualByDate = contractualBlocked ? new Dictionary<DateOnly, (decimal Interest, decimal Principal)>()
            : contractual!.Events
                .Where(@event => @event.Date >= valuationDate)
                .GroupBy(static @event => @event.Date)
                .ToDictionary(static group => group.Key, static group => (
                    Interest: Math.Abs(group.Sum(static e => Signed(e, e.CashInterest))),
                    Principal: Math.Abs(group.Sum(static e => Signed(e, e.ScheduledPrincipal + e.RedeemedPrincipal + e.ForecastPrepayment)))));

        var outcome = (legacyBlocked, contractualBlocked) switch
        {
            (true, true) => CashFlowShadowOutcome.BothBlocked,
            (true, false) => CashFlowShadowOutcome.LegacyOnlyBlocked,
            (false, true) => CashFlowShadowOutcome.ContractualOnlyBlocked,
            _ => CashFlowShadowOutcome.Match
        };

        var differences = new List<CashFlowShadowDifference>();
        if (outcome == CashFlowShadowOutcome.Match)
        {
            foreach (var date in legacyByDate.Keys.Union(contractualByDate.Keys).Order())
            {
                var l = legacyByDate.GetValueOrDefault(date);
                var c = contractualByDate.GetValueOrDefault(date);
                if (Math.Abs(l.Interest - c.Interest) > Tolerance || Math.Abs(l.Principal - c.Principal) > Tolerance)
                    differences.Add(new CashFlowShadowDifference(date, l.Interest, c.Interest, l.Principal, c.Principal));
            }

            if (differences.Count > 0)
                outcome = CashFlowShadowOutcome.Differs;
        }

        return new(securityId, outcome, legacyByDate.Count, contractualByDate.Count, differences,
            legacyBlocked ? legacyBlocker : null, contractualBlockers)
        { OpeningPrincipal = principal };
    }

    private static decimal Signed(ContractualCashFlowEvent @event, decimal amount)
        => @event.Direction == CashFlowLegDirection.Pay ? -amount : amount;
}
