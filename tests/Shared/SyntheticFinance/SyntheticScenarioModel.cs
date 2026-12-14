namespace Meridian.Testing.SyntheticFinance;

/// <summary>
/// The price behaviour an instrument is generated with. Every scenario includes losing and
/// flat instruments, so a fixture cannot be tuned to show only favourable results.
/// </summary>
public enum SyntheticRegime
{
    /// <summary>Positive drift.</summary>
    Uptrend,

    /// <summary>Negative drift: a losing holding.</summary>
    Downtrend,

    /// <summary>Close never changes: no price P&amp;L at all.</summary>
    Flat,

    /// <summary>Zero drift with wider daily moves.</summary>
    Volatile,
}

/// <summary>
/// Deliberate inconsistencies a scenario carries. Every fault is recorded with its expected
/// consequence in <see cref="SyntheticScenario.PlannedDiscrepancies"/>; nothing is injected silently.
/// </summary>
/// <param name="ProviderCloseDisagreements">Sessions where the secondary provider's close is materially wrong.</param>
/// <param name="DisagreementBasisPoints">Size of each material disagreement, relative to the reference close.</param>
/// <param name="ProviderRoundingDifferences">Sessions where the secondary close differs by one cent only.</param>
/// <param name="ProviderMissingSessions">Sessions the secondary provider does not report at all.</param>
public sealed record SyntheticFaultPlan(
    int ProviderCloseDisagreements = 0,
    int DisagreementBasisPoints = 150,
    int ProviderRoundingDifferences = 0,
    int ProviderMissingSessions = 0)
{
    public static SyntheticFaultPlan None { get; } = new();
}

/// <summary>
/// Effective generator configuration. Together with <see cref="GeneratorVersion"/> it fully
/// determines the generated scenario: no ambient clock, culture, time zone or global random
/// state is read.
/// </summary>
public sealed record SyntheticScenarioSpec(
    string Name,
    ulong Seed,
    DateOnly StartDate,
    int SessionCount = 60,
    int InstrumentCount = 4,
    int TradeCount = 40,
    decimal OpeningCash = 250_000m,
    decimal CommissionPerFill = 1.00m,
    bool IncludeSplit = true,
    bool IncludeDividend = true,
    SyntheticFaultPlan? Faults = null)
{
    /// <summary>
    /// Changes whenever the same spec would generate different output. A pinned digest is only
    /// comparable across equal generator versions.
    /// </summary>
    public const string GeneratorVersion = "meridian-synthetic-finance/1";

    /// <summary>Every generated symbol starts with this reserved prefix, so it cannot collide with a real listing.</summary>
    public const string ReservedSymbolPrefix = "ZZSYN";

    /// <summary>Every generated scenario is denominated in a single currency.</summary>
    public const string Currency = "USD";

    // Resource limits: keep correctness fixtures small and make an oversized request fail loudly.
    public const int MaxSessions = 2_520;
    public const int MaxInstruments = 200;
    public const int MaxTrades = 20_000;

    public SyntheticFaultPlan EffectiveFaults => Faults ?? SyntheticFaultPlan.None;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new ArgumentException("A scenario needs a name.", nameof(Name));
        if (SessionCount is < 2 or > MaxSessions)
            throw new ArgumentOutOfRangeException(nameof(SessionCount), SessionCount, $"Sessions must be between 2 and {MaxSessions}.");
        if (InstrumentCount is < 1 or > MaxInstruments)
            throw new ArgumentOutOfRangeException(nameof(InstrumentCount), InstrumentCount, $"Instruments must be between 1 and {MaxInstruments}.");
        if (TradeCount is < 0 or > MaxTrades)
            throw new ArgumentOutOfRangeException(nameof(TradeCount), TradeCount, $"Trades must be between 0 and {MaxTrades}.");
        if (OpeningCash <= 0m)
            throw new ArgumentOutOfRangeException(nameof(OpeningCash), OpeningCash, "Opening cash must be positive.");
        if (CommissionPerFill < 0m)
            throw new ArgumentOutOfRangeException(nameof(CommissionPerFill), CommissionPerFill, "Commission cannot be negative.");

        var faults = EffectiveFaults;
        if (faults.ProviderCloseDisagreements < 0 || faults.ProviderRoundingDifferences < 0 || faults.ProviderMissingSessions < 0)
            throw new ArgumentOutOfRangeException(nameof(Faults), "Fault counts cannot be negative.");
        if (faults.DisagreementBasisPoints is < 1 or > 5_000)
            throw new ArgumentOutOfRangeException(nameof(Faults), "A disagreement must be between 1 and 5,000 basis points.");

        var faultSlots = faults.ProviderCloseDisagreements + faults.ProviderRoundingDifferences + faults.ProviderMissingSessions;
        if (faultSlots > SessionCount * InstrumentCount)
            throw new ArgumentOutOfRangeException(nameof(Faults), "The fault plan needs more observations than the scenario has.");
    }
}

