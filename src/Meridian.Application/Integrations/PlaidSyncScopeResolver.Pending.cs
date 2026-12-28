using Meridian.Contracts.Plaid;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Plaid;

using Microsoft.Extensions.Configuration;

namespace Meridian.Application.Integrations;

/// <summary>Owns the configuration lease and never exposes credential material to a response.</summary>
internal sealed class PendingItemAccess(IDisposable lease, PlaidLinkAccess link, PlaidScopedAccess? mapping) : IDisposable
{
    internal PlaidLinkAccess Link => link;
    internal PlaidScopedAccess? Mapping => mapping;
    public void Dispose() => lease.Dispose();
}

public sealed partial class PlaidSyncScopeResolver
{
    internal static PlaidConfirmedRemoval[] ReadRemovalConfirmations(IConfiguration configuration) =>
        configuration.GetSection("Plaid:FinancialSync:ConfirmedRemovals").GetChildren().Select(section =>
        {
            string Field(string name) => !string.IsNullOrWhiteSpace(section[name])
                ? section[name]! : throw new InvalidDataException($"Missing removal confirmation field ({name}).");
            DateTimeOffset Time(string name) => DateTimeOffset.TryParse(Field(name), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var instant)
                ? instant : throw new InvalidDataException($"Invalid removal confirmation time ({name}).");
            return new PlaidConfirmedRemoval(Field("TenantId"), Field("CompanyId"), Field("ConnectionId"), Field("ItemId"),
                Time("LinkedAt"), Field("ProviderReceipt"), Field("VerifiedBy"), Time("VerifiedAt"));
        }).ToArray();

    internal PlaidConfirmedRemoval? ConfirmedRemoval(PendingItemAccess access, PlaidItemDto item)
    {
        if (item.Status != PlaidItemStatusDto.RemovalUncertain || confirmedRemovals is null)
            return null;
        var target = access.Link.Target;
        var matches = confirmedRemovals.Where(c => c.ItemId == item.ItemId && c.LinkedAt == item.LinkedAt &&
            c.TenantId == target.TenantId && c.CompanyId == target.CompanyId && c.ConnectionId == target.ConnectionId &&
            c.VerifiedAt >= item.LinkedAt && c.VerifiedAt <= DateTimeOffset.UtcNow).ToArray();
        return matches is [var confirmation] ? confirmation : null;
    }

