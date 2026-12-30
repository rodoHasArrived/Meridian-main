using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Tenancy;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Microsoft.Extensions.Configuration;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Application.Integrations;

/// <summary>Authenticated operator context only. Host-driven work uses retained bindings.</summary>
public interface IFinancialSyncCaller
{
    (string TenantId, string CompanyId, string Actor) RequireIdentity();
    bool CanManageLinks => false;
    Task<bool> CanViewHoldingsAsync(Guid id) => Task.FromResult(false);
    Task<bool> CanAccessAsync(Guid id, CancellationToken ct, bool mutation = false);
}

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

/// <summary>Whether a retained binding authorizes a connection.</summary>
internal enum PlaidConnectionAuthority : byte
{
    /// <summary>No binding names the connection for its tenant.</summary>
    NotNamed = 0,
    /// <summary>A binding names it, but the two disagree or the connection is unusable.</summary>
    Mismatched = 1,
    Authorized = 2,
    LinkOnly = 3
}

internal sealed class PlaidScopedAccess(PlaidConnectionBinding binding, ProviderCredentialScope credentialScope,
    ProviderCredentialReadResult read, PlaidClientCredentials credentials, string actor, IReadOnlyList<FinancialAccountBinding> accounts,
    IReadOnlyDictionary<Guid, string> accountNames)
{
    internal PlaidConnectionBinding Binding => binding;
    internal string Actor => actor;
    internal IReadOnlyList<FinancialAccountBinding> Accounts => accounts;
    internal IReadOnlyDictionary<Guid, string> AccountNames => accountNames;
    internal ProviderCredentialScope CredentialScope => credentialScope;
    internal ProviderCredentialReadResult Read => read;
    internal PlaidClientCredentials Credentials => credentials;
    internal string Version => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(
        new { binding.Scope.Key, credentialScope.ExternalAccountId, read.CredentialGeneration, Accounts = accounts }));

    internal string AccessToken(PlaidItemDto item) =>
        item.Status == PlaidItemStatusDto.Linked && !(item.ConsentExpiresAt <= DateTimeOffset.UtcNow)
            ? RenewalToken(item)
            : throw new UnauthorizedAccessException("The financial connection is unavailable or requires new consent.");

    /// <summary>
    /// The token of an item whose access has lapsed, for renewing that same item only. Reading bank
    /// data always goes through <see cref="AccessToken"/>. Ownership is checked the same way for both.
    /// </summary>
    internal string RenewalToken(PlaidItemDto item)
    {
        var key = FilePlaidConnectionRepository.BuildAccessTokenKey(binding.ItemId);
        if (item.ItemId != binding.ItemId || item.AccessTokenKey != key || item.Environment != credentials.Environment ||
            item.PendingExternalAccountId is not null || item.InvestmentBindingKey is not null ||
            (item.FinancialOwnerKey is not null && item.FinancialOwnerKey != binding.Scope.Key) ||
            string.IsNullOrWhiteSpace(read.Get(key)))
            throw new UnauthorizedAccessException("The financial connection is unavailable or requires new consent.");
        return read.Get(key)!;
    }
}

