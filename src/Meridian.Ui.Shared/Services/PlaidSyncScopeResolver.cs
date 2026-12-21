using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Meridian.DataIntegration.Credentials;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Ui.Shared.Services;

/// <summary>Host-administered ownership. Never bound from an HTTP request, including webhook payloads.</summary>
public sealed record PlaidConnectionBinding(string TenantId, string CompanyId, string ConnectionId, string ExternalAccountId,
    string Environment, string ItemId, IReadOnlyDictionary<string, Guid> Accounts, int IntervalMinutes = 0, bool AllowRebaseline = false)
{
    public FinancialSyncScope Scope => new(TenantId, CompanyId, "plaid", ConnectionId, Environment, ItemId, "transactions");

    internal static PlaidConnectionBinding[] Read(IConfiguration configuration) =>
        configuration.GetSection("Plaid:FinancialSync:Bindings").GetChildren().Select(section =>
            new PlaidConnectionBinding(Required(section, "TenantId"), Required(section, "CompanyId"),
                Required(section, "ConnectionId"), Required(section, "ExternalAccountId"), Required(section, "Environment"),
                Required(section, "ItemId"), section.GetSection("Accounts").GetChildren().ToDictionary(
                    a => Required(a, "ExternalAccountId"), a => Guid.Parse(Required(a, "AccountId")), StringComparer.Ordinal),
                int.TryParse(section["IntervalMinutes"], out var minutes) ? minutes : 0,
                bool.TryParse(section["AllowRebaseline"], out var allow) && allow)).ToArray();

    private static string Required(IConfiguration section, string key) => !string.IsNullOrWhiteSpace(section[key])
        ? section[key]! : throw new InvalidDataException($"Incomplete financial synchronization configuration ({key}).");
}

internal sealed class PlaidScopedAccess(PlaidConnectionBinding binding, ProviderCredentialScope credentialScope,
    ProviderCredentialReadResult read, PlaidClientCredentials credentials, string actor, IReadOnlyList<FinancialAccountBinding> accounts)
{
    internal PlaidConnectionBinding Binding => binding;
    internal string Actor => actor;
    internal IReadOnlyList<FinancialAccountBinding> Accounts => accounts;
    internal ProviderCredentialScope CredentialScope => credentialScope;
    internal ProviderCredentialReadResult Read => read;
    internal PlaidClientCredentials Credentials => credentials;
    internal string Version => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(
        new { binding.Scope.Key, credentialScope.ExternalAccountId, read.CredentialGeneration, Accounts = accounts }));

    internal string AccessToken(PlaidItemDto item)
    {
        var key = FilePlaidConnectionRepository.BuildAccessTokenKey(binding.ItemId);
        if (item.ItemId != binding.ItemId || item.AccessTokenKey != key || item.Environment != credentials.Environment ||
            item.Status != PlaidItemStatusDto.Linked || item.ConsentExpiresAt <= DateTimeOffset.UtcNow ||
            (item.FinancialOwnerKey is not null && item.FinancialOwnerKey != binding.Scope.Key) ||
            string.IsNullOrWhiteSpace(read.Get(key)))
            throw new UnauthorizedAccessException("The financial connection is unavailable or requires new consent.");
        return read.Get(key)!;
    }
}

