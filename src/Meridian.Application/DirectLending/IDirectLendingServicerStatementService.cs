using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Defines servicer statement preview, import, batch inspection, and application operations.
/// </summary>
public interface IDirectLendingServicerStatementService
{
    Task<ServicerStatementPreviewDto> PreviewAsync(ServicerStatementImportRequestDto request, CancellationToken ct = default);

    Task<ServicerStatementImportResultDto> ImportAsync(ServicerStatementImportRequestDto request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default);

    /// <summary>Null means a direct report with no statement ownership record.</summary>
    Task<bool?> CanReadReportAsync(Guid batchId, CancellationToken ct = default);

    Task<ServicerStatementPreviewDto?> GetBatchAsync(Guid batchId, CancellationToken ct = default);

    Task<IReadOnlyList<ServicerStatementRowDto>> GetRowsAsync(Guid batchId, CancellationToken ct = default);

    Task<IReadOnlyList<ServicerStatementPreviewDto>> ListBatchesAsync(CancellationToken ct = default);

    Task<ServicerStatementApplyResultDto> ApplyAsync(Guid batchId, ServicerStatementApplyRequestDto request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default);

    /// <summary>The servicer loan numbers imported rows have established, each with the row that established it.</summary>
    Task<IReadOnlyList<ServicerLoanNumberDto>> ListServicerLoanNumbersAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ServicerLoanNumberDto>>([]);

    /// <summary>
    /// Forgets a servicer loan number that was established for the wrong loan. The next imported
    /// row that carries the number establishes it again. Returns false when it was not retained.
    /// </summary>
    Task<bool> RemoveServicerLoanNumberAsync(string servicerName, string servicerLoanNumber, CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Records what an operator found for a row whose application was started and has no recorded
    /// outcome: that the loan shows the payment (the row becomes applied) or does not (the row can
    /// be applied again). Sends nothing to loan servicing. Returns the batch, or <c>null</c> when
    /// the row has no open attempt.
    /// </summary>
    Task<ServicerStatementPreviewDto?> ResolveApplyOutcomeAsync(
        Guid batchId, string rowId, bool wasApplied, string resolvedBy, string note, CancellationToken ct = default,
        Guid? attemptId = null, long? expectedVersion = null, string? evidence = null)
        => Task.FromResult<ServicerStatementPreviewDto?>(null);

    Task<IReadOnlyList<ServicerRemittanceReviewDto>> ListReviewsAsync(CancellationToken ct = default);

    Task<ServicerRemittanceReviewDto?> GetReviewAsync(Guid reviewId, CancellationToken ct = default);

    Task<ServicerStatementImportResultDto?> ReviewAsync(
        Guid reviewId, ServicerRemittanceReviewRequestDto request, string actor, CancellationToken ct = default);
}
