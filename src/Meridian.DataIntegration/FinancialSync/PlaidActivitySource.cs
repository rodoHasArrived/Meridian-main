using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;

namespace Meridian.DataIntegration.FinancialSync;

/// <summary>Bind a Plaid reader to one pre-authorized item for the lifetime of a sync.</summary>
public sealed class PlaidActivitySource(FinancialSyncScope scope, IPlaidClient client,
    PlaidClientCredentials credentials, string token, Func<Task>? onConsentLost = null) : IFinancialActivitySource
{
    public FinancialSyncScope Scope { get; } = scope is { ProviderId: "plaid", Stream: "transactions" }
        ? scope : throw new UnauthorizedAccessException();

    public async Task ReadAsync(FinancialSyncCheckpoint checkpoint, int attempt,
        Func<FinancialSyncPage, CancellationToken, Task> stage,
        Func<CancellationToken, Task<int>> restart,
        Func<CancellationToken, Task> renew, CancellationToken ct)
    {
        try
        {
            await new PlaidTransactionSyncReader(client)
                .ReadAsync(credentials, token, checkpoint, attempt, stage, restart, renew, ct).ConfigureAwait(false);
        }
        catch (PlaidProviderException ex)
        {
            if (ex.ItemAccessLost || ex.Kind == PlaidFailureKind.ConsentRequired)
            {
                if (onConsentLost is not null)
                    await onConsentLost().ConfigureAwait(false);
                throw new FinancialActivityReadException(FinancialReadFailure.ConsentRequired);
            }
            throw new FinancialActivityReadException(ex.Kind switch
            {
                PlaidFailureKind.Rejected => FinancialReadFailure.Rejected,
                PlaidFailureKind.PaginationMutation => FinancialReadFailure.PaginationMutation,
                PlaidFailureKind.RateLimited => FinancialReadFailure.RateLimited,
                _ => FinancialReadFailure.Interrupted
            });
        }
    }
}