/// <summary>Looks up retained authority on each use. A guarded connection never tries provider-wide credentials.</summary>
public sealed class PlaidSyncScopeResolver(CoreConfigStore config, IProviderCredentialStore vault,
    IHttpContextAccessor http, IFundAccountService? accounts, PlaidOptions options, IReadOnlyList<PlaidConnectionBinding> bindings)
{
    internal IReadOnlyList<PlaidConnectionBinding> Bindings => bindings;
    internal bool Governed => bindings.Count != 0 ||
        ProviderOwnershipRules.Evaluate(config.LoadRequired().ProviderConnections, "plaid").RequiresScopedOwnership;

    internal PlaidConnectionBinding RequireBinding(string itemId)
    {
        var matches = bindings.Where(b => b.ItemId.Equals(itemId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || matches[0].ItemId != itemId)
            throw Denied();
        var binding = matches[0];
        _ = binding.Scope.Key;
        if (binding.Accounts.Count == 0 || binding.Accounts.Values.Distinct().Count() != binding.Accounts.Count ||
            binding.Accounts.ContainsKey("") || binding.Accounts.Values.Contains(Guid.Empty) ||
            bindings.Any(other => other != binding && other.Accounts.Values.Intersect(binding.Accounts.Values).Any()))
            throw Denied();
        return binding;
    }

    internal async Task<PlaidScopedAccess?> ForLinkAsync(Guid? accountId, CancellationToken ct)
    {
        if (!Governed)
            return null;

        var context = Caller();
        var candidates = bindings.Where(b => b.TenantId == context.TenantId && b.CompanyId == context.CompanyId &&
            (!accountId.HasValue || b.Accounts.Values.Contains(accountId.Value))).ToArray();
        if (candidates.Length != 1)
            throw Denied();
        return await ResolveAsync(candidates[0].ItemId, false, ct).ConfigureAwait(false);
    }

    internal async Task<PlaidScopedAccess> ResolveAsync(string itemId, bool background, CancellationToken ct)
    {
        using var lease = await config.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        return await ResolveUnderLeaseAsync(itemId, background, ct).ConfigureAwait(false);
    }

    internal async Task<IDisposable> RecheckAsync(PlaidScopedAccess prior, bool background, CancellationToken ct)
    {
        var lease = await config.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ResolveUnderLeaseAsync(prior.Binding.ItemId, background, ct).ConfigureAwait(false);
            if (current.Version != prior.Version || current.Actor != prior.Actor)
                throw Denied();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private async Task<PlaidScopedAccess> ResolveUnderLeaseAsync(string itemId, bool background, CancellationToken ct)
    {
        var binding = RequireBinding(itemId);
        var actor = "financial-sync-worker";
        if (!background)
        {
            var caller = Caller();
            if (caller.TenantId != binding.TenantId || caller.CompanyId != binding.CompanyId)
                throw Denied();
            actor = caller.Actor!;
        }

        var scope = ProviderRuntimeCredentialService.RequireScope(config.LoadRequired(), "plaid", binding.ConnectionId, binding.TenantId);
        if (scope.ConnectionId != binding.ConnectionId || scope.Environment != binding.Environment ||
            scope.ExternalAccountId != binding.ExternalAccountId || scope.Environment != options.Environment.ToString().ToLowerInvariant() ||
            accounts is null || vault is not IScopedProviderCredentialStore scoped)
            throw Denied();

        var targets = new List<FinancialAccountBinding>();
        foreach (var (external, id) in binding.Accounts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!background && !await CanAccessAsync(id, ct).ConfigureAwait(false))
                throw Denied();
            var target = await accounts.GetAccountAsync(id, ct).ConfigureAwait(false);
            if (target?.AccountType != AccountTypeDto.Bank || !target.IsActive || target.AccountId != id ||
                target.OperationalStatus != AccountOperationalStatusDto.Active || target.EntityId is not Guid entity ||
                string.IsNullOrWhiteSpace(external))
                throw Denied();
            targets.Add(new(external, id, entity, target.BaseCurrency));
        }

        var read = await scoped.ReadScopedAsync("plaid", scope, ct).ConfigureAwait(false);
        if (read is null || read.Environment != scope.Environment || read.ExternalAccountId != scope.ExternalAccountId ||
            string.IsNullOrWhiteSpace(read.CredentialGeneration) || string.IsNullOrWhiteSpace(read.Get("ClientId")) ||
            string.IsNullOrWhiteSpace(read.Get("Secret")))
            throw Denied();
        return new(binding, scope, read, new(read.Get("ClientId")!, read.Get("Secret")!, options.Environment), actor, targets);
    }

    internal async Task SaveTokenAsync(PlaidScopedAccess access, string tokenKey, string token, CancellationToken ct)
    {
        using var lease = await RecheckAsync(access, false, ct).ConfigureAwait(false);
        var request = new ProviderCredentialSaveRequest("plaid", new Dictionary<string, string?> { [tokenKey] = token },
            access.Binding.Environment, access.Actor);
        await ((IScopedProviderCredentialStore)vault).SaveScopedRotatedCredentialsAsync(
            request, access.CredentialScope, access.Read, ct).ConfigureAwait(false);
    }

    private WorkstationTenantContext Caller()
    {
        var context = HttpContextWorkstationTenantContextAccessor.Resolve(http.HttpContext ?? throw Denied());
        if (!context.HasTenantScope || string.IsNullOrWhiteSpace(context.CompanyId) || string.IsNullOrWhiteSpace(context.Actor))
            throw Denied();
        return context;
    }

    private async Task<bool> CanAccessAsync(Guid id, CancellationToken ct)
    {
        var context = http.HttpContext ?? throw Denied();
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
            return true;
        var permissions = HttpMethods.IsGet(context.Request.Method)
            ? new[] { UserPermission.ManageDirectLending, UserPermission.ManageCredentials, UserPermission.ViewTrades, UserPermission.ViewDirectLending }
            : new[] { UserPermission.ManageDirectLending, UserPermission.ManageCredentials };
        foreach (var permission in permissions)
        {
            if (await EndpointAuthorization.HasScopedPermissionAsync(context, permission, AccessScopeKindDto.Account, id, ct).ConfigureAwait(false))
                return true;
        }
        return false;
    }

    internal static UnauthorizedAccessException Denied() => new("The financial connection is unavailable in this scope.");
}
