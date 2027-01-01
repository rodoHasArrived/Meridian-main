using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Shared.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LedgerMonthCloseEvidenceDto))]
internal sealed partial class MonthCloseEvidenceJsonContext : JsonSerializerContext;
