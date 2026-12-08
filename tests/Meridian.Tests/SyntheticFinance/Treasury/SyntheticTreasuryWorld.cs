using System.Globalization;
using System.Text;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>
/// A replayable treasury world: settled opening cash per currency at named synthetic institutions,
/// fixed-rate holdings described by their contractual terms, and scheduled obligations in their own
/// currencies. It carries inputs only. Expected outcomes come from <see cref="SyntheticTreasuryOracle"/>
/// and actual outcomes from <see cref="SyntheticTreasuryHarness"/>; neither is stored in the world.
/// </summary>
/// <remarks>
/// Every world is synthetic. Identifiers use the reserved <c>ZZSYN</c> prefix, institutions are
/// fictional, and nothing in a world names a credential, a real account or a provider endpoint.
/// </remarks>
public sealed record SyntheticTreasuryWorld(
    string Name,
    int SpecVersion,
    string Origin,
    DateOnly AnalysisStart,
    DateOnly HorizonEnd,
    IReadOnlyList<SyntheticOpeningCash> OpeningCash,
    IReadOnlyList<SyntheticFixedRateHolding> Holdings,
    IReadOnlyList<SyntheticObligation> Obligations)
{
    /// <summary>Bump when the meaning of any world field changes, then re-pin the digests.</summary>
    public const int CurrentSpecVersion = 1;

    public const string Banner = "SYNTHETIC DATA - generated test world, not customer, investor or account information.";

    /// <summary>Canonical text of every input, in a fixed order with invariant formatting.</summary>
    public string CanonicalText()
    {
        var text = new StringBuilder();
        text.Append("world|").Append(Name).Append('|').Append(SpecVersion.ToString(CultureInfo.InvariantCulture))
            .Append('|').Append(Origin).Append('|').Append(Date(AnalysisStart)).Append('|').Append(Date(HorizonEnd)).Append('\n');
        foreach (var cash in OpeningCash.OrderBy(c => c.Currency, StringComparer.Ordinal).ThenBy(c => c.Institution, StringComparer.Ordinal))
            text.Append("cash|").Append(cash.Currency).Append('|').Append(Amount(cash.Amount)).Append('|').Append(cash.Institution)
                .Append('|').Append(Amount(cash.MinimumReserve)).Append('\n');
        foreach (var holding in Holdings.OrderBy(h => h.HoldingId, StringComparer.Ordinal))
        {
            text.Append("holding|").Append(holding.HoldingId).Append('|').Append(holding.SecurityId.ToString("D")).Append('|')
                .Append(holding.Currency).Append('|').Append(Amount(holding.Face)).Append('|').Append(Amount(holding.AnnualCouponRate))
                .Append('|').Append(holding.PaymentMonths.ToString(CultureInfo.InvariantCulture)).Append('|').Append(Date(holding.IssueDate))
                .Append('|').Append(Date(holding.MaturityDate)).Append('\n');
            foreach (var repayment in holding.PrincipalRepayments)
                text.Append("repay|").Append(holding.HoldingId).Append('|').Append(Date(repayment.Date)).Append('|')
                    .Append(Amount(repayment.Amount)).Append('\n');
        }
        foreach (var obligation in Obligations.OrderBy(o => o.ObligationId, StringComparer.Ordinal))
            text.Append("obligation|").Append(obligation.ObligationId).Append('|').Append(Date(obligation.DueDate)).Append('|')
                .Append(obligation.Currency).Append('|').Append(obligation.Amount is { } a ? Amount(a) : "unavailable").Append('|')
                .Append(obligation.Category).Append('\n');
        return text.ToString();
    }

    /// <summary>SHA-256 of <see cref="CanonicalText"/>; equal worlds give equal digests.</summary>
    public string ContentDigest() => Sha256Digest.ComputeUtf8(CanonicalText());

    /// <summary>A human-readable manifest that identifies the world well enough to replay it.</summary>
    public string Manifest() => $"{Banner}\nworld: {Name}\nspec-version: {SpecVersion}\norigin: {Origin}\n"
        + $"content-sha256: {ContentDigest()}\ninputs:\n{CanonicalText()}";

    /// <summary>Every currency the world mentions, in ordinal order.</summary>
    public IReadOnlyList<string> Currencies() => OpeningCash.Select(c => c.Currency)
        .Concat(Holdings.Select(h => h.Currency)).Concat(Obligations.Select(o => o.Currency))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Amount(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
}

/// <summary>Settled cash held at one synthetic institution in one currency on the analysis start date.</summary>
public sealed record SyntheticOpeningCash(string Currency, decimal Amount, string Institution, decimal MinimumReserve = 0m);

/// <summary>A scheduled principal repayment that reduces the outstanding face after that date's coupon.</summary>
public sealed record SyntheticPrincipalRepayment(DateOnly Date, decimal Amount);

/// <summary>
/// A long fixed-rate holding with a 30/360 coupon. <see cref="AnnualCouponRate"/> is a fraction
/// (0.06 is 6%). Face not repaid by <see cref="PrincipalRepayments"/> is repaid at maturity.
/// </summary>
public sealed record SyntheticFixedRateHolding(
    string HoldingId,
    Guid SecurityId,
    string Currency,
    decimal Face,
    decimal AnnualCouponRate,
    int PaymentMonths,
    DateOnly IssueDate,
    DateOnly MaturityDate,
    IReadOnlyList<SyntheticPrincipalRepayment> PrincipalRepayments)
{
    /// <summary>The production contract that <see cref="ContractualCashFlowEngine"/> consumes.</summary>
    public ContractualCashFlowContract ToContract() => new(IssueDate, MaturityDate, Currency,
    [
        new ContractualCashFlowStream(HoldingId, Face, PaymentMonths, DayCountConvention.Thirty360, AnnualCouponRate,
            PrincipalSchedule: PrincipalRepayments.Count == 0
                ? null
                : PrincipalRepayments.Select(r => new StructuredPrincipalScheduleEntry(r.Date, r.Amount)).ToArray())
    ]);
}

/// <summary>A payment the world owes in its own currency. A null amount is an unavailable obligation, not zero.</summary>
public sealed record SyntheticObligation(string ObligationId, DateOnly DueDate, string Currency, decimal? Amount, string Category)
{
    public AlmLiabilityCashFlowDto ToLiabilityFlow() => new(ObligationId, DueDate, Currency, Amount, AlmLiabilityBasis.Contractual, Category);
}

/// <summary>
/// The canonical hand-specified treasury worlds. Each world's expected figures are worked by hand
/// in <c>SyntheticTreasuryWorldTests</c> as well as by <see cref="SyntheticTreasuryOracle"/>.
/// </summary>
public static class SyntheticTreasuryWorlds
{
    public static readonly DateOnly Start = new(2027, 1, 1);

    private const string BankA = "ZZSYN Bank A (synthetic)";
    private const string BankB = "ZZSYN Bank B (synthetic)";
    private const string Custodian = "ZZSYN Custodian (synthetic)";

    public static readonly Guid AmortizingBondId = Guid.Parse("5a5a0000-0000-4000-8000-00000000b001");

    /// <summary>USD 1,000,000 face, 6% semiannual 30/360, USD 100,000 repaid with the first coupon.</summary>
    public static SyntheticFixedRateHolding AmortizingBond => new("ZZSYN-BOND-AMORT-6", AmortizingBondId, "USD", 1_000_000m,
        0.06m, 6, Start, new DateOnly(2028, 1, 1), [new(new DateOnly(2027, 7, 1), 100_000m)]);

    /// <summary>
    /// World B. Opening cash 50,000; coupons 30,000 then 27,000 on the reduced face; principal
    /// 100,000 then 900,000 at maturity. The horizon ends the day before maturity so the closing
    /// figure is the pre-redemption 207,000.
    /// </summary>
    public static SyntheticTreasuryWorld FixedIncomeCashflow => new("world-b-fixed-income-cashflow", SyntheticTreasuryWorld.CurrentSpecVersion,
        "hand-calculated:world-b", Start, new DateOnly(2027, 12, 31),
        [new("USD", 50_000m, Custodian)], [AmortizingBond], []);

    /// <summary>
    /// World D. USD 100,000 and EUR 40,000 of settled cash; USD 30,000 and EUR 55,000 due. USD has
    /// 70,000 left; EUR is 15,000 short. No conversion route exists in the world.
    /// </summary>
    public static SyntheticTreasuryWorld MultiCurrencyFunding => new("world-d-multi-currency-funding", SyntheticTreasuryWorld.CurrentSpecVersion,
        "hand-calculated:world-d", Start, new DateOnly(2027, 3, 31),
        [new("USD", 100_000m, BankA), new("EUR", 40_000m, BankB)], [],
        [
            new("ZZSYN-OBL-USD-1", new DateOnly(2027, 2, 15), "USD", 30_000m, "Synthetic supplier payment"),
            new("ZZSYN-OBL-EUR-1", new DateOnly(2027, 2, 15), "EUR", 55_000m, "Synthetic supplier payment")
        ]);

    /// <summary>
    /// World H. USD 100,000 of shared eligible cash; obligations A 70,000 and B 50,000 fall in the
    /// same month. Each is feasible alone; together they are 20,000 short.
    /// </summary>
    public static SyntheticTreasuryWorld ResourceContention => new("world-h-resource-contention", SyntheticTreasuryWorld.CurrentSpecVersion,
        "hand-calculated:world-h", Start, new DateOnly(2027, 2, 28),
        [new("USD", 100_000m, BankA)], [],
        [
            new("ZZSYN-OBL-A", new DateOnly(2027, 2, 10), "USD", 70_000m, "Synthetic obligation A"),
            new("ZZSYN-OBL-B", new DateOnly(2027, 2, 20), "USD", 50_000m, "Synthetic obligation B")
        ]);

    /// <summary>
    /// Cross-domain world: World B's bond funds USD obligations through the year. After the July
    /// receipts (130,000) cash is 180,000; 170,000 due in September leaves 10,000; 20,000 due in
    /// November leaves −10,000, a 10,000 shortfall until the January coupon and redemption
    /// (27,000 + 900,000) close the horizon at 917,000.
    /// </summary>
    public static SyntheticTreasuryWorld FundedObligations => new("world-bh-funded-obligations", SyntheticTreasuryWorld.CurrentSpecVersion,
        "hand-calculated:world-bh", Start, new DateOnly(2028, 1, 31),
        [new("USD", 50_000m, Custodian)], [AmortizingBond],
        [
            new("ZZSYN-OBL-SEP", new DateOnly(2027, 9, 30), "USD", 170_000m, "Synthetic capital call funding"),
            new("ZZSYN-OBL-NOV", new DateOnly(2027, 11, 15), "USD", 20_000m, "Synthetic expense payment")
        ]);

    public static IReadOnlyList<SyntheticTreasuryWorld> Catalog =>
        [FixedIncomeCashflow, MultiCurrencyFunding, ResourceContention, FundedObligations];
}
