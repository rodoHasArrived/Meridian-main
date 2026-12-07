using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Defines servicer statement preview, import, batch inspection, and application operations.
/// </summary>
public interface IDirectLendingServicerStatementService
{
    Task<ServicerStatementPreviewDto> PreviewAsync(ServicerStatementImportRequestDto request, CancellationToken ct = default);

    Task<ServicerStatementImportResultDto> ImportAsync(ServicerStatementImportRequestDto request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default);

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
}
