using System.Text.Json.Serialization;
using Meridian.Contracts.Backfill;

namespace Meridian.Storage.Backfill;

/// <summary>
/// Storage-owned ADR-014 source-generated serialization context for persisted backfill status
/// and checkpoint sidecars. Keeps checkpoint persistence on the high-performance JSON path.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(BackfillResult))]
[JsonSerializable(typeof(RetainedBackfillResult))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, long>))]
[JsonSerializable(typeof(BackfillCoverageDocument))]
[JsonSerializable(typeof(BackfillBatchRevision))]
[JsonSerializable(typeof(SeriesDownloadPart))]
[JsonSerializable(typeof(StreamingReconciliationReport))]
internal sealed partial class BackfillStatusStoreJsonContext : JsonSerializerContext;