    internal async Task<IReadOnlyList<PlaidUnresolvedExchange>> UnresolvedAsync(IPlaidPendingLinkRepository repository,
        CancellationToken ct)
    {
        var caller = callerContext.RequireIdentity();
        if (!callerContext.CanManageLinks)
            throw Denied();
        using var lease = await config.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        var current = config.LoadRequired();
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in LinkTargets.Where(t => t.TenantId == caller.TenantId && t.CompanyId == caller.CompanyId))
        {
            try
            {
                _ = RequireLinkScope(current, target);
                allowed.Add(target.ConnectionId);
            }
            catch (UnauthorizedAccessException) { }
        }
        return await repository.UnresolvedAsync(caller.TenantId, caller.CompanyId, allowed, ct).ConfigureAwait(false);
    }

    internal async Task<PendingItemAccess> RequirePendingAsync(PlaidItemDto item, CancellationToken ct)
    {
        var caller = callerContext.RequireIdentity();
        if (!callerContext.CanManageLinks || item.Environment != options.Environment ||
            item.Status == PlaidItemStatusDto.Linked || item.PendingExternalAccountId is null || item.FinancialOwnerKey is null ||
            item.AccessTokenKey != FilePlaidConnectionRepository.BuildAccessTokenKey(item.ItemId))
            throw Denied();

        var lease = await config.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        try
        {
            if (bindings.Any(b => b.ItemId.Equals(item.ItemId, StringComparison.OrdinalIgnoreCase)))
            {
                var access = await ResolveUnderLeaseAsync(item.ItemId, false, ct).ConfigureAwait(false);
                var binding = access.Binding;
                if (binding.Scope.Key != item.FinancialOwnerKey || binding.ExternalAccountId != item.PendingExternalAccountId ||
                    !await CanManageAsync(access, ct).ConfigureAwait(false))
                    throw Denied();
                var target = new PlaidLinkTarget(binding.TenantId, binding.CompanyId, binding.ConnectionId,
                    binding.ExternalAccountId, binding.Environment);
                return new(lease, new(target, access.CredentialScope, access.Read, access.Credentials, access.Actor), access);
            }
            var matches = LinkTargets.Where(t => t.TenantId == caller.TenantId && t.CompanyId == caller.CompanyId &&
                t.ExternalAccountId == item.PendingExternalAccountId && t.OwnerKey(item.ItemId) == item.FinancialOwnerKey).ToArray();
            if (matches.Length != 1)
                throw Denied();
            var scope = RequireLinkScope(config.LoadRequired(), matches[0]);
            var read = await ReadCredentialsAsync(scope, ct).ConfigureAwait(false);
            var credentials = new PlaidClientCredentials(read.Get("ClientId")!, read.Get("Secret")!, options.Environment);
            return new(lease, new(matches[0], scope, read, credentials, caller.Actor), null);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal async Task<IDisposable> RecheckLinkAsync(PlaidLinkAccess expected, CancellationToken ct)
    {
        var lease = await config.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        try
        {
            if (!callerContext.CanManageLinks ||
                callerContext.RequireIdentity() != (expected.Target.TenantId, expected.Target.CompanyId, expected.Actor) ||
                RequireLinkScope(config.LoadRequired(), expected.Target) != expected.Scope ||
                (await ReadCredentialsAsync(expected.Scope, ct).ConfigureAwait(false)).CredentialGeneration != expected.Read.CredentialGeneration)
                throw Denied();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    // The caller holds the configuration lease throughout provider verification.
    internal async Task RecheckPendingAsync(PendingItemAccess access, CancellationToken ct)
    {
        var link = access.Link;
        if (access.Mapping is { } mapping)
        {
            var current = await ResolveUnderLeaseAsync(mapping.Binding.ItemId, false, ct).ConfigureAwait(false);
            if (current.Version != mapping.Version || !await CanManageAsync(current, ct).ConfigureAwait(false))
                throw Denied();
        }
        else if ((await ReadCredentialsAsync(link.Scope, ct).ConfigureAwait(false)).CredentialGeneration != link.Read.CredentialGeneration)
            throw Denied();
        if (!callerContext.CanManageLinks || callerContext.RequireIdentity() != (link.Target.TenantId, link.Target.CompanyId, link.Actor))
            throw Denied();
    }

    internal async Task ClearRemovedTokenAsync(PendingItemAccess access, PlaidItemDto item, CancellationToken ct)
    {
        var link = access.Link;
        if (link.Target.OwnerKey(item.ItemId) != item.FinancialOwnerKey ||
            item.AccessTokenKey != FilePlaidConnectionRepository.BuildAccessTokenKey(item.ItemId) ||
            !callerContext.CanManageLinks || callerContext.RequireIdentity() != (link.Target.TenantId, link.Target.CompanyId, link.Actor))
            throw Denied();
        if (link.Read.Get(item.AccessTokenKey) is null)
            return;
        await ((IScopedProviderCredentialStore)vault).SaveScopedRotatedCredentialsAsync(
            new("plaid", new Dictionary<string, string?> { [item.AccessTokenKey] = null }, link.Scope.Environment, link.Actor),
            link.Scope, link.Read, ct).ConfigureAwait(false);
        var persisted = await ReadCredentialsAsync(link.Scope, ct).ConfigureAwait(false);
        if (persisted.Get(item.AccessTokenKey) is not null)
            throw new InvalidOperationException("The removed connection needs local credential cleanup.");
    }
}
