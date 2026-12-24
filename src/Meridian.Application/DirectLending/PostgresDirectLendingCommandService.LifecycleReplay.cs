using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;
using Npgsql;

namespace Meridian.Application.DirectLending;

public sealed partial class PostgresDirectLendingCommandService
{
    private async Task<DirectLendingCommandResult<LoanContractDetailDto>?> TryReplayCommittedContractCommandAsync(
        Guid loanId, string eventType, object request, DirectLendingCommandMetadataDto? metadata, CancellationToken ct)
    {
        if (metadata?.CommandId is not Guid commandId || commandId == Guid.Empty)
            return null;

        var history = await _queryService.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var retained = history.Where(entry => entry.CommandId == commandId).ToArray();
        if (retained.Length == 0)
            return null;
        if (metadata.Remittance is not null || retained.Any(entry => entry.EventType != eventType ||
            !DirectLendingServiceSupport.LifecycleRequestMatches(loanId, entry, request)))
            return DirectLendingCommandResult<LoanContractDetailDto>.Failure(DirectLendingErrorCode.Conflict,
                $"Direct lending command id {commandId} was already used for a different mutation on loan {loanId}.");

        var committed = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return committed is not null
            ? DirectLendingCommandResult<LoanContractDetailDto>.Success(committed.Contract)
            : DirectLendingCommandResult<LoanContractDetailDto>.Failure(DirectLendingErrorCode.Conflict,
                "The committed contract state is unavailable; retry after recovery.");
    }

    private async Task<DirectLendingCommandResult<LoanContractDetailDto>> SaveContractCommandAsync(
        Guid loanId, PersistedDirectLendingState previous, LoanContractDetailDto contract,
        LoanServicingStateDto servicing, string eventType, DateOnly? effectiveDate, JsonDocument payload,
        object request, DirectLendingCommandMetadataDto? metadata, CancellationToken ct)
    {
        try
        {
            await SaveAsync(loanId, previous.AggregateVersion, previous.AggregateVersion + 1,
                contract, servicing, eventType, effectiveDate, payload, metadata, ct, null).ConfigureAwait(false);
            return DirectLendingCommandResult<LoanContractDetailDto>.Success(contract);
        }
        catch (Exception ex) when (IsRetainedCommandPersistenceRace(ex))
        {
            var replay = await TryReplayCommittedContractCommandAsync(loanId, eventType, request, metadata, ct).ConfigureAwait(false);
            if (replay is not null)
                return replay;
            throw;
        }
    }

    private async Task<DirectLendingCommandResult<LoanServicingStateDto>?> TryReplayCommittedLifecycleCommandAsync(
        Guid loanId,
        string eventType,
        object request,
        DirectLendingCommandMetadataDto? metadata,
        CancellationToken ct)
    {
        if (metadata?.CommandId is not Guid commandId || commandId == Guid.Empty)
            return null;

        var history = await _queryService.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var retained = history.Where(entry => entry.CommandId == commandId).ToArray();
        if (retained.Length == 0)
            return null;
        if (retained.Any(entry => entry.EventType != eventType ||
            !DirectLendingServiceSupport.LifecycleRequestMatches(loanId, entry, request)))
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Conflict,
                $"Direct lending command id {commandId} was already used for a different mutation on loan {loanId}.");

        // A retained fee command alone cannot prove that this remittance owns the event.
        if (metadata.Remittance is { } claim &&
            (_stateStore is not IServicerRemittanceStore database ||
             !(await database.LoadRemittanceStateAsync(ct).ConfigureAwait(false)).Receipts.Any(receipt =>
                receipt.Fence == claim && receipt.LoanId == loanId && receipt.CommandId == commandId
                && retained.Any(entry => entry.EventId == receipt.EventId))))
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Conflict,
                "The retained command does not match this remittance authorization.");

        var committed = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return committed is not null
            ? DirectLendingCommandResult<LoanServicingStateDto>.Success(committed.Servicing)
            : DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Conflict,
                "The committed lifecycle state is unavailable; retry after recovery.");
    }

    private async Task<DirectLendingCommandResult<LoanServicingStateDto>> SaveLifecycleCommandAsync(
        Guid loanId,
        PersistedDirectLendingState previous,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        string eventType,
        DateOnly? effectiveDate,
        JsonDocument payload,
        object request,
        DirectLendingCommandMetadataDto? metadata,
        CancellationToken ct,
        DirectLendingPersistenceBatch? persistenceBatch = null)
    {
        try
        {
            await SaveAsync(loanId, previous.AggregateVersion, previous.AggregateVersion + 1,
                contract, servicing, eventType, effectiveDate, payload, metadata, ct, persistenceBatch).ConfigureAwait(false);
            return DirectLendingCommandResult<LoanServicingStateDto>.Success(servicing);
        }
        catch (Exception ex) when (IsRetainedCommandPersistenceRace(ex))
        {
            // A concurrent retry can have computed a different revision receipt before the first
            // request committed. Resolve only the identical retained request; never relax the
            // state store's full-payload comparison or alter the already committed evidence.
            var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, eventType, request, metadata, ct).ConfigureAwait(false);
            if (replay is not null)
                return replay;
            throw;
        }
    }

    /// <summary>
    /// Two callers can both find a loan ID unused and then race to insert it. The loser gets the
    /// refusal it would have had by arriving later, but only once the winning loan is readable.
    /// </summary>
    private async Task<bool> LostCreationRaceAsync(Exception exception, Guid loanId, CancellationToken ct) =>
        (IsRetainedCommandPersistenceRace(exception)
            || exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        && await _stateStore.LoadAsync(loanId, ct).ConfigureAwait(false) is not null;

    private static DirectLendingCommandResult<LoanContractDetailDto> LoanAlreadyExists(Guid loanId) =>
        DirectLendingCommandResult<LoanContractDetailDto>.Failure(DirectLendingErrorCode.Validation, $"Loan '{loanId}' already exists.");

    private static bool IsRetainedCommandPersistenceRace(Exception exception) => exception switch
    {
        DirectLendingCommandException { Error.Code: DirectLendingErrorCode.Conflict or DirectLendingErrorCode.ConcurrencyConflict } => true,
        // Migration 007 owns this specific per-loan command-id index. A different uniqueness
        // violation can indicate unrelated corrupt or conflicting data and must propagate.
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_loan_event_command_id" } => true,
        _ => false
    };

}
