using System.Globalization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;

namespace Meridian.Benchmarks;

/// <summary>Deterministic, independently checked USD lot economics for basis-adjustment measurements.</summary>
internal sealed class LedgerTaxLotBasisWorkload
{
    private const string FinancialAccount = "synthetic-basis-account-usd";
    private static readonly Guid SecurityId = new("10000000-0000-0000-0000-000000000001");
    private static readonly DateOnly AcquisitionDate = new(2025, 1, 1);
    private static readonly DateOnly SaleDate = new(2026, 3, 1);

    private LedgerTaxLotBasisWorkload(LedgerTaxLot[] lots, LedgerTaxLotBasisAdjustment[] adjustments,
        decimal quantitySold, decimal salePrice)
    {
        Lots = lots;
        Adjustments = adjustments;
        ReliefInput = new LedgerTaxLotReliefInput(
            new LedgerAccount("Benchmark Securities", LedgerAccountType.Asset, "SYNTHETIC", FinancialAccount, SecurityId),
            SaleDate, quantitySold, salePrice, LedgerTaxLotReliefMethod.Fifo, lots,
            basisAdjustments: adjustments);
    }

    public IReadOnlyList<LedgerTaxLot> Lots { get; }
    public IReadOnlyList<LedgerTaxLotBasisAdjustment> Adjustments { get; }
    public LedgerTaxLotReliefInput ReliefInput { get; }

    public static LedgerTaxLotBasisWorkload CreateFixedIncome(int lotCount)
    {
        Require(lotCount > 0 && lotCount % 10 == 0, "The fixture needs a positive multiple of ten lots.");
        var lots = new LedgerTaxLot[lotCount];
        var adjustments = new LedgerTaxLotBasisAdjustment[lotCount + 1];
        for (var index = 0; index < lotCount; index++)
        {
            var ordinal = index % 10;
            lots[index] = new LedgerTaxLot(LotId(index), AcquisitionDate, 10m, 105m + ordinal,
                SecurityId, costBasis: 1_050.0025m + 10m * ordinal)
            {
                UnitKind = SecurityLotUnitKind.FaceValue,
                Multiplier = 100m
            };
            // Reverse input order and vary identifier case. Sorting and scope lookup must not
            // depend on aligned input arrays or case-sensitive identifiers.
            adjustments[lotCount - index - 1] = new LedgerTaxLotBasisAdjustment(
                LedgerTaxLotBasisAdjustmentKind.Amortization, -2m, new(2026, 2, 15),
                SecurityId, LotId(index).ToLowerInvariant(), "synthetic-amortization");
        }
        adjustments[^1] = new LedgerTaxLotBasisAdjustment(
            LedgerTaxLotBasisAdjustmentKind.Factor, 0.8m, new(2026, 2, 1),
            SecurityId, Reference: "synthetic-factor");
        return new LedgerTaxLotBasisWorkload(lots, adjustments, 8m * lotCount, 120m);
    }

