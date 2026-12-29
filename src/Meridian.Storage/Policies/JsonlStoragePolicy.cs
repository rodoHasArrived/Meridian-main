using System.Text.RegularExpressions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Domain.Events;
using Meridian.Storage.Interfaces;

namespace Meridian.Storage.Policies;

/// <summary>
/// Storage policy that generates file paths based on configurable naming conventions.
/// Supports multiple directory structures and date partitioning strategies.
/// </summary>
public sealed class JsonlStoragePolicy : IStoragePolicy
{
    private readonly StorageOptions _options;
    private readonly ISourceRegistry? _sourceRegistry;
    private readonly string _filePrefix;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PathKey, string> _paths = new();
    private readonly record struct PathKey(string Symbol, MarketEventType Type, string? Source, long Hour,
        System.Globalization.CultureInfo Culture);

    public JsonlStoragePolicy(StorageOptions options, ISourceRegistry? sourceRegistry = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sourceRegistry = sourceRegistry;
        _filePrefix = ValidateAndFormatFilePrefix(options.FilePrefix);
    }

    /// <summary>Returns the same single, safe path segment used by the event writer.</summary>
    public static string SymbolPathSegment(string symbol) => StoragePathSegmentCodec.EncodeSymbol(symbol);

    /// <summary>Two ASCII asset codes with one literal separator. Neither code is a path.</summary>
    public static bool IsMarketPair(string symbol) =>
        Meridian.Contracts.SecurityMaster.SecurityIdentifierNormalizer.IsMarketPair(symbol);

    /// <summary>Only expose a pair if it round-trips to the exact directory the writer uses.</summary>
    public static string DisplaySymbol(string segment)
    {
        var decoded = StoragePathSegmentCodec.Decode(segment);
        return IsMarketPair(decoded) && SymbolPathSegment(decoded) == segment ? decoded : segment;
    }

    /// <summary>
    /// Generates the file path for a market event based on configured naming convention.
    /// </summary>
    public string GetPath(MarketEvent evt)
    {
        // Only reuse validated paths with immutable routing. A registry can change an
        // asset class, and relative roots can resolve differently after a cwd change.
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        if (_sourceRegistry is not null || !culture.IsReadOnly || !Path.IsPathFullyQualified(_options.RootPath))
            return BuildPath(evt);

        var key = new PathKey(evt.EffectiveSymbol, evt.Type, evt.Source,
            evt.Timestamp.UtcTicks / TimeSpan.TicksPerHour, culture);
        if (_paths.TryGetValue(key, out var cached))
            return cached;
        var path = BuildPath(evt);
        if (_paths.Count >= 4096)
            _paths.Clear();
        _paths.TryAdd(key, path);
        return path;
    }

    private string BuildPath(MarketEvent evt)
    {
        var root = string.IsNullOrWhiteSpace(_options.RootPath) ? "data" : _options.RootPath;
        var symbol = SymbolPathSegment(evt.EffectiveSymbol);
        var type = evt.Type.ToString();
        var dateStr = FormatDate(evt.Timestamp.UtcDateTime);
        var ext = GetExtension();
        var source = StoragePathSegmentCodec.Encode(evt.Source);
        var assetClass = StoragePathSegmentCodec.Encode(GetAssetClass(evt.EffectiveSymbol, evt.Type));

        // Build path based on naming convention
        var path = _options.NamingConvention switch
        {
            FileNamingConvention.Flat => BuildFlatPath(root, symbol, type, dateStr, _filePrefix, ext, source),
            FileNamingConvention.BySymbol => BuildBySymbolPath(root, symbol, type, dateStr, _filePrefix, ext),
            FileNamingConvention.ByDate => BuildByDatePath(root, symbol, type, dateStr, _filePrefix, ext),
            FileNamingConvention.ByType => BuildByTypePath(root, symbol, type, dateStr, _filePrefix, ext),
            FileNamingConvention.BySource => BuildBySourcePath(root, source, symbol, type, dateStr, _filePrefix, ext),
            FileNamingConvention.ByAssetClass => BuildByAssetClassPath(root, assetClass, symbol, type, dateStr, _filePrefix, ext),
            FileNamingConvention.Hierarchical => BuildHierarchicalPath(root, source, assetClass, symbol, type, dateStr, _filePrefix, ext),
            FileNamingConvention.Canonical => BuildCanonicalPath(root, evt.Timestamp.UtcDateTime, source, symbol, type, _filePrefix, ext),
            _ => BuildBySymbolPath(root, symbol, type, dateStr, _filePrefix, ext)
        };

        EnsurePathIsWithinRoot(root, path);
        return path;
    }

