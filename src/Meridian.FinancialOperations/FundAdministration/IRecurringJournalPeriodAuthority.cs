namespace Meridian.FinancialOperations.FundAdministration;

public sealed record RecurringJournalPeriodState(string PeriodId, long Version, bool IsOpen,
    string? LockOwner, string? ReopenPath, string? Blocker, DateOnly? StartDate = null, DateOnly? EndDate = null);

/// <summary>
/// No accounting period covers the date yet. Every other refusal (ownership, entity, currency) is a fault to fix,
/// so a preview of future dates must be able to tell this one apart.
/// </summary>
public sealed class RecurringJournalPeriodMissingException()
    : InvalidOperationException("Exactly one authoritative accounting period must cover the recurring occurrence.");

/// <summary>
/// Resolves the authoritative ledger period and book state for a recurring journal occurrence.
/// </summary>
public interface IRecurringJournalPeriodAuthority
{
    Task<RecurringJournalPeriodState> ResolveAsync(RecurringJournalScope scope, DateOnly date, CancellationToken ct);
}
