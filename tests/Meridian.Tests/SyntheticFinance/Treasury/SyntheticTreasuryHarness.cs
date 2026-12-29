using System.Globalization;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Instruments.FixedIncome;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>What the production services produced for one world.</summary>
public sealed record SyntheticTreasuryActual(
    IReadOnlyList<SyntheticExpectedReceipt> Receipts,
    IReadOnlyList<CashFlowCalculationBlocker> CashFlowBlockers,
    AssetLiabilityAnalysisResult? Analysis,
    TreasuryCashBasisResult CashBasis,
    IReadOnlyList<string> Refusals)
{
    /// <summary>A production control refused the inputs outright.</summary>
    public bool WasRefused => Refusals.Count > 0;
}

/// <summary>
/// Runs a <see cref="SyntheticTreasuryWorld"/> through three production services, in-process and
/// with no I/O: <see cref="ContractualCashFlowEngine"/> projects each holding's coupons and
/// principal, <see cref="AssetLiabilityEngine"/> ladders native-currency liquidity against the
/// obligations, and <see cref="TreasuryCashBasis"/> groups the opening cash observations by currency.
/// </summary>
/// <remarks>
/// The one test-owned step is the bridge from projected cash-flow events to ALM asset receipts. In
/// production <c>AssetLiabilityAnalysisService</c> takes receipts from the bond workflow model;
/// this harness takes them from the contractual engine with the same interest/principal split, so
/// the ladder sees the receipts the contract defines. Fault injection changes only these test
/// inputs or this bridge, never a production path.
/// </remarks>
public static class SyntheticTreasuryHarness
{
    private static readonly DateTimeOffset KnownAt = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly AccountCashForecastScopeDto Scope = new("zzsyn-tenant", "zzsyn-company",
        "5a5a0000-0000-4000-8000-0000000000a1", "5a5a0000-0000-4000-8000-0000000000b1", "USD");

    public static SyntheticTreasuryActual Run(SyntheticTreasuryWorld world, SyntheticTreasuryFault? fault = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var faulted = fault is null ? world : SyntheticTreasuryFaults.Apply(world, fault.Value);
        var refusals = new List<string>();
        var blockers = new List<CashFlowCalculationBlocker>();
        var receipts = new List<SyntheticExpectedReceipt>();
        var assets = new List<AlmAssetPositionDto>();
        var dropFirstCoupon = fault == SyntheticTreasuryFault.DroppedFirstCouponReceipt;

        foreach (var holding in faulted.Holdings.OrderBy(h => h.HoldingId, StringComparer.Ordinal))
        {
            ContractualCashFlowResult projection;
            try
            {
                projection = ContractualCashFlowEngine.Calculate(holding.ToContract(),
                    new ContractualCashFlowRequest(holding.IssueDate, KnownAt));
            }
            catch (ArgumentException ex)
            {
                refusals.Add($"cash-flow engine refused {holding.HoldingId}: {ex.Message}");
                continue;
            }
            blockers.AddRange(projection.Blockers);
            var rows = projection.Events
                .GroupBy(e => e.Date)
                .OrderBy(g => g.Key)
                .Select(g => new SyntheticExpectedReceipt(holding.HoldingId, g.Key, g.Sum(e => e.CashInterest),
                    g.Sum(e => e.ScheduledPrincipal + e.ForecastPrepayment + e.RedeemedPrincipal)))
                .ToList();
            if (dropFirstCoupon && rows.Count > 0 && rows[0].Interest != 0m)
            {
                rows[0] = rows[0] with { Interest = 0m };
                dropFirstCoupon = false;
            }
            receipts.AddRange(rows);
            assets.Add(new AlmAssetPositionDto(holding.SecurityId, holding.Currency, holding.Face, null, null, [],
                rows.Select(r => new AlmAssetCashFlowDto(holding.SecurityId, r.Date, holding.Currency, r.Interest, r.Principal, false)).ToArray(),
                HasEmbeddedOptionality: false, IsCurveDiscounted: false, Issues: []));
        }

        var profile = new AlmLiabilityProfileDto("zzsyn-" + faulted.Name, "Synthetic obligations of " + faulted.Name,
            faulted.SpecVersion.ToString(CultureInfo.InvariantCulture), "synthetic treasury world", [],
            faulted.Obligations.Select(o => o.ToLiabilityFlow()).ToArray());
        AssetLiabilityAnalysisResult? analysis = null;
        var profileErrors = faulted.Obligations.Count == 0 ? [] : AssetLiabilityEngine.ValidateProfile(profile);
        if (profileErrors.Count > 0)
            refusals.AddRange(profileErrors.Select(e => "liability profile refused: " + e));
        else if (refusals.Count == 0)
            analysis = AssetLiabilityEngine.Build(new AlmEngineInputs("zzsyn-run-" + faulted.Name, Scope,
                new BondCalculationContext(KnownAt, faulted.AnalysisStart, KnownAt), faulted.AnalysisStart, faulted.HorizonEnd,
                null, null, profile, null, assets,
                faulted.OpeningCash.Select(c => new AlmOpeningLiquidityDto(c.Currency, c.Amount, c.Institution, c.MinimumReserve)).ToArray(),
                AlmBucketFrequency.Monthly, 100m, [], 10m, [], KnownAt));

        var cashBasis = TreasuryCashBasis.Build(faulted.OpeningCash.Select((c, i) => Observation(c, i, faulted.AnalysisStart)).ToArray(),
            faulted.OpeningCash.FirstOrDefault()?.Currency);
        return new(receipts, blockers, analysis, cashBasis, refusals);
    }