    /// <summary>
    /// Gets a preview of the file path pattern for display purposes.
    /// </summary>
    public string GetPathPreview()
    {
        var root = string.IsNullOrWhiteSpace(_options.RootPath) ? "data" : _options.RootPath;
        var ext = GetExtension();
        var dateExample = _options.DatePartition switch
        {
            DatePartition.None => "",
            DatePartition.Hourly => "2024-01-15_14",
            DatePartition.Monthly => "2024-01",
            _ => "2024-01-15"
        };

        return _options.NamingConvention switch
        {
            FileNamingConvention.Flat => string.IsNullOrEmpty(dateExample)
                ? $"{root}/{_filePrefix}AAPL_Trade{ext}"
                : $"{root}/{_filePrefix}AAPL_Trade_{dateExample}{ext}",
            FileNamingConvention.BySymbol => string.IsNullOrEmpty(dateExample)
                ? $"{root}/AAPL/Trade/{_filePrefix}data{ext}"
                : $"{root}/AAPL/Trade/{_filePrefix}{dateExample}{ext}",
            FileNamingConvention.ByDate => string.IsNullOrEmpty(dateExample)
                ? $"{root}/AAPL/{_filePrefix}Trade{ext}"
                : $"{root}/{dateExample}/AAPL/{_filePrefix}Trade{ext}",
            FileNamingConvention.ByType => string.IsNullOrEmpty(dateExample)
                ? $"{root}/Trade/AAPL/{_filePrefix}data{ext}"
                : $"{root}/Trade/AAPL/{_filePrefix}{dateExample}{ext}",
            FileNamingConvention.BySource => string.IsNullOrEmpty(dateExample)
                ? $"{root}/alpaca/AAPL/Trade/{_filePrefix}data{ext}"
                : $"{root}/alpaca/AAPL/Trade/{_filePrefix}{dateExample}{ext}",
            FileNamingConvention.ByAssetClass => string.IsNullOrEmpty(dateExample)
                ? $"{root}/equity/AAPL/Trade/{_filePrefix}data{ext}"
                : $"{root}/equity/AAPL/Trade/{_filePrefix}{dateExample}{ext}",
            FileNamingConvention.Hierarchical => string.IsNullOrEmpty(dateExample)
                ? $"{root}/alpaca/equity/AAPL/Trade/{_filePrefix}data{ext}"
                : $"{root}/alpaca/equity/AAPL/Trade/{_filePrefix}{dateExample}{ext}",
            FileNamingConvention.Canonical => $"{root}/2024/01/15/alpaca/AAPL/{_filePrefix}Trade{ext}",
            _ => $"{root}/AAPL/Trade/{_filePrefix}{dateExample}{ext}"
        };
    }

    private string GetExtension()
    {
        // Files that are compressed only after they close are written, and so named, as plain JSONL.
        if (!_options.Compress || _options.CompressWhenClosed)
            return ".jsonl";

        return _options.CompressionCodec switch
        {
            CompressionCodec.Gzip => ".jsonl.gz",
            CompressionCodec.Zstd => ".jsonl.zst",
            CompressionCodec.LZ4 => ".jsonl.lz4",
            CompressionCodec.Brotli => ".jsonl.br",
            _ => ".jsonl.gz"
        };
    }

