using System.Text.Json.Serialization;
using Meridian.Strategies.Interfaces;

namespace Meridian.Strategies.Serialization;

/// <summary>Source-generated JSON context for retained thesis events.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StoredInvestmentThesisEvent))]
internal sealed partial class InvestmentThesisJsonContext : JsonSerializerContext
{
}
