namespace Meridian.Backtesting.Sdk;

/// <summary>
/// The cost and fill settings a named preset governs. Fill model and corporate-action handling stay
/// with each launch route, because they describe the replay rather than trading costs.
/// </summary>
public sealed record CostAndFillSettings(
    BacktestCommissionKind CommissionKind,
    decimal CommissionRate,
    decimal CommissionMinimum,
    decimal? CommissionMaximum,
    decimal SlippageBasisPoints,
    decimal MarketImpactCoefficient,
    decimal MaxParticipationRate,
    FillTiming FillTiming,
    FillConservatism FillConservatism,
    string? CommissionScheduleId = null,
    string? CommissionScheduleVersion = null)
{
    /// <summary>The settings a <see cref="BacktestRequest"/> uses when none are given.</summary>
    public static CostAndFillSettings RequestDefaults { get; } = FromRequest(new BacktestRequest(
        From: DateOnly.MinValue, To: DateOnly.MinValue, Symbols: null));

    public static CostAndFillSettings FromRequest(BacktestRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new CostAndFillSettings(
            request.CommissionKind,
            request.CommissionRate,
            request.CommissionMinimum,
            request.CommissionMaximum == decimal.MaxValue ? null : request.CommissionMaximum,
            request.SlippageBasisPoints,
            request.MarketImpactCoefficient,
            request.MaxParticipationRate,
            request.FillTiming,
            request.FillConservatism,
            request.CommissionScheduleId,
            request.CommissionScheduleVersion);
    }

    /// <summary>Returns <paramref name="request"/> with these cost and fill settings applied.</summary>
    public BacktestRequest ApplyTo(BacktestRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request with
        {
            CommissionKind = CommissionKind,
            CommissionRate = CommissionRate,
            CommissionMinimum = CommissionMinimum,
            CommissionMaximum = CommissionMaximum ?? decimal.MaxValue,
            SlippageBasisPoints = SlippageBasisPoints,
            MarketImpactCoefficient = MarketImpactCoefficient,
            MaxParticipationRate = MaxParticipationRate,
            FillTiming = FillTiming,
            FillConservatism = FillConservatism,
            CommissionScheduleId = CommissionScheduleId,
            CommissionScheduleVersion = CommissionScheduleVersion
        };
    }

    /// <summary>Problems that make these settings unusable; empty when they are valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (!Enum.IsDefined(CommissionKind))
            problems.Add("Choose a known commission type.");
        if (!Enum.IsDefined(FillTiming))
            problems.Add("Choose a known fill timing.");
        if (!Enum.IsDefined(FillConservatism))
            problems.Add("Choose a known limit and stop fill rule.");
        if (CommissionRate < 0)
            problems.Add("Commission rate cannot be negative.");
        if (CommissionMinimum < 0)
            problems.Add("Commission minimum cannot be negative.");
        if (CommissionMaximum is { } maximum && maximum < CommissionMinimum)
            problems.Add("Commission maximum cannot be below the minimum.");
        if (SlippageBasisPoints < 0)
            problems.Add("Slippage cannot be negative.");
        if (SlippageBasisPoints > 10_000)
            problems.Add("Slippage cannot exceed 10,000 bps.");
        if (MarketImpactCoefficient < 0)
            problems.Add("Market impact coefficient cannot be negative.");
        if (MaxParticipationRate is < 0 or > 1)
            problems.Add("Volume cap must be between 0 (no cap) and 1.");
        if (Enum.IsDefined(CommissionKind))
            problems.AddRange(CommissionScheduleSelection.Validate(CommissionKind, CommissionScheduleId, CommissionScheduleVersion));
        return problems;
    }
}
