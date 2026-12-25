namespace Meridian.Contracts.Ledger;

/// <summary>What started a full ledger audit check.</summary>
public enum LedgerAuditCheckTrigger
{
    /// <summary>The configured interval passed.</summary>
    Scheduled,

    /// <summary>The configured number of new journals was reached.</summary>
    NewJournals,

    /// <summary>An authorized user asked for it.</summary>
    OnDemand,

    /// <summary>An accounting period was created, closed, reopened or changed.</summary>
    PeriodChange
}

/// <summary>The retained result of one full ledger audit check.</summary>
/// <param name="CheckId">Identifies the result.</param>
/// <param name="Trigger">What started the check.</param>
/// <param name="RequestedBy">The user who asked for it, when there was one.</param>
/// <param name="StartedAtUtc">When the check started, by the database clock. The result with the latest start decides whether posting is blocked.</param>
/// <param name="CompletedAtUtc">When its result was retained.</param>
/// <param name="Succeeded">Whether the whole ledger agreed with its audit chain.</param>
/// <param name="ChainedEvents">Audit events that verified, up to the break when there is one.</param>
/// <param name="FailureKind">A <see cref="LedgerEventAuditFailureKinds"/> value for a failed check.</param>
/// <param name="FailedSequence">The audit event at which a failed check stopped, when known.</param>
/// <param name="Detail">What a failed check found. It carries no ledger content.</param>
public sealed record LedgerAuditCheckResult(
    long CheckId,
    LedgerAuditCheckTrigger Trigger,
    string? RequestedBy,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    bool Succeeded,
    long ChainedEvents,
    string? FailureKind = null,
    long? FailedSequence = null,
    string? Detail = null);

/// <summary>Runs full ledger audit checks and retains their results.</summary>
public interface ILedgerAuditCheckStore
{
    /// <summary>
    /// Checks the whole ledger against its audit chain and retains the result. Posting continues
    /// meanwhile. A broken chain is a retained failure, not an exception; a check that could not run
    /// throws and retains nothing.
    /// </summary>
    Task<LedgerAuditCheckResult> RunLedgerAuditCheckAsync(
        LedgerAuditCheckTrigger trigger, string? requestedBy, CancellationToken ct = default);

    /// <summary>The latest retained result, and how many journals were posted after what it covered.</summary>
    Task<LedgerAuditCheckProgress> GetLedgerAuditCheckProgressAsync(CancellationToken ct = default);

    /// <summary>The retained result of the check that started last, or null before the first check.</summary>
    Task<LedgerAuditCheckResult?> GetLatestLedgerAuditCheckAsync(CancellationToken ct = default);
}
