using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.Ledger;

namespace Meridian.Storage.DirectLending;

public sealed record DirectLendingEventWriteMetadata(
    Guid? CausationId,
    Guid? CorrelationId,
    Guid? CommandId,
    string? SourceSystem,
    bool ReplayFlag)
{
    public RemittanceFence? Remittance { get; init; }
}

/// <summary>
/// Loads direct lending projections and retains the event and state data used to rebuild them.
/// </summary>
public interface IDirectLendingStateStore
{
    Task<LoanContractDetailDto?> LoadContractProjectionAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<LoanTermsVersionDto>> LoadTermsVersionProjectionsAsync(Guid loanId, CancellationToken ct = default);

    Task<LoanServicingStateDto?> LoadServicingProjectionAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<DrawdownLotDto>> LoadDrawdownLotProjectionsAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<ServicingRevisionDto>> LoadServicingRevisionProjectionsAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<DailyAccrualEntryDto>> LoadAccrualEntryProjectionsAsync(Guid loanId, CancellationToken ct = default);

    Task<PersistedDirectLendingState?> LoadAsync(Guid loanId, CancellationToken ct = default);

    Task<IReadOnlyList<LoanEventLineageDto>> GetHistoryAsync(Guid loanId, CancellationToken ct = default);

    // Batch forms of the reads above. A loan that is not retained has no entry; a loan without
    // history has an empty list.
    Task<IReadOnlyDictionary<Guid, LoanContractDetailDto>> LoadContractProjectionsAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, LoanServicingStateDto>> LoadServicingProjectionsAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, PersistedDirectLendingState>> LoadManyAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<LoanEventLineageDto>>> GetHistoriesAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    /// <summary>
    /// Writes a rebuilt loan state and its projections. Fails with
    /// <see cref="DirectLendingErrorCode.ConcurrencyConflict"/>, changing nothing, when the store
    /// already holds a newer version than <paramref name="aggregateVersion"/>.
    /// </summary>
    Task SaveStateAsync(
        Guid loanId,
        long aggregateVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        CancellationToken ct = default);

    Task SaveAsync(
        Guid loanId,
        long expectedVersion,
        long nextVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        string eventType,
        int eventSchemaVersion,
        DateOnly? effectiveDate,
        JsonDocument payload,
        DirectLendingEventWriteMetadata metadata,
        DirectLendingPersistenceBatch? persistenceBatch,
        IReadOnlyList<LedgerJournalEntryWrite>? ledgerJournalEntries,
        Guid eventId,
        CancellationToken ct = default);
}

public sealed record PersistedDirectLendingState(
    Guid LoanId,
    long AggregateVersion,
    LoanContractDetailDto Contract,
    LoanServicingStateDto Servicing);