    /// <summary>
    /// Every difference between the expected and actual outcome, as readable lines. An empty list
    /// means the production services agree with the independent expectation.
    /// </summary>
    public static IReadOnlyList<string> Differences(SyntheticTreasuryExpectation expected, SyntheticTreasuryActual actual)
    {
        var differences = new List<string>();
        if (actual.WasRefused)
        {
            differences.AddRange(actual.Refusals.Select(r => "refused: " + r));
            return differences;
        }
        differences.AddRange(actual.CashFlowBlockers.Select(b => $"cash-flow blocker {b.Code} on {b.StreamId}"));

        var expectedReceipts = expected.Receipts.ToDictionary(r => (r.HoldingId, r.Date));
        var actualReceipts = actual.Receipts.ToDictionary(r => (r.HoldingId, r.Date));
        foreach (var key in expectedReceipts.Keys.Union(actualReceipts.Keys).OrderBy(k => k.HoldingId, StringComparer.Ordinal).ThenBy(k => k.Date))
        {
            var e = expectedReceipts.GetValueOrDefault(key);
            var a = actualReceipts.GetValueOrDefault(key);
            if (e?.Interest != a?.Interest)
                differences.Add($"{key.HoldingId} {Day(key.Date)} interest: expected {e?.Interest} actual {a?.Interest}");
            if (e?.Principal != a?.Principal)
                differences.Add($"{key.HoldingId} {Day(key.Date)} principal: expected {e?.Principal} actual {a?.Principal}");
        }

        if (actual.Analysis is null)
        {
            if (expected.Liquidity.Count > 0)
                differences.Add("no liquidity analysis was produced");
            return differences;
        }
        foreach (var liquidity in expected.Liquidity)
        {
            var ladder = actual.Analysis.Ladders.SingleOrDefault(l => l.Currency == liquidity.Currency);
            if (ladder is null)
            {
                differences.Add($"{liquidity.Currency}: no ladder");
                continue;
            }
            Compare(differences, liquidity.Currency, "opening", liquidity.Opening, ladder.OpeningLiquidity);
            Compare(differences, liquidity.Currency, "closing", liquidity.Closing, ladder.ClosingLiquidity);
            Compare(differences, liquidity.Currency, "largest shortfall", liquidity.LargestShortfall, ladder.LargestShortfall);
            if (liquidity.FirstShortfallBucketEnd != ladder.FirstShortfallBucketEnd)
                differences.Add($"{liquidity.Currency} first shortfall: expected {Day(liquidity.FirstShortfallBucketEnd)} actual {Day(ladder.FirstShortfallBucketEnd)}");
            if (liquidity.IsComplete != ladder.IsComplete)
                differences.Add($"{liquidity.Currency} completeness: expected {liquidity.IsComplete} actual {ladder.IsComplete}");
            if (liquidity.Buckets.Count != ladder.Buckets.Count)
            {
                differences.Add($"{liquidity.Currency} buckets: expected {liquidity.Buckets.Count} actual {ladder.Buckets.Count}");
                continue;
            }
            for (var i = 0; i < liquidity.Buckets.Count; i++)
            {
                var e = liquidity.Buckets[i];
                var a = ladder.Buckets[i];
                var label = $"{liquidity.Currency} bucket {e.End.ToString("yyyy-MM", CultureInfo.InvariantCulture)}";
                if (e.Start != a.Start || e.End != a.End)
                    differences.Add($"{label} bounds: expected {Day(e.Start)}..{Day(e.End)} actual {Day(a.Start)}..{Day(a.End)}");
                Compare(differences, label, "receipts", e.Receipts, a.AssetContractualReceipts + a.AssetForecastReceipts);
                Compare(differences, label, "payments", e.KnownPayments, a.KnownLiabilityPayments);
                Compare(differences, label, "closing", e.Closing, a.ClosingLiquidity);
                if (e.BelowMinimum != a.BelowMinimum)
                    differences.Add($"{label} below minimum: expected {e.BelowMinimum} actual {a.BelowMinimum}");
            }
        }
        foreach (var extra in actual.Analysis.Ladders.Where(l => expected.Liquidity.All(e => e.Currency != l.Currency)))
            differences.Add($"{extra.Currency}: unexpected ladder");
        return differences;
    }

