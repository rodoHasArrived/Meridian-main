namespace Meridian.DataIntegration.Canonicalization;

/// <summary>
/// Both publisher registrations must see the same defaults, including in a published
/// application with no repository checkout. An explicit file selects the operator's table.
/// </summary>
public static class CanonicalMappingTables
{
    private static readonly Lazy<ConditionCodeMapper> BuiltInConditions =
        new(() => ConditionCodeMapper.LoadFromJson(Read("condition-codes.json")));
    private static readonly Lazy<VenueMicMapper> BuiltInVenues =
        new(() => VenueMicMapper.LoadFromJson(Read("venue-mapping.json")));

    /// <summary>Read the configured condition codes or the version bundled with this build.</summary>
    public static ConditionCodeMapper Conditions(string? path = null) => path is null
        ? BuiltInConditions.Value : ConditionCodeMapper.LoadFromJson(File.ReadAllText(path));

    /// <summary>Read the configured venues or the version bundled with this build.</summary>
    public static VenueMicMapper Venues(string? path = null) => path is null
        ? BuiltInVenues.Value : VenueMicMapper.LoadFromJson(File.ReadAllText(path));

    internal static byte ResolveVersion(ConditionCodeMapper conditions, VenueMicMapper venues, byte minimum)
    {
        ArgumentOutOfRangeException.ThrowIfZero(minimum);
        if (conditions.Version <= 0 || venues.Version <= 0)
            throw new InvalidDataException("Both canonicalization tables must declare a positive version.");

        var stamp = checked((byte)Math.Max(minimum, Math.Max(conditions.Version, venues.Version)));
        var current = Math.Max(Conditions().Version, Venues().Version);
        // Allow a matched historical pair at its original version. A mixed pair or an
        // edited copy of today's tables needs a distinct operator version.
        if (stamp < current && conditions.Version == stamp && venues.Version == stamp)
            return stamp;
        if (stamp <= current && (!conditions.Matches(Conditions()) || !venues.Matches(Venues())))
            throw new InvalidDataException(
                $"Custom canonicalization tables require a version above {current}. Set Canonicalization.Version to a new value.");
        return stamp;
    }

    private static string Read(string name)
    {
        using var stream = typeof(CanonicalMappingTables).Assembly.GetManifestResourceStream("Meridian.DataIntegration." + name)
            ?? throw new InvalidDataException($"Missing built-in canonicalization table {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
