using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Original UTF-8 JSON record retained with a source proposal. The raw digest authenticates the
/// exact retained text, while the provider event version may use a canonical content digest.
/// This companion is provenance, not economic terms or permission to accept or post an event.
/// </summary>
public sealed record CorporateActionRetainedSourceEvidenceDto(
    string ProviderEventType,
    string Schema,
    string RawPayloadJson,
    string RawPayloadSha256)
{
    public const string FinnhubStockActionsV1 = "finnhub-stock-actions-v1";

    /// <summary>Read-only projection. Replaying a proposal cannot substitute terms for the retained source.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CorporateActionReportedTermsDto? ReportedTerms
    {
        get
        {
            if (Schema != FinnhubStockActionsV1 || ProviderEventType is not ("dividend" or "split"))
                return null;

            using var document = JsonDocument.Parse(RawPayloadJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return ReadFinnhubTerms(document.RootElement, ProviderEventType == "dividend");
        }
    }

    /// <summary>Shared projection for acquisition and subsequent review of the original record.</summary>
    public static CorporateActionReportedTermsDto ReadFinnhubTerms(JsonElement row, bool dividend)
    {
        if (!row.TryGetProperty("symbol", out var symbol) || symbol.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(symbol.GetString()))
            throw new JsonException("Missing native symbol.");

        var nativeSymbol = symbol.GetString()!.Trim().ToUpperInvariant();
        if (!dividend)
            return new(nativeSymbol, null, null, null);

        DateOnly? declaration = null;
        if (row.TryGetProperty("declarationDate", out var field) && field.ValueKind != JsonValueKind.Null)
        {
            if (field.ValueKind != JsonValueKind.String)
                throw new JsonException("Invalid declaration date.");
            var text = field.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text))
                declaration = DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date : throw new JsonException("Invalid declaration date.");
        }

        return new(nativeSymbol, declaration, Amount("amount"), Amount("adjustedAmount"));

        decimal? Amount(string key)
        {
            if (!row.TryGetProperty(key, out var amount) || amount.ValueKind == JsonValueKind.Null)
                return null;
            return amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var number)
                ? number : throw new JsonException("Invalid distribution amount.");
        }
    }
}

/// <summary>A declaration date supplies no intraday publication time or accounting authority.</summary>
public sealed record CorporateActionReportedTermsDto(
    string NativeSymbol,
    DateOnly? DeclarationDate,
    decimal? OriginalAmount,
    decimal? AdjustedAmount);
