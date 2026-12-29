using Meridian.Core.Config;

namespace Meridian.Storage;

/// <summary>
/// Extension methods for <see cref="StorageConfig"/> that map shared config into Storage types.
/// </summary>
public static class StorageConfigExtensions
{
    /// <summary>
    /// Converts shared storage configuration to storage runtime options.
    /// </summary>
    /// <param name="config">The storage section.</param>
    /// <param name="rootPath">Resolved data root.</param>
    /// <param name="compress">
    /// The configured <c>Compress</c> value. <see langword="false"/> turns compression off whatever the
    /// profile says; <see langword="null"/> leaves the choice to the profile.
    /// </param>
    public static StorageOptions ToStorageOptions(this StorageConfig config, string rootPath, bool? compress)
    {
        var options = new StorageOptions
        {
            RootPath = rootPath,
            Compress = compress ?? false,
            NamingConvention = StorageConfigRules.ParseNamingConvention(config.NamingConvention),
            DatePartition = StorageConfigRules.ParseDatePartition(config.DatePartition),
            IncludeProvider = config.IncludeProvider,
            FilePrefix = config.FilePrefix,
            RetentionDays = config.RetentionDays,
            MaxTotalBytes = config.MaxTotalMegabytes is null ? null : config.MaxTotalMegabytes * 1024L * 1024L,
            EnableParquetSink = config.EnableParquetSink,
            ActiveSinks = config.Sinks,
            WalArchiveRetentionDays = config.WalArchiveRetentionDays ?? 0,
            WalArchiveMaxBytes = config.WalArchiveMaxMegabytes * 1024L * 1024L ?? 0
        };

        return StorageProfilePresets.ApplyCompressionChoice(
            StorageProfilePresets.ApplyProfile(config.Profile, options), compress);
    }
}

internal static class StorageConfigRules
{
    public static FileNamingConvention ParseNamingConvention(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return FileNamingConvention.BySymbol;

        return value.ToLowerInvariant() switch
        {
            "flat" => FileNamingConvention.Flat,
            "bysymbol" => FileNamingConvention.BySymbol,
            "bydate" => FileNamingConvention.ByDate,
            "bytype" => FileNamingConvention.ByType,
            "bysource" => FileNamingConvention.BySource,
            "byassetclass" => FileNamingConvention.ByAssetClass,
            "hierarchical" => FileNamingConvention.Hierarchical,
            "canonical" => FileNamingConvention.Canonical,
            _ => FileNamingConvention.BySymbol
        };
    }

    public static DatePartition ParseDatePartition(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DatePartition.Daily;

        return value.ToLowerInvariant() switch
        {
            "none" => DatePartition.None,
            "daily" => DatePartition.Daily,
            "hourly" => DatePartition.Hourly,
            "monthly" => DatePartition.Monthly,
            _ => DatePartition.Daily
        };
    }
}
