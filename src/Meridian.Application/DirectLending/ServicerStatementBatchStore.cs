using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.Store;

namespace Meridian.Application.DirectLending;

/// <summary>
/// One attempt to apply a servicer statement row to a loan. It is recorded before the servicing
/// command is sent, and completed once the command's outcome is known.
/// <para>
/// <see cref="Applied"/> is <c>null</c> while the outcome is unknown: the command was sent and the
/// process stopped, or the call failed in a way that does not say whether the loan changed. A row
/// with an unknown attempt is never applied again automatically. An operator who has checked the
/// loan can state the outcome; <see cref="ResolvedBy"/> and <see cref="ResolutionNote"/> record that.
/// </para>
/// </summary>
public sealed record ServicerStatementApplyAttempt(
    string RowId,
    ServicerStatementApplyMode Mode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc = null,
    bool? Applied = null,
    string? FailureMessage = null,
    string? ResolvedBy = null,
    string? ResolutionNote = null);

/// <summary>An imported servicer statement batch with every attempt to apply its rows.</summary>
public sealed record ServicerStatementBatchRecord(
    ServicerStatementPreviewDto Batch,
    IReadOnlyList<ServicerStatementApplyAttempt> ApplyAttempts);

/// <summary>
/// A servicer's own number for a loan, established the first time an imported row carried the
/// number and identified the loan by its other references.
/// </summary>
public sealed record ServicerLoanNumberDto(
    string ServicerName,
    string ServicerLoanNumber,
    Guid LoanId,
    Guid EstablishedByBatchId,
    string EstablishedByRowId,
    DateTimeOffset EstablishedAtUtc);

/// <summary>Everything retained about imported servicer statements.</summary>
public sealed record ServicerStatementState(
    IReadOnlyList<ServicerStatementBatchRecord> Batches,
    IReadOnlyList<ServicerLoanNumberDto> LoanNumbers)
{
    public static ServicerStatementState Empty { get; } = new([], []);
}

/// <summary>
/// Retains imported servicer statement batches, their apply attempts and the servicer loan numbers
/// they established, so that duplicate-row protection and a row's applied state survive a restart.
/// </summary>
public interface IServicerStatementBatchStore
{
    Task<ServicerStatementState> LoadAsync(CancellationToken ct = default);

    /// <summary>Inserts or replaces the batch by its id, and adds any loan numbers it established.</summary>
    Task SaveBatchAsync(
        ServicerStatementBatchRecord record,
        IReadOnlyList<ServicerLoanNumberDto> establishedLoanNumbers,
        CancellationToken ct = default);

    /// <summary>Removes one servicer loan number. Returns false when it was not retained.</summary>
    Task<bool> RemoveLoanNumberAsync(string servicerName, string servicerLoanNumber, CancellationToken ct = default);
}

internal static class ServicerStatementStateChanges
{
    public static ServicerStatementState WithBatch(
        ServicerStatementState state,
        ServicerStatementBatchRecord record,
        IReadOnlyList<ServicerLoanNumberDto> establishedLoanNumbers)
    {
        var batches = state.Batches.Where(existing => existing.Batch.BatchId != record.Batch.BatchId).Append(record).ToArray();
        var numbers = state.LoanNumbers.ToList();
        foreach (var established in establishedLoanNumbers)
        {
            if (!numbers.Any(existing => SameNumber(existing, established.ServicerName, established.ServicerLoanNumber)))
                numbers.Add(established);
        }

        return new ServicerStatementState(batches, numbers);
    }

    public static (ServicerStatementState State, bool Removed) WithoutLoanNumber(
        ServicerStatementState state,
        string servicerName,
        string servicerLoanNumber)
    {
        var kept = state.LoanNumbers.Where(existing => !SameNumber(existing, servicerName, servicerLoanNumber)).ToArray();
        return (state with { LoanNumbers = kept }, kept.Length != state.LoanNumbers.Count);
    }

    public static bool SameNumber(ServicerLoanNumberDto existing, string? servicerName, string? servicerLoanNumber)
        => string.Equals(existing.ServicerName.Trim(), servicerName?.Trim(), StringComparison.OrdinalIgnoreCase)
           && string.Equals(existing.ServicerLoanNumber.Trim(), servicerLoanNumber?.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Keeps servicer statement history for the lifetime of the process only. Used by tests and by
/// hosts that have no data directory; nothing survives a restart.
/// </summary>
public sealed class InMemoryServicerStatementBatchStore : IServicerStatementBatchStore
{
    private readonly object _gate = new();
    private ServicerStatementState _state = ServicerStatementState.Empty;

    public Task<ServicerStatementState> LoadAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_state);
        }
    }

    public Task SaveBatchAsync(
        ServicerStatementBatchRecord record,
        IReadOnlyList<ServicerLoanNumberDto> establishedLoanNumbers,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(establishedLoanNumbers);
        lock (_gate)
        {
            _state = ServicerStatementStateChanges.WithBatch(_state, record, establishedLoanNumbers);
        }

        return Task.CompletedTask;
    }

    public Task<bool> RemoveLoanNumberAsync(string servicerName, string servicerLoanNumber, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var (state, removed) = ServicerStatementStateChanges.WithoutLoanNumber(_state, servicerName, servicerLoanNumber);
            _state = state;
            return Task.FromResult(removed);
        }
    }
}

/// <summary>
/// File-backed <see cref="IServicerStatementBatchStore"/>: one JSON document, replaced atomically.
/// A corrupt document is an error, never an empty history: losing the history would silently
/// re-open every imported row to a second import and a second application.
/// <para>
/// Concurrency posture: read-modify-write cycles are serialised in-process by the base store's
/// gate. Exactly one process may write the document.
/// </para>
/// </summary>
public sealed class FileServicerStatementBatchStore(string directory)
    : JsonFileSnapshotStore<ServicerStatementState>(Path.Combine(directory, "servicer-statement-batches.json"), SerializerOptions),
      IServicerStatementBatchStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public Task<ServicerStatementState> LoadAsync(CancellationToken ct = default)
        => ReadSnapshotAsync(static state => state, ct);

    public Task SaveBatchAsync(
        ServicerStatementBatchRecord record,
        IReadOnlyList<ServicerLoanNumberDto> establishedLoanNumbers,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(establishedLoanNumbers);
        return UpdateSnapshotAsync(state => ServicerStatementStateChanges.WithBatch(state, record, establishedLoanNumbers), ct);
    }

    public Task<bool> RemoveLoanNumberAsync(string servicerName, string servicerLoanNumber, CancellationToken ct = default)
        => UpdateSnapshotAsync(state => ServicerStatementStateChanges.WithoutLoanNumber(state, servicerName, servicerLoanNumber), ct);

    protected override ServicerStatementState CreateEmptySnapshot() => ServicerStatementState.Empty;

    protected override ServicerStatementState OnSnapshotLoaded(ServicerStatementState snapshot)
        => new(snapshot.Batches ?? [], snapshot.LoanNumbers ?? []);
}
