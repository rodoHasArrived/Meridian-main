using System.Text.Json.Serialization;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained walk-forward reports.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RetainedWalkForwardReport))]
internal sealed partial class WalkForwardReportJsonContext : JsonSerializerContext;
