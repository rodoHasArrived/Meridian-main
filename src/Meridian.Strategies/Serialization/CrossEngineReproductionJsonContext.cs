using System.Text.Json.Serialization;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained cross-engine reproduction records.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StrategyRunCrossEngineReproduction))]
internal sealed partial class CrossEngineReproductionJsonContext : JsonSerializerContext
{
}
