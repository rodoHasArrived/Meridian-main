using Meridian.Contracts.AccountingSystem;
using Meridian.DataIntegration.AccountingSystem.QuickBooks;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ProviderConnectionLifecycleService : IQuickBooksPostingConnectionResolver
{
    QuickBooksPostingConnection IQuickBooksPostingConnectionResolver.Resolve(string tenantId, string connectionId)
    {
        // A retired connection keeps its tombstone; say so instead of a generic ownership failure.
        if ((ConfigStore.LoadConfig(_configStore.ConfigPath).ProviderConnections?.RetiredConnections ?? []).Any(retired =>
                string.Equals(retired.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(retired.TenantId, tenantId, StringComparison.Ordinal)))
            throw new UnauthorizedAccessException("The selected QuickBooks connection was retired. Select a current tenant-owned connection.");
        var selected = ForConnection(connectionId, tenantId, QuickBooksOnlineAccountingProvider.Id);
        var scope = selected._ownershipScope ?? throw new UnauthorizedAccessException("Select a tenant-owned QuickBooks connection.");
        return new QuickBooksPostingConnection(
            new ExternalGlDestination(QuickBooksOnlineAccountingProvider.Id, scope.ConnectionId, scope.ExternalAccountId, scope.Environment),
            new QuickBooksOnlineProviderCredentialConnectionStore(selected._credentialStore));
    }
}
