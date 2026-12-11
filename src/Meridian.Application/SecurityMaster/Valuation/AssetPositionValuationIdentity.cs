using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;

namespace Meridian.Application.SecurityMaster.Valuation;

/// <summary>Stable identity over the exact scope, inputs, results and unavailable evidence.</summary>
public static class AssetPositionValuationIdentity
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString
    };

    public static string Compute(AssetPositionMarketValuationDto result)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(result with { CalculationId = null }, JsonOptions));

    public static bool IsValid(AssetPositionMarketValuationDto result)
        => result.CalculationId is { Length: 64 } identity && identity.All(char.IsAsciiHexDigitLower)
            && Sha256Digest.FixedEquals(identity, Compute(result));
}
