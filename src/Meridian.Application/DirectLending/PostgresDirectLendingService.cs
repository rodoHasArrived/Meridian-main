using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Adapts durable direct-lending command and query services to the combined service contract.
/// </summary>
public sealed partial class PostgresDirectLendingService : IDirectLendingService, IDirectLendingBookEvidenceReader
{
    private readonly IDirectLendingCommandService _commandService;
    private readonly IDirectLendingQueryService _queryService;

    public PostgresDirectLendingService(
        IDirectLendingCommandService commandService,
        IDirectLendingQueryService queryService)
    {
        _commandService = commandService;
        _queryService = queryService;
    }

    internal PostgresDirectLendingQueryService StatementQueries => _queryService as PostgresDirectLendingQueryService
        ?? throw new InvalidOperationException("Servicer intake requires the read-only loan snapshot query.");

    public async Task<LoanContractDetailDto> CreateLoanAsync(CreateLoanRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccess(await _commandService.CreateLoanAsync(request, metadata, ct).ConfigureAwait(false));

    public Task<LoanContractDetailDto?> GetLoanAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetLoanAsync(loanId, ct);

    public Task<LoanContractDetailDto?> GetContractProjectionAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetContractProjectionAsync(loanId, ct);

    public Task<LoanAggregateSnapshotDto?> RebuildStateFromHistoryAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.RebuildStateFromHistoryAsync(loanId, ct);

    public Task<IReadOnlyList<LoanEventLineageDto>> GetHistoryAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetHistoryAsync(loanId, ct);

    public Task<IReadOnlyList<LoanTermsVersionDto>> GetTermsVersionsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetTermsVersionsAsync(loanId, ct);

    public Task<IReadOnlyList<LoanTermsVersionDto>> GetTermsVersionProjectionsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetTermsVersionProjectionsAsync(loanId, ct);

    public async Task<LoanContractDetailDto?> AmendTermsAsync(Guid loanId, AmendLoanTermsRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.AmendTermsAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanContractDetailDto?> ActivateLoanAsync(Guid loanId, ActivateLoanRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ActivateLoanAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public Task<LoanServicingStateDto?> GetServicingStateAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetServicingStateAsync(loanId, ct);

    public Task<LoanServicingStateDto?> GetServicingProjectionAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetServicingProjectionAsync(loanId, ct);

    public Task<IReadOnlyList<DrawdownLotDto>> GetDrawdownLotProjectionsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetDrawdownLotProjectionsAsync(loanId, ct);

    public Task<IReadOnlyList<ServicingRevisionDto>> GetServicingRevisionProjectionsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetServicingRevisionProjectionsAsync(loanId, ct);

    public Task<IReadOnlyList<DailyAccrualEntryDto>> GetAccrualEntryProjectionsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetAccrualEntryProjectionsAsync(loanId, ct);

    public async Task<LoanServicingStateDto?> BookDrawdownAsync(Guid loanId, BookDrawdownRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.BookDrawdownAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> ApplyRateResetAsync(Guid loanId, ApplyRateResetRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ApplyRateResetAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> ApplyPrincipalPaymentAsync(Guid loanId, ApplyPrincipalPaymentRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ApplyPrincipalPaymentAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<DailyAccrualEntryDto?> PostDailyAccrualAsync(Guid loanId, PostDailyAccrualRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.PostDailyAccrualAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> ApplyMixedPaymentAsync(Guid loanId, ApplyMixedPaymentRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ApplyMixedPaymentAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> AssessFeeAsync(Guid loanId, AssessFeeRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.AssessFeeAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> ApplyWriteOffAsync(Guid loanId, ApplyWriteOffRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ApplyWriteOffAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> ApplyUnappliedCashAsync(Guid loanId, ApplyUnappliedCashRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ApplyUnappliedCashAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> RefundUnappliedCashAsync(Guid loanId, RefundUnappliedCashRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.RefundUnappliedCashAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> ChargePrepaymentPenaltyAsync(Guid loanId, ChargePrepaymentPenaltyRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ChargePrepaymentPenaltyAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public Task<IReadOnlyList<CashTransactionDto>> GetCashTransactionsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetCashTransactionsAsync(loanId, ct);

    public Task<IReadOnlyList<PaymentAllocationDto>> GetPaymentAllocationsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetPaymentAllocationsAsync(loanId, ct);

    public Task<IReadOnlyList<FeeBalanceDto>> GetFeeBalancesAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetFeeBalancesAsync(loanId, ct);

    public async Task<ProjectionRunDto> RequestProjectionAsync(Guid loanId, DateOnly? projectionAsOf = null, CancellationToken ct = default, DirectLendingCommandMetadataDto? metadata = null)
        => DirectLendingServiceSupport.RequireSuccess(await _commandService.RequestProjectionAsync(loanId, projectionAsOf, metadata, ct).ConfigureAwait(false));

    public Task<IReadOnlyList<ProjectionRunDto>> GetProjectionsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetProjectionsAsync(loanId, ct);

    public Task<IReadOnlyList<ProjectedCashFlowDto>> GetProjectedCashFlowsAsync(Guid projectionRunId, CancellationToken ct = default)
        => _queryService.GetProjectedCashFlowsAsync(projectionRunId, ct);

    public Task<IReadOnlyList<JournalEntryDto>> GetJournalsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetJournalsAsync(loanId, ct);

    public async Task<JournalEntryDto?> PostJournalAsync(Guid journalEntryId, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.PostJournalAsync(journalEntryId, ct).ConfigureAwait(false));

    public async Task<ReconciliationRunDto?> ReconcileAsync(Guid loanId, CancellationToken ct = default, DirectLendingCommandMetadataDto? metadata = null)
        => DirectLendingServiceSupport.RequireSuccess(await _commandService.ReconcileAsync(loanId, metadata, ct).ConfigureAwait(false));

    public async Task<ReconciliationRunDto?> ReconcileAsync(Guid loanId, ReconcileLoanRequest request, CancellationToken ct = default, DirectLendingCommandMetadataDto? metadata = null)
        => DirectLendingServiceSupport.RequireSuccess(await _commandService.ReconcileAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public Task<IReadOnlyList<ReconciliationRunDto>> GetReconciliationRunsAsync(Guid loanId, CancellationToken ct = default)
        => _queryService.GetReconciliationRunsAsync(loanId, ct);

    public Task<IReadOnlyList<ReconciliationResultDto>> GetReconciliationResultsAsync(Guid reconciliationRunId, CancellationToken ct = default)
        => _queryService.GetReconciliationResultsAsync(reconciliationRunId, ct);

    public Task<IReadOnlyList<ReconciliationExceptionDto>> GetReconciliationExceptionsAsync(CancellationToken ct = default)
        => _queryService.GetReconciliationExceptionsAsync(ct);

    public Task<ReconciliationExceptionDto?> ResolveReconciliationExceptionAsync(Guid exceptionId, ResolveReconciliationExceptionRequest request, CancellationToken ct = default)
        => _queryService.ResolveReconciliationExceptionAsync(exceptionId, request, ct);

    public async Task<ServicerReportBatchDto> CreateServicerReportBatchAsync(CreateServicerReportBatchRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccess(await _commandService.CreateServicerReportBatchAsync(request, metadata, ct).ConfigureAwait(false));

    public Task<ServicerReportBatchDto?> GetServicerReportBatchAsync(Guid batchId, CancellationToken ct = default)
        => _queryService.GetServicerReportBatchAsync(batchId, ct);

    public Task<IReadOnlyList<ServicerPositionReportLineDto>> GetServicerPositionLinesAsync(Guid batchId, CancellationToken ct = default)
        => _queryService.GetServicerPositionLinesAsync(batchId, ct);

    public Task<IReadOnlyList<ServicerTransactionReportLineDto>> GetServicerTransactionLinesAsync(Guid batchId, CancellationToken ct = default)
        => _queryService.GetServicerTransactionLinesAsync(batchId, ct);

    public Task<IReadOnlyList<RebuildCheckpointDto>> GetRebuildCheckpointsAsync(CancellationToken ct = default)
        => _queryService.GetRebuildCheckpointsAsync(ct);

    public async Task<IReadOnlyList<LoanAggregateSnapshotDto>> RebuildAllAsync(CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccess(await _commandService.RebuildAllAsync(ct).ConfigureAwait(false));

    public Task<LoanPortfolioSummaryDto> GetPortfolioSummaryAsync(CancellationToken ct = default)
        => _queryService.GetPortfolioSummaryAsync(ct);

    public Task<IReadOnlyDictionary<Guid, LoanOperationsEvidence>> ReadOperationsEvidenceAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
        => _queryService.ReadOperationsEvidenceAsync(loanIds, ct);

    public Task<IReadOnlyDictionary<Guid, LoanObligationEvidence>> ReadObligationEvidenceAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
        => _queryService.ReadObligationEvidenceAsync(loanIds, ct);

    public async Task<LoanServicingStateDto?> AddCollateralAsync(Guid loanId, AddCollateralRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.AddCollateralAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> RemoveCollateralAsync(Guid loanId, RemoveCollateralRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.RemoveCollateralAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> UpdateCollateralValueAsync(Guid loanId, UpdateCollateralValueRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.UpdateCollateralValueAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<CollateralDto>> GetCollateralAsync(Guid loanId, CancellationToken ct = default)
    {
        var servicing = await _queryService.GetServicingStateAsync(loanId, ct).ConfigureAwait(false);
        return servicing?.Collateral ?? [];
    }

    public async Task<LoanServicingStateDto?> TransitionLoanStatusAsync(Guid loanId, TransitionLoanStatusRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.TransitionLoanStatusAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<DirectLendingIndexFixingDto?> RecordIndexFixingAsync(RecordIndexFixingRequest request, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccess(await _commandService.RecordIndexFixingAsync(request, ct).ConfigureAwait(false));

    public Task<IReadOnlyList<DirectLendingIndexFixingDto>> GetIndexFixingsAsync(string? indexName = null, DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default)
        => _commandService.GetIndexFixingsAsync(indexName, from, to, ct);

    public async Task<LoanServicingStateDto?> ApplyScheduledRateResetAsync(Guid loanId, ApplyScheduledRateResetRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.ApplyScheduledRateResetAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> CapitalizePikAsync(Guid loanId, CapitalizePikRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.CapitalizePikAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public Task<LoanServicingSchedulePreviewDto?> GetServicingSchedulePreviewAsync(Guid loanId, DateOnly from, DateOnly to, CancellationToken ct = default)
        => _commandService.GetServicingSchedulePreviewAsync(loanId, from, to, ct);

    public async Task<LoanServicingStateDto?> TogglePikAsync(Guid loanId, TogglePikRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.TogglePikAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanContractDetailDto?> RestructureLoanAsync(Guid loanId, RestructureLoanRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.RestructureLoanAsync(loanId, request, metadata, ct).ConfigureAwait(false));

    public async Task<LoanServicingStateDto?> AmortizeDiscountPremiumAsync(Guid loanId, AmortizeDiscountPremiumRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => DirectLendingServiceSupport.RequireSuccessOrNotFound(await _commandService.AmortizeDiscountPremiumAsync(loanId, request, metadata, ct).ConfigureAwait(false));
}