    public static LedgerTaxLotBasisWorkload CreateEquity(int lotCount)
    {
        Require(lotCount > 0 && lotCount % 10 == 0, "The fixture needs a positive multiple of ten lots.");
        var lots = new LedgerTaxLot[lotCount];
        for (var index = 0; index < lotCount; index++)
        {
            var ordinal = index % 10;
            lots[index] = new LedgerTaxLot(LotId(index), AcquisitionDate, 10m, 100m + ordinal,
                SecurityId, costBasis: 1_000.0025m + 10m * ordinal)
            {
                UnitKind = SecurityLotUnitKind.Shares,
                Multiplier = 1m
            };
        }
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.ReturnOfCapital, 0.25m, new(2026, 2, 15),
                Reference: "synthetic-capital-return"),
            new(LedgerTaxLotBasisAdjustmentKind.Split, 2m, new(2026, 2, 1),
                Reference: "synthetic-split")
        ];
        return new LedgerTaxLotBasisWorkload(lots, adjustments, 20m * lotCount, 60m);
    }

    public void VerifyFixedIncome()
    {
        // For k = index mod 10, retained basis (1050.0025 + 10k) pays down to
        // 840.002 + 8k. Eight remaining units amortize USD2 each, leaving 824.002 + 8k.
        // A complete lot sells for 8 * USD120 = USD960. With ten evenly populated costs,
        // the mean basis is USD860.002 and mean realized gain is USD99.998 per lot.
        VerifyAdjustedFixedIncomeLots(LedgerTaxLotBasisAdjuster.Apply(Lots, Adjustments));
        var projection = LedgerTaxLotReliefProjector.Project(ReliefInput);
        VerifyAdjustedFixedIncomeLots(projection.EffectiveLots);
        Require(projection.Selections.Count == Lots.Count, "Every lot must be fully relieved.");
        Require(projection.AppliedAdjustments.SequenceEqual(Adjustments), "Adjustment evidence must retain its original order.");
        for (var index = 0; index < Lots.Count; index++)
        {
            var selection = projection.Selections[index];
            var basis = 824.002m + 8m * (index % 10);
            Require(selection.Lot == projection.EffectiveLots[index]
                && selection.QuantityRelieved == 8m && selection.CostBasis == basis
                && selection.UnitCost == basis / 8m && selection.Proceeds == 960m
                && selection.RealizedGainOrLoss == 960m - basis
                && selection.TaxCharacter == TaxCharacter.LongTerm
                && selection.HoldingPeriodDays == 424 && !selection.HoldingPeriodExtendedByWashSale,
                $"Disposal parcel {index} differs from the independent financial expectation.");
        }

        var proceeds = 960m * Lots.Count;
        var costBasis = 860.002m * Lots.Count;
        var gain = 99.998m * Lots.Count;
        Require(projection.Proceeds == proceeds && projection.CostBasis == costBasis
            && projection.RealizedGainOrLoss == gain && projection.RecognizedGainOrLoss == gain
            && projection.DisallowedWashSaleLoss == 0m && projection.WashSale is null
            && projection.Selections.Sum(static item => item.QuantityRelieved) == 8m * Lots.Count
            && projection.Selections.Sum(static item => item.CostBasis) == costBasis
            && projection.Selections.Sum(static item => item.Proceeds) == proceeds
            && projection.Selections.Sum(static item => item.RealizedGainOrLoss) == gain,
            "Disposal totals do not reconcile to all complete lots.");
        Require(projection.Lines.Count == 3 && projection.IsBalanced
            && projection.TotalDebits == proceeds && projection.TotalCredits == proceeds,
            "The USD disposal must have three balanced journal legs.");
        Require(projection.Lines[0] == (new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: FinancialAccount), proceeds, 0m)
            && projection.Lines[1] == (ReliefInput.Account, 0m, costBasis)
            && projection.Lines[2] == (new LedgerAccount("Realized Gain", LedgerAccountType.Revenue, FinancialAccountId: FinancialAccount), 0m, gain),
            "Disposal journal identity, account scope, or monetary attribution differs.");
        VerifyOriginalLots(fixedIncome: true);
    }

    public void VerifyEquityControls()
    {
        var unchanged = LedgerTaxLotBasisAdjuster.Apply(Lots, []);
        Require(ReferenceEquals(unchanged, Lots), "The no-adjustment fast path must preserve the original collection.");
        var adjusted = LedgerTaxLotBasisAdjuster.Apply(Lots, Adjustments);
        Require(adjusted.Count == Lots.Count, "Global equity adjustments must preserve the lot population.");
        for (var index = 0; index < Lots.Count; index++)
        {
            // A 2:1 split preserves the original USD1000.0025 + 10k basis. Twenty
            // shares then return USD0.25 each, leaving USD995.0025 + 10k.
            var lot = adjusted[index];
            Require(lot.LotId == LotId(index) && lot.AcquiredDate == AcquisitionDate
                && lot.SecurityId == SecurityId && lot.HoldingPeriodStartDate is null
                && lot.Quantity == 20m && lot.UnitCost == 49.75m + (index % 10) / 2m
                && lot.CostBasis == 995.0025m + 10m * (index % 10)
                && lot.UnitKind == SecurityLotUnitKind.Shares && lot.Multiplier == 1m,
                $"Equity control lot {index} differs from the split and capital-return expectation.");
        }
        Require(adjusted.Sum(static lot => lot.Quantity) == 20m * Lots.Count
            && adjusted.Sum(static lot => lot.CostBasis!.Value) == 1_040.0025m * Lots.Count,
            "Global equity control totals do not reconcile.");
        VerifyOriginalLots(fixedIncome: false);
    }

    private void VerifyAdjustedFixedIncomeLots(IReadOnlyList<LedgerTaxLot> lots)
    {
        Require(lots.Count == Lots.Count, "Basis adjustments must preserve the complete lot population.");
        for (var index = 0; index < lots.Count; index++)
        {
            var lot = lots[index];
            Require(lot.LotId == LotId(index) && lot.AcquiredDate == AcquisitionDate
                && lot.SecurityId == SecurityId && lot.HoldingPeriodStartDate is null
                && lot.Quantity == 8m && lot.UnitCost == 103m + index % 10
                && lot.CostBasis == 824.002m + 8m * (index % 10)
                && lot.UnitKind == SecurityLotUnitKind.FaceValue && lot.Multiplier == 100m,
                $"Fixed-income lot {index} differs from the factor and amortization expectation.");
        }
    }

    private void VerifyOriginalLots(bool fixedIncome)
    {
        for (var index = 0; index < Lots.Count; index++)
        {
            var lot = Lots[index];
            var unitCost = (fixedIncome ? 105m : 100m) + index % 10;
            Require(lot.LotId == LotId(index) && lot.AcquiredDate == AcquisitionDate
                && lot.SecurityId == SecurityId && lot.HoldingPeriodStartDate is null
                && lot.Quantity == 10m && lot.UnitCost == unitCost && lot.CostBasis == unitCost * 10m + 0.0025m
                && lot.UnitKind == (fixedIncome ? SecurityLotUnitKind.FaceValue : SecurityLotUnitKind.Shares)
                && lot.Multiplier == (fixedIncome ? 100m : 1m),
                $"Input lot {index} changed during adjustment or relief.");
        }
    }

    private static string LotId(int index) => string.Create(CultureInfo.InvariantCulture, $"LOT-{index:D6}");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
