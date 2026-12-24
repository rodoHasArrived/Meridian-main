using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained run observations.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StrategyRunObservationDto))]
internal sealed partial class StrategyRunObservationJsonContext : JsonSerializerContext
{
}
