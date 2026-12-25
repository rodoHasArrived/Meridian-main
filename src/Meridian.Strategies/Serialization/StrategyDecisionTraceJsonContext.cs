using System.Text.Json.Serialization;
using Meridian.Strategies.Interfaces;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained strategy decision traces.</summary>
/// <remarks>
/// Named floating-point literals are allowed because a decision reason's weight is a double that a
/// strategy may compute (a NaN score); without them one such reason would make the whole record
/// unserializable and stop the run's trace.
/// </remarks>
[JsonSourceGenerationOptions(
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(StoredStrategyDecisionTrace))]
internal sealed partial class StrategyDecisionTraceJsonContext : JsonSerializerContext
{
}
