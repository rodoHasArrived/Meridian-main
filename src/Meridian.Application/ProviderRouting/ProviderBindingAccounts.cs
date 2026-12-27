using Meridian.Core.Config;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// The rule for a binding that names one external account of its connection. The router, the binding
/// service and the configuration views all ask this, so none of them calls a binding usable that
/// another would skip. Reasons never carry the account identifier.
/// </summary>
public static class ProviderBindingAccounts
{
    /// <summary>The account the binding names, or null when it sends the capability to the whole connection.</summary>
    public static string? Named(ProviderBindingConfig binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return string.IsNullOrWhiteSpace(binding.ExternalAccountId) ? null : binding.ExternalAccountId.Trim();
    }

    /// <summary>
    /// Why <paramref name="connection"/> cannot serve the account <paramref name="binding"/> names, or null
    /// when it can or when the binding names none.
    /// </summary>
    public static string? RefusalFor(ProviderBindingConfig binding, ProviderConnectionConfig connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (Named(binding) is not { } account)
            return null;

        // Orders go through one gateway under the login's own account, whatever else the login reaches. The
        // account list governs reads only, so turning an account's sync off does not stop its orders.
        if (IsOrderCapability(binding.Capability))
        {
            return string.Equals(connection.ExternalAccountId?.Trim(), account, StringComparison.Ordinal)
                ? null
                : $"'{binding.Capability}' uses only the own account of connection '{connection.ConnectionId}', and this binding names another.";
        }

        return ProviderConnectionAccounts.Reaches(connection, account)
            ? null
            : $"Connection '{connection.ConnectionId}' does not list the account this binding names, or has it turned off.";
    }

    private static bool IsOrderCapability(ProviderCapabilityKind capability)
        => capability is ProviderCapabilityKind.OrderExecution or ProviderCapabilityKind.OrderPreview
            or ProviderCapabilityKind.OrderCancellation or ProviderCapabilityKind.OrderStatus;
}
