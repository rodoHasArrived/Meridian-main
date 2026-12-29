using System.Text.Json.Serialization;
using Meridian.Strategies.Interfaces;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained deployment draft events.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StoredStrategyDeploymentDraftEvent))]
internal sealed partial class StrategyDeploymentDraftJsonContext : JsonSerializerContext
{
}
