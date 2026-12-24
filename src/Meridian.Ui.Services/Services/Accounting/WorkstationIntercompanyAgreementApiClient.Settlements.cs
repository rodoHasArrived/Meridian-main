using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Services.Services.Accounting;

public partial interface IWorkstationIntercompanyAgreementApiClient
{
    /// <summary>Settlement instructions of one approved accounting profile visible to the caller (ADR-039).</summary>
    Task<ApiResponse<IReadOnlyList<IntercompanySettlementInstructionDto>>> GetSettlementsAsync(Guid accountingArrangementId, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IReadOnlyList<IntercompanySettlementInstructionDto>>.Fail("Intercompany settlement is unavailable.", 503));
    /// <summary>Proposes settling part or all of the confirmed balance the operator saw.</summary>
    Task<ApiResponse<IntercompanySettlementInstructionDto>> ProposeSettlementAsync(ProposeIntercompanySettlementRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanySettlementInstructionDto>.Fail("Intercompany settlement is unavailable.", 503));
    /// <summary>Approves, rejects or cancels the exact retained version; approval reports the drafts prepared for the caller's sides.</summary>
    Task<ApiResponse<IntercompanySettlementActionResultDto>> ActOnSettlementAsync(Guid instructionId, IntercompanySettlementActionRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanySettlementActionResultDto>.Fail("Intercompany settlement is unavailable.", 503));
    /// <summary>Prepares the approved settlement's drafts for the sides the caller holds. Nothing is posted.</summary>
    Task<ApiResponse<IntercompanySettlementDraftResultDto>> PrepareSettlementDraftsAsync(Guid instructionId, CreateIntercompanySettlementDraftsRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IntercompanySettlementDraftResultDto>.Fail("Intercompany settlement is unavailable.", 503));
}

public sealed partial class WorkstationIntercompanyAgreementApiClient
{
    public async Task<ApiResponse<IReadOnlyList<IntercompanySettlementInstructionDto>>> GetSettlementsAsync(Guid accountingArrangementId, CancellationToken ct = default)
    {
        var transport = await apiClient.GetWithResponseAsync<JsonDocument>(
            $"{UiApiRoutes.IntercompanySettlements}?accountingArrangementId={accountingArrangementId:D}", ct).ConfigureAwait(false);
        var response = DecodeSettlement(transport, context => context.IReadOnlyListIntercompanySettlementInstructionDto);
        return response.Success && response.Data!.Any(item => item.AccountingArrangementId != accountingArrangementId)
            ? ApiResponse<IReadOnlyList<IntercompanySettlementInstructionDto>>.Fail("The settlement list belongs to a different accounting profile.", 502)
            : response;
    }

    public async Task<ApiResponse<IntercompanySettlementInstructionDto>> ProposeSettlementAsync(ProposeIntercompanySettlementRequest request, CancellationToken ct = default)
    {
        var transport = await apiClient.PostWithResponseAsync<JsonDocument>(UiApiRoutes.IntercompanySettlements, request, ct).ConfigureAwait(false);
        var response = DecodeSettlement(transport, context => context.IntercompanySettlementInstructionDto);
        return response.Success && (response.Data!.ConfirmationId != request.ConfirmationId || response.Data.Amount != request.Amount
            || response.Data.Events.All(item => item.RequestId != request.RequestId))
            ? ApiResponse<IntercompanySettlementInstructionDto>.Fail("The settlement response does not record this proposal.", 502)
            : response;
    }

    public async Task<ApiResponse<IntercompanySettlementActionResultDto>> ActOnSettlementAsync(Guid instructionId, IntercompanySettlementActionRequest request, CancellationToken ct = default)
    {
        var transport = await apiClient.PostWithResponseAsync<JsonDocument>(Route(UiApiRoutes.IntercompanySettlementActions, instructionId), request, ct).ConfigureAwait(false);
        var response = DecodeSettlement(transport, context => context.IntercompanySettlementActionResultDto);
        return response.Success && (response.Data!.Instruction.InstructionId != instructionId
            || response.Data.Instruction.Events.All(item => item.RequestId != request.RequestId))
            ? ApiResponse<IntercompanySettlementActionResultDto>.Fail("The settlement response does not record this request.", 502)
            : response;
    }

    public async Task<ApiResponse<IntercompanySettlementDraftResultDto>> PrepareSettlementDraftsAsync(Guid instructionId, CreateIntercompanySettlementDraftsRequest request,
        CancellationToken ct = default)
    {
        var transport = await apiClient.PostWithResponseAsync<JsonDocument>(Route(UiApiRoutes.IntercompanySettlementDrafts, instructionId), request, ct).ConfigureAwait(false);
        var response = DecodeSettlement(transport, context => context.IntercompanySettlementDraftResultDto);
        return response.Success && response.Data!.InstructionId != instructionId
            ? ApiResponse<IntercompanySettlementDraftResultDto>.Fail("The draft response belongs to a different settlement.", 502)
            : response;
    }

    private static string Route(string template, Guid instructionId) => template.Replace("{instructionId:guid}", instructionId.ToString("D"), StringComparison.Ordinal);

    // Amounts travel as exact decimal strings; they are read back without a binary floating-point round trip.
    private static ApiResponse<T> DecodeSettlement<T>(ApiResponse<JsonDocument> transport,
        Func<IntercompanySettlementJsonContext, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>> type) where T : class
    {
        if (!transport.Success || transport.Data is null)
            return ApiResponse<T>.Fail(transport.ErrorMessage ?? "Intercompany settlement is unavailable.", transport.StatusCode, transport.IsConnectionError);
        using var document = transport.Data;
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowReadingFromString };
            return document.RootElement.Deserialize(type(new IntercompanySettlementJsonContext(options))) is { } decoded
                ? ApiResponse<T>.Ok(decoded, transport.StatusCode)
                : ApiResponse<T>.Fail("Intercompany settlement returned no record.", 502);
        }
        catch (JsonException)
        { return ApiResponse<T>.Fail("Intercompany settlement returned invalid exact-decimal JSON.", 502); }
    }
}
