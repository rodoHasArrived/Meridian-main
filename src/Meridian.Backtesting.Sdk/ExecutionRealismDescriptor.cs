using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Meridian.Backtesting.Sdk;

/// <summary>
/// The complete set of execution-realism settings that determine what numbers a backtest
/// produces, captured as a single comparable value.
/// </summary>
/// <remarks>
/// <para>
/// This type exists because strategy-run identity was previously computed from strategy identity,
/// dataset, engine, and parameters alone. Two runs that differed only in fill timing or cost model
/// — and therefore produced materially different P&amp;L — carried the same input hash and were
/// treated as the same experiment by run diffing, sweep lineage, and promotion evidence. Folding
/// these settings into the hash closes that hole.
/// </para>
/// <para>
/// <see cref="ToCanonicalString"/> is the serialization used for hashing. Numeric formatting is
/// deliberately normalized so that values which are equal as numbers never hash differently
/// because of decimal scale.
/// </para>
/// </remarks>
public sealed record ExecutionRealismDescriptor(
    ExecutionModel DefaultExecutionModel,
    FillTiming FillTiming,
    FillConservatism FillConservatism,
    DelistingPolicy DelistingPolicy,
    decimal DelistingHaircutPercent,
    int DelistingGraceDays,
    BacktestCommissionKind CommissionKind,
    decimal CommissionRate,
    decimal CommissionMinimum,
    decimal CommissionMaximum,
    decimal SlippageBasisPoints,
    decimal MaxParticipationRate,
    decimal MarketImpactCoefficient,
    decimal OrderBookQueueAheadFraction,
    bool AdjustForCorporateActions,
    double RiskFreeRate,
    double AnnualMarginRate = 0.0,
    double AnnualShortRebateRate = 0.0,
    string? AccountFinancingCanonical = null,
    string? RiskFreeRateSeriesCanonical = null,
    string? DefaultBrokerageAccountId = null,
    bool PopulateAssetEventsFromSecurityMaster = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CorporateActionRecordedThroughUtc { get; init; }

    /// <summary>Absent/default mode preserves canonical fingerprints created before canonical settlement was added.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BacktestCorporateActionMode CorporateActionMode { get; init; } = BacktestCorporateActionMode.Legacy;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorporateActionSnapshotHash { get; init; }

    /// <summary>Absent for the legacy independent order-book model.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrderBookReplayPolicy? OrderBookReplay { get; init; }

    /// <summary>Only present for classified passive queue experiments.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PassiveQueuePolicy? PassiveQueue { get; init; }

    /// <summary>Resolved replay bar distribution for a completed run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceMixHash { get; init; }

    /// <summary>Only present when replay retained its security and tick inputs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecurityInputsHash { get; init; }

    /// <summary>Null preserves the canonical fingerprint of descriptors retained before this option existed.</summary>
    public bool? ApplyStoredCorporateActions { get; init; }

    /// <summary>Broker fee schedule id for <see cref="BacktestCommissionKind.BrokerSchedule"/> runs; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommissionScheduleId { get; init; }

    /// <summary>Pinned broker fee schedule version; a rate-table change produces a different fingerprint.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommissionScheduleVersion { get; init; }

    /// <summary>
    /// First date of the warm-up replay the strategy saw before the window; null when it started
    /// cold. Warm-up history changes the signals, so it is part of the fingerprint when present.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? WarmupFrom { get; init; }

    /// <summary>
    /// Sorted, comma-separated symbols liquidated on data end whatever the delisting policy
    /// (<see cref="BacktestRequest.DelistedSymbols"/>); null when none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DelistedSymbolsCanonical { get; init; }

    /// <summary>Seed of the strategy's random generator when the request set one; null for the default seed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RandomSeed { get; init; }

    /// <summary><see cref="BacktestRequest.DataReceivedThroughUtc"/> when the request set one; null when it read everything stored.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DataReceivedThroughUtc { get; init; }

    /// <summary>
    /// <see cref="BacktestRequest.SlippageVolatilityMultiplier"/> when it is not the default; null for
    /// the default, which every descriptor retained before the setting existed used.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SlippageVolatilityMultiplier { get; init; }

    /// <summary>
    /// Normalized <see cref="BacktestRequest.BenchmarkSymbol"/>. The benchmark changes the run's
    /// benchmark-relative metrics, so two runs that differ only in benchmark are different
    /// experiments. Null (no benchmark) keeps the canonical form of earlier descriptors.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BenchmarkSymbol { get; init; }

    /// <summary>
    /// Field-order-stable canonical form used for hashing and for human-readable disclosure.
    /// Each field is emitted with its name so that adding a field in a future revision cannot
    /// silently alias an existing one.
    /// </summary>
    public string ToCanonicalString()
    {
        var builder = new StringBuilder();
        Append(builder, nameof(DefaultExecutionModel), DefaultExecutionModel.ToString());
        Append(builder, nameof(FillTiming), FillTiming.ToString());
        Append(builder, nameof(FillConservatism), FillConservatism.ToString());
        Append(builder, nameof(DelistingPolicy), DelistingPolicy.ToString());
        Append(builder, nameof(DelistingHaircutPercent), Canonical(DelistingHaircutPercent));
        Append(builder, nameof(DelistingGraceDays), DelistingGraceDays.ToString(CultureInfo.InvariantCulture));
        // Emitted only when present so descriptors retained before the option existed keep their form.
        if (DelistedSymbolsCanonical is not null)
            Append(builder, "DelistedSymbols", DelistedSymbolsCanonical);
        Append(builder, nameof(CommissionKind), CommissionKind.ToString());
        Append(builder, nameof(CommissionRate), Canonical(CommissionRate));
        Append(builder, nameof(CommissionMinimum), Canonical(CommissionMinimum));
        Append(builder, nameof(CommissionMaximum), Canonical(CommissionMaximum));
        // Emitted only when present so descriptors retained before broker schedules existed keep
        // their original canonical form. The version is part of identity: the same schedule id with
        // a different rate table is a different experiment.
        if (CommissionScheduleId is not null)
            Append(builder, nameof(CommissionScheduleId), CommissionScheduleId);
        if (CommissionScheduleVersion is not null)
            Append(builder, nameof(CommissionScheduleVersion), CommissionScheduleVersion);
        Append(builder, nameof(SlippageBasisPoints), Canonical(SlippageBasisPoints));
        // Emitted only when it is not the default, so earlier fingerprints are unchanged.
        if (SlippageVolatilityMultiplier is { } multiplier && multiplier != BacktestDefaults.SlippageVolatilityMultiplier)
            Append(builder, nameof(SlippageVolatilityMultiplier), Canonical(multiplier));
        Append(builder, nameof(MaxParticipationRate), Canonical(MaxParticipationRate));
        // Emitted only when present so descriptors retained before warm-up existed keep their form.
        if (WarmupFrom is { } warmup)
            Append(builder, nameof(WarmupFrom), warmup.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (RandomSeed is { } seed)
            Append(builder, nameof(RandomSeed), seed.ToString(CultureInfo.InvariantCulture));
        if (DataReceivedThroughUtc is { } received)
            Append(builder, nameof(DataReceivedThroughUtc), received.UtcTicks.ToString(CultureInfo.InvariantCulture));
        Append(builder, nameof(MarketImpactCoefficient), Canonical(MarketImpactCoefficient));
        Append(builder, nameof(OrderBookQueueAheadFraction), Canonical(OrderBookQueueAheadFraction));
        if (OrderBookReplay is { } book)
        {
            Append(builder, nameof(OrderBookReplay), "shared-depth-v1");
            Append(builder, "BookLatencyTicks", book.MinimumLatency.Ticks.ToString(CultureInfo.InvariantCulture));
            Append(builder, "BookMaxAgeTicks", book.MaximumAge.Ticks.ToString(CultureInfo.InvariantCulture));
            Append(builder, "BookMaxLevels", book.MaximumLevels.ToString(CultureInfo.InvariantCulture));
            Append(builder, "BookParticipation", Canonical(book.Participation));
        }
        if (PassiveQueue is { } queue)
        {
            Append(builder, nameof(PassiveQueue), "classified-v1");
            Append(builder, "QueueModel", queue.Model.ToString());
            Append(builder, "QueueSeed", queue.Seed.ToString(CultureInfo.InvariantCulture));
            Append(builder, "QueueExponent", Canonical(queue.Exponent));
        }
        Append(builder, nameof(AdjustForCorporateActions), AdjustForCorporateActions ? "true" : "false");
        if (ApplyStoredCorporateActions is { } applyStored)
            Append(builder, nameof(ApplyStoredCorporateActions), applyStored ? "true" : "false");
        Append(builder, nameof(RiskFreeRate), RiskFreeRate.ToString("R", CultureInfo.InvariantCulture));
        // Financing and the rate series feed interest accrual, short rebates, Sharpe, and Sortino.
        // Omitting them let two runs with materially different P&L and risk metrics hash alike -
        // the exact defect this descriptor exists to prevent.
        Append(builder, nameof(AnnualMarginRate), AnnualMarginRate.ToString("R", CultureInfo.InvariantCulture));
        Append(builder, nameof(AnnualShortRebateRate), AnnualShortRebateRate.ToString("R", CultureInfo.InvariantCulture));
        Append(builder, nameof(AccountFinancingCanonical), AccountFinancingCanonical ?? string.Empty);
        Append(builder, nameof(RiskFreeRateSeriesCanonical), RiskFreeRateSeriesCanonical ?? string.Empty);
        // The default brokerage account routes every order that names no account, so with an
        // explicit multi-account list two runs differing only in this value produce different
        // cash, financing, and P&L. Emitted only when present: descriptors persisted before the
        // field existed deserialize as null and must recompute their original canonical form, or
        // the durable store would reject every lifecycle update on a previously recorded run.
        if (DefaultBrokerageAccountId is not null)
        {
            Append(builder, nameof(DefaultBrokerageAccountId), DefaultBrokerageAccountId);
        }

        // Absent for legacy end-of-period restatements to preserve persisted run identities.
        if (CorporateActionRecordedThroughUtc is { } cutoff)
            Append(builder, nameof(CorporateActionRecordedThroughUtc), cutoff.UtcTicks.ToString(CultureInfo.InvariantCulture));

        // Security Master asset events add dividend cash and split position changes to a raw-price
        // run. Emitted only when enabled, for the same reason as the field above: descriptors
        // persisted before it existed must keep their original canonical form.
        if (PopulateAssetEventsFromSecurityMaster)
        {
            Append(builder, nameof(PopulateAssetEventsFromSecurityMaster), "true");
        }

        if (CorporateActionMode != BacktestCorporateActionMode.Legacy)
            Append(builder, nameof(CorporateActionMode), CorporateActionMode.ToString());
        if (CorporateActionSnapshotHash is not null)
            Append(builder, nameof(CorporateActionSnapshotHash), CorporateActionSnapshotHash);
        if (SourceMixHash is not null)
            Append(builder, nameof(SourceMixHash), SourceMixHash);
        // Emitted only when present, so descriptors of runs without a benchmark keep their form.
        if (BenchmarkSymbol is not null)
            Append(builder, nameof(BenchmarkSymbol), BenchmarkSymbol);
        if (SecurityInputsHash is not null)
            Append(builder, nameof(SecurityInputsHash), SecurityInputsHash);

        return builder.ToString();
    }

    private static void Append(StringBuilder builder, string name, string value) =>
        builder.Append(name).Append('=').Append(value).Append('|');

    /// <summary>
    /// Formats a decimal without trailing zeros. <see cref="decimal"/> preserves scale, so
    /// <c>1.0m</c> and <c>1.00m</c> render differently under the default formatter even though
    /// they are equal numbers — which would otherwise produce two different hashes for one
    /// configuration.
    /// </summary>
    private static string Canonical(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);
}
