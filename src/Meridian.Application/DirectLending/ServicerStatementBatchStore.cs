using System.Text.Json.Serialization;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;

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
public sealed partial record ServicerStatementApplyAttempt(
    string RowId,
    ServicerStatementApplyMode Mode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc = null,
    bool? Applied = null,
    string? FailureMessage = null,
    string? ResolvedBy = null,
    string? ResolutionNote = null);

/// <summary>An imported servicer statement batch with every attempt to apply its rows.</summary>
public sealed partial record ServicerStatementBatchRecord(
    ServicerStatementPreviewDto Batch,
    IReadOnlyList<ServicerStatementApplyAttempt> ApplyAttempts);

/// <summary>
/// A servicer's own number for a loan, established the first time an imported row carried the
/// number and identified the loan by its other references.
/// </summary>
public sealed partial record ServicerLoanNumberDto(
    string ServicerName,
    string ServicerLoanNumber,
    Guid LoanId,
    Guid EstablishedByBatchId,
    string EstablishedByRowId,
    DateTimeOffset EstablishedAtUtc);

/// <summary>Everything retained about imported servicer statements.</summary>
public sealed partial record ServicerStatementState(
    IReadOnlyList<ServicerStatementBatchRecord> Batches,
    IReadOnlyList<ServicerLoanNumberDto> LoanNumbers)
{
    /// <summary>Compare-and-swap token. A PostgreSQL receipt can advance this independently of the snapshot.</summary>
    public long Version { get; init; }
    public string? MigratedFromSha256 { get; init; }
    public string? DatabaseCutoverSha256 { get; init; }

    [JsonIgnore]
    public bool IsLegacy { get; init; }

    // PostgreSQL returns these alongside the snapshot in a consistent read. They cannot be
    // overwritten by a stale file or client-supplied state.
    [JsonIgnore]
    public IReadOnlyList<RemittanceReceipt> Receipts { get; init; } = [];

    public static ServicerStatementState Empty { get; } = new([], []);
}

/// <summary>
/// Retains imported servicer statement batches, their apply attempts and the servicer loan numbers
/// they established, so that duplicate-row protection and a row's applied state survive a restart.
/// </summary>
public interface IServicerStatementBatchStore
{
    Task<ServicerStatementState> LoadAsync(CancellationToken ct = default);

    /// <summary>All file/test service instances must serialize the complete dispatch with mapping revocation.</summary>
    SemaphoreSlim? MutationGate => null;
    bool IsPostgres => false;
    bool IsDurable => false;

    /// <summary>
    /// Advances the entire history only if the caller still owns the observed version.
    /// PostgreSQL inserts the optional transaction report in this same transaction.
    /// Reload on a false result. Never blindly replay the financial command.
    /// </summary>
    Task<bool> TryCommitAsync(
        long expectedVersion,
        ServicerStatementState next,
        RemittanceReport? report = null,
        CancellationToken ct = default);
}

internal static class ServicerStatementStateChanges
{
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
    public SemaphoreSlim MutationGate { get; } = new(1, 1);
    private readonly object _gate = new();
    private ServicerStatementState _state = ServicerStatementState.Empty;

    public Task<ServicerStatementState> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_state);
        }
    }

    public Task<bool> TryCommitAsync(long expectedVersion, ServicerStatementState next,
        RemittanceReport? report = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(next);
        if (report is not null)
            throw new InvalidOperationException("An atomic financial report requires the PostgreSQL statement store.");

        lock (_gate)
        {
            if (_state.Version != expectedVersion)
                return Task.FromResult(false);

            _state = ServicerStatementHistory.Advance(_state, next);
            return Task.FromResult(true);
        }
    }
}
