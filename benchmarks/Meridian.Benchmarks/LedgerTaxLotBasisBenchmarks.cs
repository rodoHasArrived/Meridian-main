using BenchmarkDotNet.Attributes;
using Meridian.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// Fixed-income relief after a security-wide factor and one amortization adjustment per lot.
/// The application produces this shape in SecurityMasterCostBasisAdjustmentService. Each lot
/// keeps an exact fractional-cent monetary basis in addition to its per-recorded-unit cost.
/// Setup verifies every adjusted lot, every disposal parcel, and the balanced disposal lines
/// against independently specified arithmetic before either operation is measured.
/// </summary>
[MemoryDiagnoser]
public class LedgerTaxLotBasisBenchmarks
{
    private LedgerTaxLotBasisWorkload _workload = null!;

    [Params(100, 1_000, 10_000)]
    public int LotCount;

    [GlobalSetup]
    public void Setup()
    {
        _workload = LedgerTaxLotBasisWorkload.CreateFixedIncome(LotCount);
        _workload.VerifyFixedIncome();
    }

    [Benchmark]
    public decimal ApplyScopedAdjustments()
        => LedgerTaxLotBasisAdjuster.Apply(_workload.Lots, _workload.Adjustments)[^1].CostBasis!.Value;

    [Benchmark]
    public decimal ProjectFullDisposal()
        => LedgerTaxLotReliefProjector.Project(_workload.ReliefInput).RealizedGainOrLoss;
}

/// <summary>
/// Controls expose indexing overhead where there are no unrelated adjustments to eliminate:
/// unchanged equity lots, and equity lots all receiving the same split and capital return.
/// Together with LedgerTaxLotBasisBenchmarks these define ten benchmark cases, with no I/O,
/// clocks, random identifiers, external accounts, or input construction in the timed methods.
/// </summary>
[MemoryDiagnoser]
public class LedgerTaxLotBasisControlBenchmarks
{
    private LedgerTaxLotBasisWorkload _workload = null!;

    [Params(100, 10_000)]
    public int LotCount;

    [GlobalSetup]
    public void Setup()
    {
        _workload = LedgerTaxLotBasisWorkload.CreateEquity(LotCount);
        _workload.VerifyEquityControls();
    }

    [Benchmark]
    public decimal ApplyNoAdjustments()
        => LedgerTaxLotBasisAdjuster.Apply(_workload.Lots, [])[^1].CostBasis!.Value;

    [Benchmark]
    public decimal ApplyGlobalAdjustments()
        => LedgerTaxLotBasisAdjuster.Apply(_workload.Lots, _workload.Adjustments)[^1].CostBasis!.Value;
}