/// <summary>Looks up retained authority on each use. A guarded connection never tries provider-wide credentials.</summary>
public sealed partial class PlaidSyncScopeResolver(CoreConfigStore config, IProviderCredentialStore vault,
    IFinancialSyncCaller callerContext, IFundAccountService? accounts, PlaidOptions options, IReadOnlyList<PlaidConnectionBinding> bindings,
    ProviderCredentialOwnershipPolicy? policy = null, IReadOnlyList<PlaidLinkTarget>? linkTargets = null,
    IReadOnlyList<PlaidConfirmedRemoval>? confirmedRemovals = null,
    IFundProfileTenancyRegistry? tenancy = null) : IFinancialActivityDelivery
{
    IReadOnlyList<FinancialSyncScope> IFinancialActivityDelivery.Streams => bindings.Select(b => b.Scope).ToArray();

    Task<Meridian.Storage.FundAccounts.FinancialMonitorScope> IFinancialActivityDelivery.ResolveDeliveryAsync(
        FinancialSyncScope stream, CancellationToken ct)
    {
        if (RequireBinding(stream.ItemId).Scope != stream)
            throw Denied();
        return DeliveryScopeAsync(stream.ItemId, ct);
    }

    internal IReadOnlyList<PlaidConnectionBinding> Bindings => bindings;
    internal bool Governed => LinkTargets.Count != 0 || bindings.Count != 0 ||
        (policy ?? ProviderCredentialOwnershipPolicy.ForCurrentEnvironment()).ProhibitsLegacy("plaid") ||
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

        var context = callerContext.RequireIdentity();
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
            var caller = callerContext.RequireIdentity();
            if (caller.TenantId != binding.TenantId || caller.CompanyId != binding.CompanyId)
                throw Denied();
            actor = caller.Actor;
        }

        var scope = RequireCredentialScope(config.LoadRequired(), binding);
        var (targets, names) = await ResolveAccountsAsync(binding, background, ct).ConfigureAwait(false);
        var read = await ReadCredentialsAsync(scope, ct).ConfigureAwait(false);
        return new(binding, scope, read, new(read.Get("ClientId")!, read.Get("Secret")!, options.Environment), actor, targets, names);
    }

    private async Task<ProviderCredentialReadResult> ReadCredentialsAsync(ProviderCredentialScope scope, CancellationToken ct)
    {
        if (vault is not IScopedProviderCredentialStore scoped)
            throw Denied();
        var read = await scoped.ReadScopedAsync("plaid", scope, ct).ConfigureAwait(false);
        if (read is null || read.Environment != scope.Environment || read.ExternalAccountId != scope.ExternalAccountId ||
            string.IsNullOrWhiteSpace(read.CredentialGeneration) || string.IsNullOrWhiteSpace(read.Get("ClientId")) ||
            string.IsNullOrWhiteSpace(read.Get("Secret")))
            throw Denied();
        return read;
    }

    private ProviderCredentialScope RequireCredentialScope(AppConfig current, PlaidConnectionBinding binding)
    {
        var scope = ProviderRuntimeCredentialService.RequireScope(current, "plaid", binding.ConnectionId, binding.TenantId);
        if (scope.ConnectionId != binding.ConnectionId || scope.Environment != binding.Environment ||
            scope.ExternalAccountId != binding.ExternalAccountId || scope.Environment != options.Environment.ToString().ToLowerInvariant() ||
            accounts is null)
            throw Denied();
        return scope;
    }

    /// <summary>
    /// How far host configuration authorizes a connection. Reads no secret and no account; each link
    /// and sync still checks the caller, the mapped accounts and the saved credentials.
    /// </summary>
    internal PlaidConnectionAuthority DescribeAuthority(AppConfig current, ProviderConnectionConfig connection)
    {
        var named = bindings.Where(b => b.TenantId == connection.TenantId && b.ConnectionId == connection.ConnectionId).ToArray();
        if (named.Length == 0)
        {
            var target = LinkTargets.FirstOrDefault(t => t.TenantId == connection.TenantId && t.ConnectionId == connection.ConnectionId);
            if (target is null)
                return PlaidConnectionAuthority.NotNamed;
            try
            {
                _ = RequireLinkScope(current, target);
                return PlaidConnectionAuthority.LinkOnly;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or InvalidDataException or ArgumentException)
            {
                return PlaidConnectionAuthority.Mismatched;
            }
        }
        return named.Any(binding =>
        {
            try
            {
                _ = RequireBinding(binding.ItemId);
                _ = RequireCredentialScope(current, binding);
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or InvalidDataException or ArgumentException)
            {
                return false;
            }
        }) ? PlaidConnectionAuthority.Authorized : PlaidConnectionAuthority.Mismatched;
    }

    // Retained receipts can be delivered during an outage without opening the credential vault.
    internal async Task<Meridian.Storage.FundAccounts.FinancialMonitorScope> DeliveryScopeAsync(string itemId, CancellationToken ct)
    {
        var binding = RequireBinding(itemId);
        var (targets, _) = await ResolveAccountsAsync(binding, true, ct).ConfigureAwait(false);
        return new(binding.Scope, targets);
    }

    private async Task<(List<FinancialAccountBinding>, Dictionary<Guid, string>)> ResolveAccountsAsync(
        PlaidConnectionBinding binding, bool background, CancellationToken ct, AccountSummaryDto? selected = null)
    {
        if (accounts is null)
            throw Denied();
        var targets = new List<FinancialAccountBinding>();
        var names = new Dictionary<Guid, string>();
        foreach (var (external, id) in binding.Accounts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!background && !await callerContext.CanAccessAsync(id, ct).ConfigureAwait(false))
                throw Denied();
            var target = await accounts.GetAccountAsync(id, ct).ConfigureAwait(false);
            if (target?.AccountType != AccountTypeDto.Bank || !target.IsActive || target.AccountId != id ||
                target.OperationalStatus != AccountOperationalStatusDto.Active || target.EntityId is not Guid entity ||
                string.IsNullOrWhiteSpace(external))
                throw Denied();
            // A mapping can change while the operator opens a profile. Do not join a different
            // fund or an entity-only account to the fund the operator was authorized to review.
            if (selected is not null && selected.AccountId == id && selected.FundId != target.FundId)
                throw Denied();
            // Entity-only bank accounts retain their explicit host binding. A fund-owned
            // account additionally requires a positive ownership check, including for admins
            // and background jobs. An unavailable registry cannot authorize that fund.
            if (target.FundId is { } fund)
            {
                if (tenancy is null || fund == Guid.Empty)
                    throw Denied();
                var owner = await tenancy.ResolveAsync(fund.ToString("D"), ct).ConfigureAwait(false);
                if (owner is null || !owner.IsHeldBy(binding.TenantId) || owner.CompanyId != binding.CompanyId)
                    throw Denied();
            }
            targets.Add(new(external, id, entity, target.BaseCurrency));
            names[id] = target.DisplayName;
        }

        return (targets, names);
    }

    internal async Task SaveTokenAsync(PlaidScopedAccess access, string tokenKey, string token, CancellationToken ct)
    {
        using var lease = await RecheckAsync(access, false, ct).ConfigureAwait(false);
        var request = new ProviderCredentialSaveRequest("plaid", new Dictionary<string, string?> { [tokenKey] = token },
            access.Binding.Environment, access.Actor);
        await ((IScopedProviderCredentialStore)vault).SaveScopedRotatedCredentialsAsync(
            request, access.CredentialScope, access.Read, ct).ConfigureAwait(false);
    }

    internal async Task<bool> CanManageAsync(PlaidScopedAccess access, CancellationToken ct)
    {
        foreach (var account in access.Accounts)
            if (!await callerContext.CanAccessAsync(account.AccountId, ct, true).ConfigureAwait(false))
                return false;
        return true;
    }

    internal static UnauthorizedAccessException Denied() => new("The financial connection is unavailable in this scope.");
}