    private string GetAssetClass(string symbol, MarketEventType eventType = MarketEventType.Unknown)
    {
        // Infer asset class from event type for derivatives events
        if (eventType is MarketEventType.OptionQuote
            or MarketEventType.OptionTrade
            or MarketEventType.OptionGreeks
            or MarketEventType.OptionChain
            or MarketEventType.OpenInterest)
        {
            return "option";
        }

        // Try to get asset class from source registry
        if (_sourceRegistry != null)
        {
            var symbolInfo = _sourceRegistry.GetSymbolInfo(symbol);
            if (symbolInfo?.AssetClass != null)
                return symbolInfo.AssetClass;
        }

        // Default to equity
        return "equity";
    }

    private string BuildFlatPath(string root, string symbol, string type, string dateStr, string prefix, string ext, string source)
    {
        // Flat: {root}/{prefix}{symbol}_{type}_{date}[_{source}].jsonl
        var sourceSegment = _options.IncludeProvider ? $"_{source}" : "";
        var fileName = string.IsNullOrEmpty(dateStr)
            ? $"{prefix}{symbol}_{type}{sourceSegment}{ext}"
            : $"{prefix}{symbol}_{type}_{dateStr}{sourceSegment}{ext}";
        return Path.Combine(root, fileName);
    }

    private string BuildBySymbolPath(string root, string symbol, string type, string dateStr, string prefix, string ext)
    {
        // BySymbol: {root}/{symbol}/{type}/{prefix}{date}.jsonl
        var fileName = string.IsNullOrEmpty(dateStr)
            ? $"{prefix}data{ext}"
            : $"{prefix}{dateStr}{ext}";
        return Path.Combine(root, symbol, type, fileName);
    }

    private string BuildByDatePath(string root, string symbol, string type, string dateStr, string prefix, string ext)
    {
        // ByDate: {root}/{date}/{symbol}/{prefix}{type}.jsonl
        if (string.IsNullOrEmpty(dateStr))
        {
            // No date partition - put directly under symbol
            return Path.Combine(root, symbol, $"{prefix}{type}{ext}");
        }
        return Path.Combine(root, dateStr, symbol, $"{prefix}{type}{ext}");
    }

    private string BuildByTypePath(string root, string symbol, string type, string dateStr, string prefix, string ext)
    {
        // ByType: {root}/{type}/{symbol}/{prefix}{date}.jsonl
        var fileName = string.IsNullOrEmpty(dateStr)
            ? $"{prefix}data{ext}"
            : $"{prefix}{dateStr}{ext}";
        return Path.Combine(root, type, symbol, fileName);
    }

    private string BuildBySourcePath(string root, string source, string symbol, string type, string dateStr, string prefix, string ext)
    {
        // BySource: {root}/{source}/{symbol}/{type}/{prefix}{date}.jsonl
        var fileName = string.IsNullOrEmpty(dateStr)
            ? $"{prefix}data{ext}"
            : $"{prefix}{dateStr}{ext}";
        return Path.Combine(root, source, symbol, type, fileName);
    }

    private string BuildByAssetClassPath(string root, string assetClass, string symbol, string type, string dateStr, string prefix, string ext)
    {
        // ByAssetClass: {root}/{asset_class}/{symbol}/{type}/{prefix}{date}.jsonl
        var fileName = string.IsNullOrEmpty(dateStr)
            ? $"{prefix}data{ext}"
            : $"{prefix}{dateStr}{ext}";
        return Path.Combine(root, assetClass, symbol, type, fileName);
    }

    private string BuildHierarchicalPath(string root, string source, string assetClass, string symbol, string type, string dateStr, string prefix, string ext)
    {
        // Hierarchical: {root}/{source}/{asset_class}/{symbol}/{type}/{prefix}{date}.jsonl
        var fileName = string.IsNullOrEmpty(dateStr)
            ? $"{prefix}data{ext}"
            : $"{prefix}{dateStr}{ext}";
        return Path.Combine(root, source, assetClass, symbol, type, fileName);
    }

