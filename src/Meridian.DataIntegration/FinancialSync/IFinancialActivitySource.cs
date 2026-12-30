using Meridian.Contracts.Integrations;

namespace Meridian.DataIntegration.FinancialSync;

/// <summary>
/// One authorized, read-only account feed. Stage each page in order, including the terminal page.
/// Renew before a remote read. If a provider invalidates paging, request a new attempt and restart
/// from the committed checkpoint. Credentials and vendor payloads stay inside the adapter.
/// </summary>
public interface IFinancialActivitySource
{
    FinancialSyncScope Scope { get; }

    Task ReadAsync(FinancialSyncCheckpoint checkpoint, int attempt,
        Func<FinancialSyncPage, CancellationToken, Task> stage,
        Func<CancellationToken, Task<int>> restart,
        Func<CancellationToken, Task> renew, CancellationToken ct);
}

public enum FinancialReadFailure
{
    ConsentRequired,
    Rejected,
    PaginationMutation,
    RateLimited,
    Interrupted
}

/// <summary>Carry only a bounded failure category across the provider boundary.</summary>
public sealed class FinancialActivityReadException(FinancialReadFailure failure)
    : HttpRequestException($"Account activity unavailable ({failure}).")
{
    public FinancialReadFailure Failure { get; } = failure;
}
