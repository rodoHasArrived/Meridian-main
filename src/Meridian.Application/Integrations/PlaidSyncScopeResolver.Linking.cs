using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Microsoft.Extensions.Configuration;

namespace Meridian.Application.Integrations;

/// <summary>Host authorization to start Link only. Never enumerated by the financial sync worker.</summary>
public sealed record PlaidLinkTarget(string TenantId, string CompanyId, string ConnectionId,
    string ExternalAccountId, string Environment)
{
    internal static PlaidLinkTarget[] Read(IConfiguration configuration) =>
        configuration.GetSection("Plaid:FinancialSync:LinkTargets").GetChildren().Select(section =>
        {
            string Required(string key) => !string.IsNullOrWhiteSpace(section[key])
                ? section[key]! : throw new InvalidDataException($"Incomplete Plaid link target ({key}).");
            return new PlaidLinkTarget(Required("TenantId"), Required("CompanyId"), Required("ConnectionId"),
                Required("ExternalAccountId"), Required("Environment"));
        }).ToArray();

    internal string OwnerKey(string itemId) =>
        new FinancialSyncScope(TenantId, CompanyId, "plaid", ConnectionId, Environment, itemId, "transactions").Key;
}

internal sealed class PlaidLinkAccess(PlaidLinkTarget target, ProviderCredentialScope scope,
    ProviderCredentialReadResult read, PlaidClientCredentials credentials, string actor)
{
    internal PlaidLinkTarget Target => target;
    internal ProviderCredentialScope Scope => scope;
    internal ProviderCredentialReadResult Read => read;
    internal PlaidClientCredentials Credentials => credentials;
    internal string Actor => actor;
}

public sealed partial class PlaidSyncScopeResolver
{
    internal bool CanManageLinks => callerContext.CanManageLinks;
    private IReadOnlyList<PlaidLinkTarget> LinkTargets => linkTargets ?? [];

    internal async Task<PlaidLinkAccess?> ForNewLinkAsync(string? connectionId, Guid? accountId, CancellationToken ct)
    {
        if (connectionId is null && (LinkTargets.Count == 0 || accountId.HasValue))
            return null;

        var caller = callerContext.RequireIdentity();
        var candidates = LinkTargets.Where(t => t.TenantId == caller.TenantId && t.CompanyId == caller.CompanyId &&
            (connectionId is null || t.ConnectionId == connectionId)).ToArray();
        // Existing callers keep using a configured binding. Mixed hosts explicitly select a new link target.
        if (connectionId is null && (candidates.Length == 0 ||
            bindings.Any(b => b.TenantId == caller.TenantId && b.CompanyId == caller.CompanyId)))
            return null;
        if (accountId.HasValue || candidates.Length != 1 || !callerContext.CanManageLinks)
            throw Denied();

        using var lease = await config.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        var target = candidates[0];
        var scope = RequireLinkScope(config.LoadRequired(), target);
        var read = await ReadCredentialsAsync(scope, ct).ConfigureAwait(false);
        return new(target, scope, read, new(read.Get("ClientId")!, read.Get("Secret")!, options.Environment), caller.Actor);
    }

    private ProviderCredentialScope RequireLinkScope(AppConfig current, PlaidLinkTarget target)
    {
        var scope = ProviderRuntimeCredentialService.RequireScope(current, "plaid", target.ConnectionId, target.TenantId);
        if (string.IsNullOrWhiteSpace(target.CompanyId) || target.CompanyId.Trim().Equals("all", StringComparison.OrdinalIgnoreCase) ||
            target.TenantId.Trim().Equals("all", StringComparison.OrdinalIgnoreCase) ||
            current.ProviderConnections!.Connections!.Any(c => c.ConnectionId == target.ConnectionId && c.IsRetired) ||
            scope.ConnectionId != target.ConnectionId || scope.ExternalAccountId != target.ExternalAccountId ||
            scope.Environment != target.Environment || scope.Environment != options.Environment.ToString().ToLowerInvariant() ||
            LinkTargets.Count(t => t.TenantId == target.TenantId && t.ConnectionId == target.ConnectionId) != 1 ||
            bindings.Any(b => b.TenantId == target.TenantId && b.ConnectionId == target.ConnectionId && b.CompanyId != target.CompanyId))
            throw Denied();
        return scope;
    }

    internal async Task<bool> CanSeePendingAsync(PlaidItemDto item, CancellationToken ct)
    {
        var caller = callerContext.RequireIdentity();
        if (!callerContext.CanManageLinks || item.Environment != options.Environment)
            return false;
        if (bindings.Any(b => b.ItemId.Equals(item.ItemId, StringComparison.OrdinalIgnoreCase)))
        {
            var access = await ResolveAsync(item.ItemId, false, ct).ConfigureAwait(false);
            return item.FinancialOwnerKey == access.Binding.Scope.Key &&
                item.PendingExternalAccountId == access.Binding.ExternalAccountId;
        }
        foreach (var target in LinkTargets.Where(t => t.TenantId == caller.TenantId && t.CompanyId == caller.CompanyId))
        {
            if (target.ExternalAccountId != item.PendingExternalAccountId || target.OwnerKey(item.ItemId) != item.FinancialOwnerKey)
                continue;
            _ = RequireLinkScope(config.LoadRequired(), target);
            return true;
        }
        return false;
    }

    internal async Task SavePendingTokenAsync(PlaidLinkAccess access, string tokenKey, string token, CancellationToken ct)
    {
        using var lease = await config.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        var caller = callerContext.RequireIdentity();
        if (!callerContext.CanManageLinks || caller != (access.Target.TenantId, access.Target.CompanyId, access.Actor) ||
            RequireLinkScope(config.LoadRequired(), access.Target) != access.Scope ||
            string.IsNullOrWhiteSpace(token) || access.Read.Get(tokenKey) is not null)
            throw Denied();
        // The conditional vault write also rejects a generation change during Plaid's exchange.
        await ((IScopedProviderCredentialStore)vault).SaveScopedRotatedCredentialsAsync(
            new("plaid", new Dictionary<string, string?> { [tokenKey] = token }, access.Scope.Environment, access.Actor),
            access.Scope, access.Read, ct).ConfigureAwait(false);
    }
}
