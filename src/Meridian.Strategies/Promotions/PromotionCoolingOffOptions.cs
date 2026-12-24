namespace Meridian.Strategies.Promotions;

/// <summary>
/// How long a strategy revision must stand unchanged before a live promotion of it may be approved.
/// One operator can write, test and approve a strategy in a single sitting; the wait puts time
/// between the last change and the decision to trade it with real money. Paper promotions are not
/// affected.
/// </summary>
/// <remarks>
/// The revision is the run's retained strategy artifact. Artifacts are content-addressed and carry
/// no timestamp, so the time the revision came into being is read as the start of the earliest
/// retained run of that artifact: a changed strategy is a new artifact, and its first run is the
/// first evidence of it.
/// </remarks>
public sealed class PromotionCoolingOffOptions
{
    public const string SectionKey = "Strategies:Promotion:CoolingOff";

    /// <summary>The default wait before a live approval: one day.</summary>
    public static readonly TimeSpan DefaultLivePeriod = TimeSpan.FromHours(24);

    /// <summary>The longest wait accepted, so a typo cannot hold every live promotion for years.</summary>
    public static readonly TimeSpan MaximumLivePeriod = TimeSpan.FromDays(90);

    /// <summary>The wait before a live approval. <see cref="TimeSpan.Zero"/> disables it.</summary>
    public TimeSpan LivePeriod { get; set; } = DefaultLivePeriod;

    /// <summary>Why these options cannot be used, or null when they can.</summary>
    public string? Validate()
    {
        if (LivePeriod < TimeSpan.Zero)
            return $"{SectionKey}:LivePeriod must not be negative.";
        if (LivePeriod > MaximumLivePeriod)
            return $"{SectionKey}:LivePeriod must not exceed {MaximumLivePeriod.TotalDays:0} days.";
        return null;
    }

    /// <summary>Returns the options when they are valid, and throws otherwise.</summary>
    public PromotionCoolingOffOptions EnsureValid() =>
        Validate() is { } error ? throw new ArgumentException(error) : this;
}

/// <summary>
/// The cooling-off reading for one live promotion. <see cref="IsActive"/> is true while the wait
/// has not elapsed; an approval is refused until it has.
/// </summary>
public sealed record PromotionCoolingOffStatus(
    TimeSpan Period,
    DateTimeOffset RevisionFirstSeenAt,
    DateTimeOffset EndsAt,
    TimeSpan Remaining,
    string? StrategyArtifactId)
{
    public bool IsActive => Remaining > TimeSpan.Zero;

    public string Describe() =>
        $"{PromotionCoolingOff.BlockerCode}: the strategy revision was first run at {RevisionFirstSeenAt:u}; " +
        $"a live promotion of it can be approved after {EndsAt:u} ({FormatRemaining(Remaining)} remaining). " +
        "The wait applies to every change of the strategy.";

    private static string FormatRemaining(TimeSpan remaining) =>
        remaining.TotalHours >= 1
            ? $"{(int)remaining.TotalHours}h {remaining.Minutes:00}m"
            : $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))}m";
}

/// <summary>Stable names for the cooling-off gate.</summary>
public static class PromotionCoolingOff
{
    public const string BlockerCode = "PROMOTION_COOLING_OFF";
}