    private string BuildCanonicalPath(string root, DateTime utc, string source, string symbol, string type, string prefix, string ext)
    {
        // Canonical: {root}/{year}/{month}/{day}/{source}/{symbol}/{prefix}{type}.jsonl
        var year = utc.Year.ToString("D4");
        var month = utc.Month.ToString("D2");
        var day = utc.Day.ToString("D2");
        return Path.Combine(root, year, month, day, source, symbol, $"{prefix}{type}{ext}");
    }

    private string FormatDate(DateTime utc)
    {
        return _options.DatePartition switch
        {
            DatePartition.None => "",
            DatePartition.Hourly => utc.ToString("yyyy-MM-dd_HH"),
            DatePartition.Monthly => utc.ToString("yyyy-MM"),
            DatePartition.Daily => utc.ToString("yyyy-MM-dd"),
            _ => utc.ToString("yyyy-MM-dd")
        };
    }

    /// <summary>
    /// Attempts to parse metadata from a file path based on the configured naming convention.
    /// This is the inverse of GetPath() and provides a centralized parser for storage search/indexing.
    /// </summary>
    /// <param name="filePath">The full path to the data file.</param>
    /// <returns>Parsed metadata, or null if the path cannot be parsed.</returns>
    public ParsedPathMetadata? TryParsePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        var root = string.IsNullOrWhiteSpace(_options.RootPath) ? "data" : _options.RootPath;
        var relativePath = filePath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? filePath.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : filePath;

        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fileName = Path.GetFileNameWithoutExtension(parts[^1]);
        // Strip compression extensions
        fileName = StripExtensions(fileName);
        fileName = StripRevision(fileName);

