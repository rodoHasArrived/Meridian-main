namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// One recorded period in which a security carried an identifier: an identifier row, an enabled alias, or a
/// legacy primary identifier without dates. <see cref="ValidTo"/> is exclusive.
/// </summary>
public sealed record SecurityIdentityClaimWindow(Guid SecurityId, bool IsActive, DateTimeOffset? ValidFrom, DateTimeOffset? ValidTo)
{
    /// <summary>
    /// When the security itself ended; null while it is active. Deactivation and a merge leave identifiers
    /// open, so this is often the only record that the claim stopped.
    /// </summary>
    public DateTimeOffset? SecurityEndedAt { get; init; }

    /// <summary>
    /// The security carried another identifier of this kind before <see cref="ValidFrom"/>, as after a rename.
    /// The start is then a real change, and says that the security did not carry this value earlier. Without
    /// it, the start is often only the day the security was loaded.
    /// </summary>
    public bool FollowsAnotherValue { get; init; }

    /// <summary>The security this one was merged into, or null.</summary>
    public SecurityIdentityClaim? MergedInto { get; init; }
}

/// <summary>
/// The one rule for who an identifier names, applied to its recorded windows. Lookups by date, lookups over a
/// period and lookups that ignore dates all read it, so they cannot disagree about a retired or merged owner.
/// </summary>
public static class SecurityIdentityClaims
{
    /// <summary>
    /// The distinct securities that claimed the identifier at any instant of the inclusive range, in id order.
    /// A retired security stops claiming when it ended. If nobody else claims the identifier it is still
    /// reported, as inactive, because the identifier named it and nothing newer. Duplicates that were merged
    /// count once, as the survivor; a retired duplicate that is the only claimant keeps its own id.
    /// </summary>
    public static IReadOnlyList<SecurityIdentityClaim> InWindow(
        IReadOnlyList<SecurityIdentityClaimWindow> windows, DateTimeOffset from, DateTimeOffset through)
    {
        ArgumentNullException.ThrowIfNull(windows);
        var open = windows
            .Where(window => (window.ValidFrom is null || window.ValidFrom <= through) && (window.ValidTo is null || window.ValidTo > from))
            .ToArray();
        var live = open.Where(window => window.SecurityEndedAt is null || window.SecurityEndedAt > from).ToArray();
        return Distinct(live.Length > 0 ? live : open);
    }

    /// <summary>The distinct securities that ever claimed the identifier, whatever the dates say.</summary>
    public static IReadOnlyList<SecurityIdentityClaim> AtAnyTime(IReadOnlyList<SecurityIdentityClaimWindow> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        return Distinct(windows);
    }

    /// <summary>
    /// The only security ever recorded with the identifier, when every record of it starts after
    /// <paramref name="date"/> and none followed another value. Null when the record names, or leaves room for,
    /// another holder on that date.
    /// </summary>
    public static (SecurityIdentityClaim Claim, DateTimeOffset From)? RecordedOnlyAfter(
        IReadOnlyList<SecurityIdentityClaimWindow> windows, DateTimeOffset date)
        => AtAnyTime(windows) is [var only]
            && windows.All(window => window.ValidFrom > date)
            && windows.MinBy(static window => window.ValidFrom) is { FollowsAnotherValue: false, ValidFrom: { } start }
                ? (only, start)
                : null;

    /// <summary>The security a claim stands for today: the active survivor it was merged into, else itself.</summary>
    public static Guid CurrentId(IReadOnlyList<SecurityIdentityClaimWindow> windows, SecurityIdentityClaim claim)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(claim);
        return windows.FirstOrDefault(window => window.SecurityId == claim.SecurityId)?.MergedInto is { IsActive: true } survivor
            ? survivor.SecurityId
            : claim.SecurityId;
    }

    private static IReadOnlyList<SecurityIdentityClaim> Distinct(IEnumerable<SecurityIdentityClaimWindow> windows) =>
    [
        .. windows
            .DistinctBy(static window => window.SecurityId)
            .GroupBy(static window => window.MergedInto?.SecurityId ?? window.SecurityId)
            .Select(static group => group.ToArray() is [var only]
                ? new SecurityIdentityClaim(only.SecurityId, only.IsActive)
                : new SecurityIdentityClaim(group.Key, group.Any(window => window.SecurityId == group.Key ? window.IsActive : window.MergedInto!.IsActive)))
            .OrderBy(static claim => claim.SecurityId)
    ];
}
