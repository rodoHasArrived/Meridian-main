using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

// The domain upper-cases a currency, which turns "GBp" (pence) into pounds. Every create and amendment
// reads the stated case here first.
public sealed partial class SecurityMasterService
{
    /// <summary>The code of a refusal for a minor-unit currency that has no accepted code.</summary>
    internal const string MinorUnitCurrencyCode = "SM_CURRENCY_MINOR_UNIT";

    private const string CurrencyTerm = "currency";

    /// <summary>
    /// The request with a stated pence currency under its accepted code. A refused code keeps its
    /// spelling, so the write that follows can still name and refuse it.
    /// </summary>
    internal static CreateSecurityRequest WithStatedCurrency(CreateSecurityRequest request)
        => request with { CommonTerms = ReadStatedCurrency(request.CommonTerms, out _) };

    private static JsonElement AdmitStatedCurrency(JsonElement commonTerms, string outcome)
    {
        var admitted = ReadStatedCurrency(commonTerms, out var refusal);
        return refusal is null
            ? admitted
            : throw new SecurityMasterWriteRefusedException($"{refusal} {outcome}.")
            {
                Code = MinorUnitCurrencyCode,
                AffectedFields = [$"{SecurityUndeclaredTerms.CommonPrefix}.{CurrencyTerm}"]
            };
    }

    /// <summary>A currency resubmitted exactly as stored asserts nothing new, so it is left alone.</summary>
    private static AmendSecurityTermsRequest AdmitStatedCurrency(AmendSecurityTermsRequest request, SecurityProjectionRecord current)
        => request.CommonTerms is JsonElement common && StatedCurrency(common) is { } stated && stated != current.Currency
            ? request with { CommonTerms = AdmitStatedCurrency(common, "Nothing was amended") }
            : request;

    private static JsonElement ReadStatedCurrency(JsonElement commonTerms, out string? refusal)
    {
        refusal = null;
        if (StatedCurrency(commonTerms) is not { } stated
            || !ProviderCurrencyCodes.TryNormalize(stated, out var code, out refusal)
            || code != ProviderCurrencyCodes.PenceSterling
            || stated == code)
        {
            return commonTerms;
        }

        var terms = JsonNode.Parse(commonTerms.GetRawText())!.AsObject();
        terms[CurrencyTerm] = code;
        return JsonSerializer.SerializeToElement(terms);
    }

    private static string? StatedCurrency(JsonElement commonTerms)
        => commonTerms.ValueKind == JsonValueKind.Object
            && commonTerms.TryGetProperty(CurrencyTerm, out var stated)
            && stated.ValueKind == JsonValueKind.String ? stated.GetString() : null;
}