/// <summary>A generated instrument. Single currency, share-denominated, multiplier 1.</summary>
public sealed record SyntheticInstrument(
    string Symbol,
    string Currency,
    SyntheticRegime Regime,
    decimal InitialPrice);

/// <summary>
/// One daily OHLCV observation on the raw (unadjusted) price basis, rounded to cents.
/// Satisfies Low ≤ min(Open, Close) ≤ max(Open, Close) ≤ High and Low &gt; 0.
/// </summary>
public sealed record SyntheticBar(
    string Symbol,
    DateOnly Session,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume);

/// <summary>Base type of every portfolio activity, ordered by <see cref="Sequence"/>.</summary>
public abstract record SyntheticActivity(int Sequence, DateOnly Session, string Symbol);

/// <summary>
/// A fill. <paramref name="Quantity"/> is signed: positive buys, negative sells. Fills settle
/// immediately in cash. <paramref name="Commission"/> is a separate cash outflow; how it is
/// classified for accounting is the consumer's policy, not the generator's.
/// </summary>
public sealed record SyntheticTrade(
    int Sequence,
    DateOnly Session,
    string Symbol,
    Guid FillId,
    Guid OrderId,
    long Quantity,
    decimal Price,
    decimal Commission) : SyntheticActivity(Sequence, Session, Symbol);

/// <summary>A forward split effective at the open of <see cref="SyntheticActivity.Session"/>.</summary>
public sealed record SyntheticSplit(
    int Sequence,
    DateOnly Session,
    string Symbol,
    Guid CorporateActionId,
    decimal Factor) : SyntheticActivity(Sequence, Session, Symbol);

/// <summary>
/// A cash dividend paid to holders at the open of <see cref="SyntheticActivity.Session"/>.
/// Assumption: ex-date, record date and pay date coincide; no withholding.
/// </summary>
public sealed record SyntheticCashDividend(
    int Sequence,
    DateOnly Session,
    string Symbol,
    Guid CorporateActionId,
    decimal AmountPerShare) : SyntheticActivity(Sequence, Session, Symbol);

public enum SyntheticDiscrepancyKind
{
    /// <summary>The secondary close differs by more than any reasonable tolerance.</summary>
    MaterialDisagreement,

    /// <summary>The secondary close differs by one cent.</summary>
    RoundingDifference,

    /// <summary>The secondary provider has no observation. Unavailable, never zero.</summary>
    MissingObservation,
}

/// <summary>
/// A planned difference between the reference and secondary provider, with its expected size
/// computed by the generator from the two closes it wrote — not by any production comparer.
/// </summary>
public sealed record SyntheticPlannedDiscrepancy(
    string Symbol,
    DateOnly Session,
    SyntheticDiscrepancyKind Kind,
    decimal ReferenceClose,
    decimal? ObservedClose)
{
    /// <summary>|observed − reference|; null when the observation is missing.</summary>
    public decimal? AbsoluteDifference => ObservedClose is { } observed ? Math.Abs(observed - ReferenceClose) : null;

    /// <summary>Absolute difference over the designated reference close; null when missing.</summary>
    public decimal? RelativeDifference => AbsoluteDifference is { } diff ? diff / ReferenceClose : null;
}
