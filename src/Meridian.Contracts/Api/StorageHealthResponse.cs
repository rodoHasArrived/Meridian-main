using System.Text.Json.Serialization;

namespace Meridian.Contracts.Api;

/// <summary>
/// Response for <c>GET /api/health/storage</c>, shared by the host endpoint and the desktop
/// client so the two cannot drift apart.
/// </summary>
/// <remarks>
/// <see cref="TotalBytes"/> and <see cref="FileCount"/> describe the data under the storage root
/// (from a scan reused for up to a minute; <see cref="UsageAsOf"/> says when it ran). The
/// <c>disk*</c> fields describe the volume that holds the root, from the host's disk-space
/// probe; they are null when the host has no probe or it has no reading for that volume.
/// </remarks>
public sealed class StorageHealthResponse
{
    [JsonPropertyName("rootPath")]
    public string RootPath { get; set; } = string.Empty;

    [JsonPropertyName("exists")]
    public bool Exists { get; set; }

    /// <summary>Bytes stored under the data root (not the size of the volume).</summary>
    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    /// <summary>Number of files under the data root.</summary>
    [JsonPropertyName("fileCount")]
    public int FileCount { get; set; }

    /// <summary>When the scan behind <see cref="TotalBytes"/> and <see cref="FileCount"/> ran; null when the root does not exist.</summary>
    [JsonPropertyName("usageAsOf")]
    public DateTimeOffset? UsageAsOf { get; set; }

    [JsonPropertyName("namingConvention")]
    public string NamingConvention { get; set; } = string.Empty;

    [JsonPropertyName("compressionEnabled")]
    public bool CompressionEnabled { get; set; }

    /// <summary>Size of the volume that holds the data root.</summary>
    [JsonPropertyName("diskTotalBytes")]
    public long? DiskTotalBytes { get; set; }

    /// <summary>Free space available to the host process on that volume.</summary>
    [JsonPropertyName("diskAvailableBytes")]
    public long? DiskAvailableBytes { get; set; }

    /// <summary>Share of that volume in use, 0–100.</summary>
    [JsonPropertyName("diskUsedPercent")]
    public double? DiskUsedPercent { get; set; }

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; }
}

/// <summary>Source-generated JSON metadata for <see cref="StorageHealthResponse"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StorageHealthResponse))]
public sealed partial class StorageHealthJsonContext : JsonSerializerContext;
