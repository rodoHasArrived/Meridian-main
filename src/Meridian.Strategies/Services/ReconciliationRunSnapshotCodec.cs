using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>Both stores detach nested mutable collections at the same serialization boundary.</summary>
internal static class ReconciliationRunSnapshotCodec
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static ReconciliationRunDetail Copy(ReconciliationRunDetail detail)
        => JsonSerializer.Deserialize<ReconciliationRunDetail>(JsonSerializer.SerializeToUtf8Bytes(detail, Options), Options)
            ?? throw new InvalidDataException("The reconciliation detail did not round-trip.");
}
