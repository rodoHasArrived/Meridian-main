using System.Text.Json.Serialization;

namespace Meridian.Audit.Compliance;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AccessReviewRecord))]
internal sealed partial class AccessReviewJsonContext : JsonSerializerContext;