    /// <summary>
    /// Findings production raised on its own: engine blockers, refusals, incomplete ladders and
    /// ladder issues. These are the production controls a fault can trip.
    /// </summary>
    public static IReadOnlyList<string> ProductionFindings(SyntheticTreasuryActual actual)
    {
        var findings = new List<string>(actual.Refusals);
        findings.AddRange(actual.CashFlowBlockers.Select(b => $"blocker {b.Code}"));
        if (actual.Analysis is not null)
            foreach (var ladder in actual.Analysis.Ladders)
            {
                if (!ladder.IsComplete)
                    findings.Add($"{ladder.Currency} ladder incomplete");
                findings.AddRange(ladder.Issues.Select(i => $"{ladder.Currency}: {i}"));
            }
        return findings;
    }

    private static string Day(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "none";

    private static void Compare(List<string> differences, string scope, string measure, decimal? expected, decimal? actual)
    {
        if (expected != actual)
            differences.Add($"{scope} {measure}: expected {expected?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"} actual {actual?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}");
    }

    private static FundAccountSummary Observation(SyntheticOpeningCash cash, int index, DateOnly observed) => new(
        AccountId: new Guid(0x5a5a0000, 0, 0x4000, 0x80, 0, 0, 0, 0, 0, 0, (byte)(index + 1)),
        AccountType: AccountTypeDto.Bank,
        AccountCode: $"ZZSYN-CASH-{index + 1}",
        DisplayName: $"Synthetic {cash.Currency} cash at {cash.Institution}",
        BaseCurrency: cash.Currency,
        Institution: cash.Institution,
        IsActive: true,
        CashBalance: cash.Amount,
        SecuritiesMarketValue: 0m,
        NetAssetValue: cash.Amount,
        LastSnapshotDate: observed,
        ReconciliationRuns: 0,
        OpenBreaks: 0,
        PortfolioId: null,
        LedgerReference: null,
        BankName: cash.Institution,
        AccountNumberMasked: "ZZSYN****",
        ReportedPendingSettlement: 0m);
}
