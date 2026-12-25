using System.Text.Json.Serialization;
using Meridian.Ui.Shared.Services;

namespace Meridian.Ui.Shared.Serialization;

/// <summary>Not indented: each retained loan record must be exactly one line.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(MarginLoanObservation))]
internal sealed partial class MarginLoanHistoryJsonContext : JsonSerializerContext;
