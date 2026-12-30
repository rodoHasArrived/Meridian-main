using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows;

/// <summary>Readable-before-writable companion. Legacy document residue never activates a contract.</summary>
public static class SecurityContractualCashFlowTerms
{
    public const string Key = "cashFlowContract";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static bool IsDeclared(string assetClass, JsonElement payload)
        => Declaration(assetClass, payload) is not false;

    // Null means an ambiguous declaration. Scalar consumers must still refuse it.
    private static bool? Declaration(string assetClass, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || SecurityAssetTermsSchema.Field(assetClass, Key) is not { } field
            || !SecurityVersionedTerms.Decoding(assetClass, payload, writeMode: false).Decodes(field))
            return false;

        var seen = false;
        foreach (var member in payload.EnumerateObject())
        {
            if (!member.Name.Equals(Key, StringComparison.OrdinalIgnoreCase))
                continue;
            if (seen || member.Name != Key)
                return null;
            seen = true;
        }
        return seen && SecurityAssetTermsSchema.IsPopulatedTermValue(payload.GetProperty(Key));
    }

    public static ContractualCashFlowContract? Read(SecurityDetailDto security)
    {
        SecurityTermsEnvelope.EnsureReadableAsAssetSpecificTerms(security.AssetClass, security.AssetSpecificTerms);
        var declared = Declaration(security.AssetClass, security.AssetSpecificTerms)
            ?? throw new JsonException("Ambiguous or incorrectly cased cashFlowContract.");
        if (!declared)
            return null;
        var block = security.AssetSpecificTerms.GetProperty(Key);
        var contract = block.Deserialize<ContractualCashFlowContract>(Json)
            ?? throw new JsonException("Declared cashFlowContract must contain a versioned contract.");
        if (contract.Version != 1)
            throw new JsonException("Unsupported cashFlowContract version.");
        if (!string.Equals(contract.Currency, security.Currency, StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Contract companion currency differs from the security currency.");
        return contract;
    }
}
