namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// The economic clock: the instant terms had to apply on. Never compare it with a recording time;
/// that is <see cref="KnownOn"/>. An experiment (ADR-034): only reads added with these types use them.
/// </summary>
public readonly record struct AppliedOn(DateTimeOffset Instant)
{
    /// <summary>00:00 UTC on <paramref name="date"/>.</summary>
    public static AppliedOn StartOf(DateOnly date) => new(new DateTimeOffset(date, TimeOnly.MinValue, TimeSpan.Zero));
}

/// <summary>
/// The recording clock: only facts the Security Master had recorded by this instant count.
/// Never compare it with an effective date; that is <see cref="AppliedOn"/>.
/// </summary>
public readonly record struct KnownOn(DateTimeOffset Instant)
{
    /// <summary>Everything recorded up to now.</summary>
    public static KnownOn Now(TimeProvider? clock = null) => new((clock ?? TimeProvider.System).GetUtcNow());
}
