using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Services.Services.Accounting;

/// <summary>The amendment and renewal workflow (ADR-036) over the shared routes the browser uses.</summary>
public partial interface IWorkstationIntercompanyAgreementApiClient
{
    Task<ApiResponse<IntercompanyAgreementProposalChangesDto>> GetProposalChangesAsync(Guid agreementId, Guid proposalId, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanyAgreementProposalChangesDto>.Fail("Proposal changes are unavailable.", 503));
    Task<ApiResponse<IntercompanyProfileRepinResultDto>> DraftProfileRepinsAsync(Guid agreementId, DraftIntercompanyProfileRepinsRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanyProfileRepinResultDto>.Fail("Profile re-pinning is unavailable.", 503));
    Task<ApiResponse<IntercompanyObligationHorizonDto>> GetObligationHorizonAsync(CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanyObligationHorizonDto>.Fail("The obligation horizon setting is unavailable.", 503));
    Task<ApiResponse<IntercompanyObligationHorizonSettingDto>> ProposeObligationHorizonAsync(ProposeIntercompanyObligationHorizonRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanyObligationHorizonSettingDto>.Fail("The obligation horizon setting is unavailable.", 503));
    Task<ApiResponse<IntercompanyObligationHorizonSettingDto>> DecideObligationHorizonAsync(Guid settingId, DecideIntercompanyObligationHorizonRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanyObligationHorizonSettingDto>.Fail("The obligation horizon setting is unavailable.", 503));
}

public sealed partial class WorkstationIntercompanyAgreementApiClient
{
    private const string AgreementRoute = "/api/fund-structure/intercompany-agreements";
    private const string HorizonRoute = "/api/ledger/intercompany/obligation-horizon";

    public async Task<ApiResponse<IntercompanyAgreementProposalChangesDto>> GetProposalChangesAsync(Guid agreementId, Guid proposalId, CancellationToken ct = default)
    {
        var response = await apiClient.GetWithResponseAsync<IntercompanyAgreementProposalChangesDto>(
            $"{AgreementRoute}/{agreementId:D}/proposals/{proposalId:D}/changes", ct).ConfigureAwait(false);
        return response.Success && (response.Data is not { } changes || changes.AgreementId != agreementId || changes.ProposalId != proposalId)
            ? ApiResponse<IntercompanyAgreementProposalChangesDto>.Fail("The changes belong to a different proposal.", 502) : response;
    }

    public async Task<ApiResponse<IntercompanyProfileRepinResultDto>> DraftProfileRepinsAsync(Guid agreementId, DraftIntercompanyProfileRepinsRequest request, CancellationToken ct = default)
    {
        var response = await apiClient.PostWithResponseAsync<IntercompanyProfileRepinResultDto>(
            $"{AgreementRoute}/{agreementId:D}/profile-repins", request, ct).ConfigureAwait(false);
        return response.Success && (response.Data is not { } result || result.AgreementId != agreementId || result.AgreementVersion != request.AgreementVersion)
            ? ApiResponse<IntercompanyProfileRepinResultDto>.Fail("The re-pin result belongs to a different agreement version.", 502) : response;
    }

    public Task<ApiResponse<IntercompanyObligationHorizonDto>> GetObligationHorizonAsync(CancellationToken ct = default)
        => apiClient.GetWithResponseAsync<IntercompanyObligationHorizonDto>(HorizonRoute, ct);

    public async Task<ApiResponse<IntercompanyObligationHorizonSettingDto>> ProposeObligationHorizonAsync(ProposeIntercompanyObligationHorizonRequest request, CancellationToken ct = default)
        => Recorded(await apiClient.PostWithResponseAsync<IntercompanyObligationHorizonSettingDto>(HorizonRoute, request, ct).ConfigureAwait(false), request.RequestId);

    public async Task<ApiResponse<IntercompanyObligationHorizonSettingDto>> DecideObligationHorizonAsync(Guid settingId, DecideIntercompanyObligationHorizonRequest request, CancellationToken ct = default)
    {
        var response = Recorded(await apiClient.PostWithResponseAsync<IntercompanyObligationHorizonSettingDto>(
            $"{HorizonRoute}/{settingId:D}/decisions", request, ct).ConfigureAwait(false), request.RequestId);
        return response.Success && response.Data!.SettingId != settingId
            ? ApiResponse<IntercompanyObligationHorizonSettingDto>.Fail("The server returned a different horizon setting.", 502) : response;
    }

    private static ApiResponse<IntercompanyObligationHorizonSettingDto> Recorded(ApiResponse<IntercompanyObligationHorizonSettingDto> response, Guid requestId)
        => response.Success && (response.Data is not { } setting || setting.Events.All(step => step.RequestId != requestId))
            ? ApiResponse<IntercompanyObligationHorizonSettingDto>.Fail("The horizon response does not record this request.", 502) : response;
}
