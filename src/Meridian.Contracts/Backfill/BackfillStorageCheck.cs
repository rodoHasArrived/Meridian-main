namespace Meridian.Contracts.Backfill;

/// <summary>
/// Free space on the data volume when a backfill was previewed. Advice only: it never stops a
/// submission. No download size is estimated, because row sizes vary by provider and compression.
/// </summary>
/// <param name="FreeBytes">Free bytes now, or null when the volume could not be measured.</param>
/// <param name="WarningBelowBytes">The data-root readiness threshold the free space is compared with.</param>
/// <param name="IsLow">True only when free space was measured and is below the threshold.</param>
/// <param name="EstimatedDaysUntilFull">
/// Estimate from the free space recorded on earlier previews, or null when there is too little
/// history or the space is not shrinking.
/// </param>
/// <param name="TrendSinceUtc">The earlier reading the estimate is measured from.</param>
/// <param name="Message">The same facts in words. It never names a path.</param>
public sealed record BackfillStorageCheck(
    long? FreeBytes,
    long WarningBelowBytes,
    bool IsLow,
    double? EstimatedDaysUntilFull,
    DateTimeOffset? TrendSinceUtc,
    string Message);
