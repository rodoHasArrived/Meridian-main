using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;

namespace Meridian.Application.Integrations;

public sealed partial class PlaidSyncScopeResolver
{
    internal const string ValidatedPlaidSource = "PlaidCurrentDepositV1";
    internal const string ValidatedPlaidTestSource = "PlaidTestDepositV1";

    // Describe the retained mapping only. Do not read secrets, refresh data or infer
    // ownership from the account holder's name, institution or last four digits.
    internal async Task<ProfileBankLinkDto?> ReadProfileBankLinkAsync(AccountSummaryDto account,
        IPlaidConnectionRepository repository, AccountBalanceSnapshotDto? balance, DateTimeOffset now, CancellationToken ct)
    {
        var caller = callerContext.RequireIdentity();
        var matches = bindings.Where(b => b.TenantId == caller.TenantId && b.CompanyId == caller.CompanyId &&
            b.Accounts.Values.Contains(account.AccountId)).ToArray();
        if (matches.Length == 0)
            return null;
        if (matches.Length != 1)
            throw Denied();
        var binding = RequireBinding(matches[0].ItemId);
        _ = RequireCredentialScope(config.LoadRequired(), binding);
        var (targets, _) = await ResolveAccountsAsync(binding, false, ct, account).ConfigureAwait(false);
        var target = targets.Single(t => t.AccountId == account.AccountId);
        if (target.EntityId != account.EntityId || target.Currency != account.BaseCurrency)
            throw Denied();

        var item = await repository.GetItemAsync(binding.ItemId, ct).ConfigureAwait(false);
        if (item is null || item.ItemId != binding.ItemId || item.Environment != options.Environment ||
            item.Status != PlaidItemStatusDto.Linked || item.ConsentExpiresAt <= now || item.LinkedAt > now ||
            item.FinancialOwnerKey != binding.Scope.Key || item.PendingExternalAccountId is not null ||
            item.InvestmentBindingKey is not null || item.MappingPending)
            throw Denied();
        var rows = await repository.ListAccountsAsync(item.ItemId, ct).ConfigureAwait(false);
        var mapped = rows.Where(row => row.MeridianAccountId == account.AccountId ||
            row.PlaidAccountId == target.ExternalAccountId).ToArray();
        if (mapped.Length != 1 || mapped[0].ItemId != item.ItemId || mapped[0].EntityId != account.EntityId ||
            !string.Equals(mapped[0].Type, "depository", StringComparison.OrdinalIgnoreCase) ||
            mapped[0].MeridianAccountId != account.AccountId || mapped[0].PlaidAccountId != target.ExternalAccountId)
            throw Denied();
        // A deposit from before a remap can share today's date, institution and last four digits.
        // Test snapshots do not distinguish sandbox from development. Cached reads have no environment.
        bool? matchesBalance = balance switch
        {
            { Source: ValidatedPlaidSource or ValidatedPlaidTestSource } when
                balance.ExternalReference != target.ExternalAccountId || balance.FetchedAt is null ||
                balance.FetchedAt < item.LinkedAt || balance.AccountId != account.AccountId ||
                balance.FundId != account.FundId => false,
            { Source: ValidatedPlaidSource } => item.Environment == PlaidEnvironmentDto.Production,
            { Source: ValidatedPlaidTestSource } when item.Environment == PlaidEnvironmentDto.Production => false,
            _ => null
        };
        return new(item.Environment.ToString(), item.Status.ToString(), item.LinkedAt, matchesBalance);
    }
}
