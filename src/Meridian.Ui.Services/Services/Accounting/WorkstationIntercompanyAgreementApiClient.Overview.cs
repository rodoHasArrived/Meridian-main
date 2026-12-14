using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Services.Services.Accounting;

public partial interface IWorkstationIntercompanyAgreementApiClient
{
    /// <summary>Read-only overview of one agreement across both parties' books.</summary>
    Task<ApiResponse<IntercompanyAgreementOverviewDto>> GetAgreementOverviewAsync(Guid agreementId, DateOnly asOf,
        Guid? ledgerBookId = null, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanyAgreementOverviewDto>.Fail("The agreement overview is unavailable.", 503));
}

public sealed partial class WorkstationIntercompanyAgreementApiClient
{
    public async Task<ApiResponse<IntercompanyAgreementOverviewDto>> GetAgreementOverviewAsync(Guid agreementId, DateOnly asOf,
        Guid? ledgerBookId = null, CancellationToken ct = default)
    {
        var url = BuildAgreementOverviewUrl(agreementId, asOf, ledgerBookId);
        var transport = await apiClient.GetWithResponseAsync<JsonDocument>(url, ct).ConfigureAwait(false);
        if (!transport.Success || transport.Data is null)
            return ApiResponse<IntercompanyAgreementOverviewDto>.Fail(transport.ErrorMessage ?? "The agreement overview is unavailable.",
                transport.StatusCode, transport.IsConnectionError);
        using var document = transport.Data;
        IntercompanyAgreementOverviewDto? decoded;
        try
        {
            // Balances travel as exact decimal strings; never round them on the way in.
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };
            decoded = document.RootElement.Deserialize(new IntercompanyAgreementOverviewJsonContext(options).IntercompanyAgreementOverviewDto);
        }
        catch (JsonException)
        { return ApiResponse<IntercompanyAgreementOverviewDto>.Fail("The overview returned invalid exact-decimal JSON.", 502); }
        if (decoded is null)
            return ApiResponse<IntercompanyAgreementOverviewDto>.Fail("The overview returned no content.", 502);
        if (decoded.Header.AgreementId != agreementId || decoded.Header.AsOf != asOf
            || ledgerBookId is { } book && decoded.Books.Any(b => b.LedgerBookId != book))
            return ApiResponse<IntercompanyAgreementOverviewDto>.Fail("The overview belongs to a different agreement, book or date.", 502);
        return ApiResponse<IntercompanyAgreementOverviewDto>.Ok(decoded, transport.StatusCode);
    }

    internal static string BuildAgreementOverviewUrl(Guid agreementId, DateOnly asOf, Guid? ledgerBookId)
    {
        var url = $"{UiApiRoutes.IntercompanyAgreements}/{agreementId:D}/overview?asOf={asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        return ledgerBookId is { } book ? url + $"&ledgerBookId={book:D}" : url;
    }
}