        return _options.NamingConvention switch
        {
            FileNamingConvention.Flat => ParseFlatPath(fileName),
            FileNamingConvention.BySymbol => ParseBySymbolPath(parts, fileName),
            FileNamingConvention.ByDate => ParseByDatePath(parts, fileName),
            FileNamingConvention.ByType => ParseByTypePath(parts, fileName),
            FileNamingConvention.BySource => ParseBySourcePath(parts, fileName),
            FileNamingConvention.ByAssetClass => ParseByAssetClassPath(parts, fileName),
            FileNamingConvention.Hierarchical => ParseHierarchicalPath(parts, fileName),
            FileNamingConvention.Canonical => ParseCanonicalPath(parts, fileName),
            _ => ParseFallback(filePath, parts, fileName)
        };
    }

    // Late publications rotate the file without changing the economic partition.
    internal static string StripRevision(string fileName)
    {
        var marker = fileName.LastIndexOf(".revision-", StringComparison.Ordinal);
        return marker > 0 && fileName.Length >= marker + 16 &&
            fileName.AsSpan(marker + 10).IndexOfAnyExceptInRange('0', '9') < 0
            ? fileName[..marker] : fileName;
    }

    private static string StripExtensions(string fileName)
    {
        // Strip known compression extensions
        foreach (var ext in new[] { ".gz", ".gzip", ".zst", ".lz4", ".br", ".jsonl", ".parquet" })
        {
            while (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                fileName = fileName[..^ext.Length];
            }
        }
        return StripMergeSuffix(fileName);
    }

    // Maintenance fragments keep the original partition-bearing name verbatim before this
    // reserved suffix, including provider names which may themselves contain underscores.
    internal static string StripMergeSuffix(string fileName)
        => Regex.Replace(fileName, @"\.merged-[0-9a-fA-F]{32}$", string.Empty);

    // Search accepts partial metadata from older layouts. A disposal decision needs an
    // exact date token and unambiguous symbol, including after a naming-policy change.
    internal bool MatchesRetentionLayout(string[] parts, ParsedPathMetadata metadata)
    {
        if (_options.NamingConvention is FileNamingConvention.BySymbol or FileNamingConvention.ByType
            && (!IsEventName(metadata.EventType) || IsEventName(metadata.Symbol)))
            return false;

        if (metadata.Date is not { } stamp || _options.NamingConvention == FileNamingConvention.Canonical)
            return true;

        var expected = FormatDate(stamp.UtcDateTime);
        // Legacy writers also used yyyyMMdd and yyyyMMdd_HH. Neither format
        // changes the covered day. A month alone cannot stand in for a day.
        bool MatchesDate(string? token) => token == expected ||
            (_options.DatePartition is DatePartition.Daily or DatePartition.Hourly
                && token == expected.Replace("-", "", StringComparison.Ordinal));

        if (_options.NamingConvention == FileNamingConvention.ByDate)
            return MatchesDate(parts[0]);

        // A late-publication rotation (.revision-NNNNNN) keeps the economic partition.
        var name = StripRevision(StripExtensions(Path.GetFileNameWithoutExtension(parts[^1])));
        if (!name.StartsWith(_filePrefix, StringComparison.Ordinal))
            return false;
        var stem = name[_filePrefix.Length..];
        if (_options.NamingConvention != FileNamingConvention.Flat)
            return MatchesDate(stem);

        var tokens = stem.Split('_');
        var date = _options.DatePartition == DatePartition.Hourly && tokens.Length >= 4
            ? $"{tokens[2]}_{tokens[3]}" : tokens.ElementAtOrDefault(2);
        return MatchesDate(date) && IsEventName(metadata.EventType);
    }

    private static bool IsEventName(string value) =>
        MarketDataRetentionScope.ClassifyMarketDataType(value) is not null
        || (Enum.TryParse<MarketEventType>(value, true, out var type)
            && type != MarketEventType.Unknown && Enum.IsDefined(type)
            && string.Equals(type.ToString(), value, StringComparison.OrdinalIgnoreCase));

    // Flat: {root}/{prefix}{symbol}_{type}_{date}[_{source}].ext
    private ParsedPathMetadata? ParseFlatPath(string fileName)
    {
        if (!string.IsNullOrEmpty(_filePrefix) && fileName.StartsWith(_filePrefix, StringComparison.OrdinalIgnoreCase))
            fileName = fileName[_filePrefix.Length..];

        var segments = fileName.Split('_');
        if (segments.Length < 2)
            return null;

        var symbol = StoragePathSegmentCodec.Decode(segments[0]);
        var eventType = segments[1];
        var nextSegment = 2;
        DateTimeOffset? date = null;

        if (_options.DatePartition == DatePartition.Hourly && segments.Length >= nextSegment + 2)
        {
            date = TryExtractDate($"{segments[nextSegment]}_{segments[nextSegment + 1]}");
            nextSegment += 2;
        }
        else if (_options.DatePartition != DatePartition.None && segments.Length > nextSegment)
        {
            date = TryExtractDate(segments[nextSegment]);
            nextSegment++;
        }

        var source = _options.IncludeProvider && segments.Length > nextSegment
            ? StoragePathSegmentCodec.Decode(string.Join('_', segments[nextSegment..]))
            : "Unknown";

        return new ParsedPathMetadata(symbol, eventType, source, date);
    }

    // BySymbol: {root}/{symbol}/{type}/{prefix}{date}.ext
    private ParsedPathMetadata? ParseBySymbolPath(string[] parts, string fileName)
    {
        if (parts.Length < 2)
            return null;

        var symbol = StoragePathSegmentCodec.Decode(parts[0]);
        var eventType = parts.Length > 1 ? parts[1] : "Unknown";
        var dateStr = StripPrefix(fileName);
        var date = TryExtractDate(dateStr);

        return new ParsedPathMetadata(symbol, eventType, "Unknown", date);
    }

    // ByDate: {root}/{date}/{symbol}/{prefix}{type}.ext
    private ParsedPathMetadata? ParseByDatePath(string[] parts, string fileName)
    {
        if (parts.Length < 2)
            return null;

        var eventType = StripPrefix(fileName);
        if (_options.DatePartition == DatePartition.None)
        {
            return new ParsedPathMetadata(
                StoragePathSegmentCodec.Decode(parts[0]),
                eventType,
                "Unknown",
                null);
        }

        var date = TryExtractDate(parts[0]);
        var symbol = StoragePathSegmentCodec.Decode(parts[1]);

        return new ParsedPathMetadata(symbol, eventType, "Unknown", date);
    }

    // ByType: {root}/{type}/{symbol}/{prefix}{date}.ext
    private ParsedPathMetadata? ParseByTypePath(string[] parts, string fileName)
    {
        if (parts.Length < 2)
            return null;

        var eventType = parts[0];
        var symbol = parts.Length > 1 ? StoragePathSegmentCodec.Decode(parts[1]) : "Unknown";
        var dateStr = StripPrefix(fileName);
        var date = TryExtractDate(dateStr);

        return new ParsedPathMetadata(symbol, eventType, "Unknown", date);
    }

    // BySource: {root}/{source}/{symbol}/{type}/{prefix}{date}.ext
    private ParsedPathMetadata? ParseBySourcePath(string[] parts, string fileName)
    {
        if (parts.Length < 3)
            return null;

        var source = StoragePathSegmentCodec.Decode(parts[0]);
        var symbol = StoragePathSegmentCodec.Decode(parts[1]);
        var eventType = parts.Length > 2 ? parts[2] : "Unknown";
        var dateStr = StripPrefix(fileName);
        var date = TryExtractDate(dateStr);

        return new ParsedPathMetadata(symbol, eventType, source, date);
    }

    // ByAssetClass: {root}/{asset_class}/{symbol}/{type}/{prefix}{date}.ext
    private ParsedPathMetadata? ParseByAssetClassPath(string[] parts, string fileName)
    {
        if (parts.Length < 3)
            return null;

        // Asset class is parts[0], not needed for metadata
        var symbol = StoragePathSegmentCodec.Decode(parts[1]);
        var eventType = parts.Length > 2 ? parts[2] : "Unknown";
        var dateStr = StripPrefix(fileName);
        var date = TryExtractDate(dateStr);

        return new ParsedPathMetadata(symbol, eventType, "Unknown", date);
    }

    // Hierarchical: {root}/{source}/{asset_class}/{symbol}/{type}/{prefix}{date}.ext
    private ParsedPathMetadata? ParseHierarchicalPath(string[] parts, string fileName)
    {
        if (parts.Length < 4)
            return null;

        var source = StoragePathSegmentCodec.Decode(parts[0]);
        // Asset class is parts[1], not needed for metadata
        var symbol = StoragePathSegmentCodec.Decode(parts[2]);
        var eventType = parts.Length > 3 ? parts[3] : "Unknown";
        var dateStr = StripPrefix(fileName);
        var date = TryExtractDate(dateStr);

        return new ParsedPathMetadata(symbol, eventType, source, date);
    }

    // Canonical: {root}/{year}/{month}/{day}/{source}/{symbol}/{prefix}{type}.ext
    private ParsedPathMetadata? ParseCanonicalPath(string[] parts, string fileName)
    {
        if (parts.Length < 5)
            return null;

        var year = parts[0];
        var month = parts[1];
        var day = parts[2];
        var source = StoragePathSegmentCodec.Decode(parts[3]);
        var symbol = parts.Length > 4 ? StoragePathSegmentCodec.Decode(parts[4]) : "Unknown";
        var eventType = StripPrefix(fileName);

        DateTimeOffset? date = null;
        if (int.TryParse(year, out var y) && int.TryParse(month, out var m) && int.TryParse(day, out var d))
        {
            try
            { date = new DateTimeOffset(new DateTime(y, m, d), TimeSpan.Zero); }
            catch (ArgumentOutOfRangeException) { /* invalid date components */ }
        }

        return new ParsedPathMetadata(symbol, eventType, source, date);
    }

    // Fallback parser using heuristics
    private ParsedPathMetadata? ParseFallback(string filePath, string[] parts, string fileName)
    {
        string? symbol = null;
        string? eventType = null;
        string? source = null;
        DateTimeOffset? date = null;

        // Try to extract from path segments using common patterns
        foreach (var part in parts)
        {
            var decodedPart = StoragePathSegmentCodec.Decode(part);

            // Symbol pattern (1-5 uppercase letters)
            if (symbol == null && Regex.IsMatch(decodedPart, @"^[A-Z]{1,5}$"))
                symbol = decodedPart;

            // Event type pattern
            if (eventType == null && Enum.TryParse<MarketEventType>(decodedPart, true, out _))
                eventType = decodedPart;

            // Date pattern (yyyy-MM-dd)
            if (date == null && Regex.IsMatch(decodedPart, @"^\d{4}-\d{2}-\d{2}"))
                date = TryExtractDate(decodedPart);

            // Known source names
            if (source == null)
            {
                var lowered = decodedPart.ToLowerInvariant();
                if (new[] { "alpaca", "ib", "interactivebrokers", "polygon", "stooq", "yahoo", "tiingo", "finnhub" }.Contains(lowered))
                    source = decodedPart;
            }
        }

        // Also try to extract from filename
        var fileSegments = fileName.Split('_');
        foreach (var seg in fileSegments)
        {
            var decodedSegment = StoragePathSegmentCodec.Decode(seg);
            if (symbol == null && Regex.IsMatch(decodedSegment, @"^[A-Z]{1,5}$"))
                symbol = decodedSegment;
            if (eventType == null && Enum.TryParse<MarketEventType>(decodedSegment, true, out _))
                eventType = decodedSegment;
            if (date == null && Regex.IsMatch(decodedSegment, @"^\d{4}-\d{2}-\d{2}"))
                date = TryExtractDate(decodedSegment);
        }

        return new ParsedPathMetadata(
            symbol ?? "Unknown",
            eventType ?? "Unknown",
            source ?? "Unknown",
            date);
    }

    private string StripPrefix(string fileName)
    {
        if (!string.IsNullOrEmpty(_filePrefix) && fileName.StartsWith(_filePrefix, StringComparison.OrdinalIgnoreCase))
            return fileName[_filePrefix.Length..];
        return fileName;
    }

    private static string ValidateAndFormatFilePrefix(string? filePrefix)
    {
        if (string.IsNullOrWhiteSpace(filePrefix))
            return string.Empty;

        foreach (var character in filePrefix)
        {
            var isAsciiLetter = character is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
            var isAsciiDigit = character is >= '0' and <= '9';
            if (!isAsciiLetter && !isAsciiDigit && character is not '_' and not '-')
            {
                throw new ArgumentException(
                    "FilePrefix may contain only ASCII letters, digits, underscores, and hyphens.",
                    nameof(StorageOptions.FilePrefix));
            }
        }

        return $"{filePrefix}_";
    }

    private static void EnsurePathIsWithinRoot(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(path);
        var relativePath = Path.GetRelativePath(fullRoot, fullPath);

        if (Path.IsPathRooted(relativePath) ||
            relativePath.Equals("..", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The generated storage path escapes the configured storage root.");
        }
    }

    private static DateTimeOffset? TryExtractDate(string? dateStr)
    {
        if (string.IsNullOrWhiteSpace(dateStr))
            return null;

        // Try various date formats
        var formats = new[]
        {
            "yyyy-MM-dd",
            "yyyy-MM-dd_HH",
            "yyyy-MM",
            "yyyyMMdd",
            "yyyyMMdd_HH"
        };

        foreach (var format in formats)
        {
            if (DateTime.TryParseExact(dateStr, format, null, System.Globalization.DateTimeStyles.None, out var dt))
                return new DateTimeOffset(dt, TimeSpan.Zero);
        }

        // Try generic parse as last resort
        if (DateTime.TryParse(dateStr[..Math.Min(10, dateStr.Length)], out var genericDt))
            return new DateTimeOffset(genericDt, TimeSpan.Zero);

        return null;
    }
}

/// <summary>
/// Metadata extracted from a storage file path.
/// </summary>
public sealed record ParsedPathMetadata(
    string Symbol,
    string EventType,
    string Source,
    DateTimeOffset? Date);
