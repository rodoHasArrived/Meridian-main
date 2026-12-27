using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Microsoft.Extensions.Configuration;

namespace Meridian.Ui.Shared.Services;

internal sealed record PlaidInvestmentTarget(string TenantId, string CompanyId, string ConnectionId,
    string ItemId, string PlaidAccountId, Guid FundAccountId, Guid? BrokerLinkId)
{
    internal static PlaidInvestmentTarget[] Read(IConfiguration configuration)
    {
        var targets = configuration.GetSection("Plaid:FinancialSync:InvestmentBindings").GetChildren().Select(section =>
        {
            string Required(string key) => !string.IsNullOrWhiteSpace(section[key])
                ? section[key]! : throw new InvalidDataException($"Incomplete investment binding ({key}).");
            Guid Id(string key) => Guid.TryParse(Required(key), out var id) && id != Guid.Empty
                ? id : throw new InvalidDataException($"Invalid investment binding ({key}).");
            return new PlaidInvestmentTarget(Required("TenantId"), Required("CompanyId"), Required("ConnectionId"),
                Required("ItemId"), Required("PlaidAccountId"), Id("FundAccountId"),
                section["BrokerLinkId"] is null ? null : Id("BrokerLinkId"));
        }).ToArray();
        if (targets.Select(t => t.ItemId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length ||
            targets.Select(t => t.FundAccountId).Distinct().Count() != targets.Length ||
            targets.Select(t => t.PlaidAccountId).Distinct(StringComparer.Ordinal).Count() != targets.Length)
            throw new InvalidDataException("Each investment item and account must have exactly one mapping.");
        return targets;
    }
}

/// <summary>Consented, one-account comparisons. This service has no position or journal writer.</summary>
internal sealed class PlaidInvestmentReviewService(
    PlaidSyncScopeResolver scopes, IFinancialSyncCaller caller, IFundAccountService accounts,
    IFundProfileTenancyRegistry tenancy, IPlaidClient client, IPlaidConnectionRepository repository,
    PlaidOptions options, IReadOnlyList<PlaidInvestmentTarget> targets,
    Func<Guid, CancellationToken, Task<FundAccountBrokerageSyncActivityDto?>> brokerRead)
{
    private IPlaidInvestmentRepository Retained => repository as IPlaidInvestmentRepository
        ?? throw new InvalidOperationException("Investment retention is unavailable.");

    private sealed record Access(PlaidInvestmentTarget Target, PlaidLinkAccess Link, PlaidItemDto Item,
        AccountSummaryDto Account, string Key, string Version, bool CanRead, PlaidInvestmentCapture? Capture);

    internal async Task<IReadOnlyList<PlaidInvestmentReview>> ListAsync(CancellationToken ct)
    {
        var identity = caller.RequireIdentity();
        if (!caller.CanManageLinks)
            throw PlaidSyncScopeResolver.Denied();
        var result = new List<PlaidInvestmentReview>();
        foreach (var target in targets.Where(t => t.TenantId == identity.TenantId && t.CompanyId == identity.CompanyId))
        {
            try
            {
                await using var lease = await repository.AcquireItemSyncLeaseAsync(target.ItemId, ct).ConfigureAwait(false);
                var access = await ResolveAsync(target, ct).ConfigureAwait(false);
                var capture = access.CanRead ? access.Capture?.Source : null;
                var activity = capture is not null && target.BrokerLinkId.HasValue
                    ? await brokerRead(target.FundAccountId, ct).ConfigureAwait(false) : null;
                using var current = await scopes.RecheckLinkAsync(access.Link, ct).ConfigureAwait(false);
                if (!await caller.CanAccessAsync(target.FundAccountId, ct, true).ConfigureAwait(false) ||
                    (access.CanRead && !await caller.CanViewHoldingsAsync(target.FundAccountId).ConfigureAwait(false)) ||
                    (capture is not null && access.Item.ConsentExpiresAt <= DateTimeOffset.UtcNow))
                    continue;
                var comparison = InvestmentComparison.Build(target, capture, activity);
                result.Add(new(target.ItemId, target.ConnectionId, access.Item.InstitutionName,
                    target.PlaidAccountId, target.FundAccountId, access.Account.DisplayName, access.Version,
                    access.CanRead, access.Item.InvestmentBindingKey is not null, access.Item.ConsentExpiresAt,
                    capture?.ReadAt, capture?.RequestId, comparison.Broker, comparison.ReadAt, comparison.Status, comparison.Rows));
            }
            catch (UnauthorizedAccessException) { /* Neither existence nor account details cross a scope. */ }
        }
        return result;
    }

    internal async Task ApplyAsync(string itemId, PlaidInvestmentAction action, bool forget, CancellationToken ct)
    {
        var target = targets.SingleOrDefault(t => t.ItemId == itemId) ?? throw PlaidSyncScopeResolver.Denied();
        if (action is not { Confirm: true })
            throw new InvalidOperationException("Confirm this action for the selected investment account.");
        await using var lease = await repository.AcquireItemSyncLeaseAsync(itemId, ct).ConfigureAwait(false);
        var before = await ResolveAsync(target, ct).ConfigureAwait(false);
        if (action.Version != before.Version)
            throw new InvalidOperationException("Investment review changed.");
        if (forget)
        {
            using var authority = await scopes.RecheckLinkAsync(before.Link, ct).ConfigureAwait(false);
            await Retained.ForgetInvestmentCaptureAsync(before.Item, before.Link.Target.ExternalAccountId, ct).ConfigureAwait(false);
            return;
        }
        if (!before.CanRead || client is not IPlaidHoldingReader reader)
            throw PlaidSyncScopeResolver.Denied();

        var approvedAt = DateTimeOffset.UtcNow;
        PlaidHoldingRead source;
        try
        {
            source = await reader.ReadHoldingsAsync(before.Link.Credentials, before.Link.Read.Get(before.Item.AccessTokenKey)!,
                itemId, target.PlaidAccountId, ct).ConfigureAwait(false);
        }
        catch (PlaidProviderException ex) when (ex.ItemAccessLost || ex.Kind == PlaidFailureKind.ConsentRequired)
        {
            await repository.UpdateItemStatusAsync(itemId, PlaidItemStatusDto.RequiresUpdate, null, null, null,
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        var after = await ResolveAsync(target, ct).ConfigureAwait(false);
        if (!after.CanRead || before.Version != after.Version || before.Item != after.Item ||
            before.Link.Actor != after.Link.Actor || source.ItemId != itemId || source.PlaidAccountId != target.PlaidAccountId ||
            source.ReadAt < approvedAt || string.IsNullOrWhiteSpace(source.RequestId))
            throw PlaidSyncScopeResolver.Denied();
        using var config = await scopes.RecheckLinkAsync(after.Link, ct).ConfigureAwait(false);
        await Retained.SaveInvestmentCaptureAsync(after.Item,
            new(after.Key, target.FundAccountId, after.Account.EntityId!.Value, approvedAt, after.Link.Actor, source), ct)
            .ConfigureAwait(false);
    }

    private async Task<Access> ResolveAsync(PlaidInvestmentTarget target, CancellationToken ct)
    {
        var identity = caller.RequireIdentity();
        if (!caller.CanManageLinks || target.TenantId != identity.TenantId || target.CompanyId != identity.CompanyId ||
            !await caller.CanAccessAsync(target.FundAccountId, ct, true).ConfigureAwait(false) ||
            scopes.Bindings.Any(b => b.ItemId.Equals(target.ItemId, StringComparison.OrdinalIgnoreCase) ||
                b.Accounts.ContainsKey(target.PlaidAccountId) || b.Accounts.Values.Contains(target.FundAccountId)))
            throw PlaidSyncScopeResolver.Denied();

        var account = await accounts.GetAccountAsync(target.FundAccountId, ct).ConfigureAwait(false);
        if (account is not
            {
                IsActive: true, OperationalStatus: AccountOperationalStatusDto.Active,
                AccountType: AccountTypeDto.Brokerage, FundId: { } fund, EntityId: { } entity
            } ||
            account.AccountId != target.FundAccountId || fund == Guid.Empty || entity == Guid.Empty ||
            account.EffectiveFrom > DateTimeOffset.UtcNow || account.EffectiveTo <= DateTimeOffset.UtcNow)
            throw PlaidSyncScopeResolver.Denied();
        var owner = await tenancy.ResolveAsync(fund.ToString("D"), ct).ConfigureAwait(false);
        if (owner is null || !owner.IsHeldBy(target.TenantId) || owner.CompanyId != target.CompanyId)
            throw PlaidSyncScopeResolver.Denied();

        var link = await scopes.ForNewLinkAsync(target.ConnectionId, null, ct).ConfigureAwait(false)
            ?? throw PlaidSyncScopeResolver.Denied();
        var item = await repository.GetItemAsync(target.ItemId, ct).ConfigureAwait(false);
        var key = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { target, link.Target.ExternalAccountId, fund, entity }));
        var first = item?.InvestmentBindingKey is null;
        if (item is null || item.FinancialOwnerKey != link.Target.OwnerKey(target.ItemId) || item.Environment != options.Environment ||
            item.AccessTokenKey != FilePlaidConnectionRepository.BuildAccessTokenKey(target.ItemId) ||
            (first ? item.Status != PlaidItemStatusDto.PendingMapping || item.PendingExternalAccountId != link.Target.ExternalAccountId :
                item.InvestmentBindingKey != key || item.PendingExternalAccountId is not null))
            throw PlaidSyncScopeResolver.Denied();

        var linked = await repository.ListAccountsAsync(target.ItemId, ct).ConfigureAwait(false);
        if (linked is not [{ Type: "investment" } selected] || selected.PlaidAccountId != target.PlaidAccountId ||
            selected.ItemId != target.ItemId || (first ? selected.MeridianAccountId.HasValue || selected.EntityId.HasValue :
                selected.MeridianAccountId != account.AccountId || selected.EntityId != entity))
            throw PlaidSyncScopeResolver.Denied();

        var canView = await caller.CanViewHoldingsAsync(target.FundAccountId).ConfigureAwait(false);
        var retained = canView ? await Retained.GetInvestmentCaptureAsync(target.ItemId, ct).ConfigureAwait(false) : null;
        if (retained is not null && (retained.BindingKey != key || retained.Source.PlaidAccountId != target.PlaidAccountId ||
            retained.EntityId != entity || retained.FundAccountId != account.AccountId))
            throw PlaidSyncScopeResolver.Denied();
        var version = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            key,
            item.LinkedAt,
            item.Status,
            item.ConsentExpiresAt,
            item.InvestmentRevision,
            link.Read.CredentialGeneration,
            ApprovedAt = retained?.ApprovedAt,
            RequestId = retained?.Source.RequestId
        }));
        var canRead = canView && options.EnableInvestments && client is IPlaidHoldingReader &&
            (first || item.Status == PlaidItemStatusDto.InvestmentOnly) &&
            !string.IsNullOrWhiteSpace(link.Read.Get(item.AccessTokenKey)) && !(item.ConsentExpiresAt <= DateTimeOffset.UtcNow);
        return new(target, link, item, account, key, version, canRead, retained);
    }
}
