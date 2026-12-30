using Meridian.Contracts.FundStructure;
using Meridian.Ui.Shared.Contracts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class FamilyOfficeReadService
{
    /// <summary>
    /// Returns for the accounts counted in the total, by owner and by account. The result is null when
    /// <paramref name="canRead"/> refuses any investment account of the household.
    /// </summary>
    public async Task<FamilyReturnsDto?> GetReturnsAsync(
        Func<Guid, Task<bool>> canRead, DateOnly? from = null, DateOnly? to = null, Guid? familyOfficeId = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(canRead);
        var overview = await GetOverviewAsync(ct, familyOfficeId).ConfigureAwait(false);
        var types = overview.Accounts.ToDictionary(static account => account.AccountId, static account => account.AccountType);
        bool IsBank(FamilyAccountCoverageDto row) => types.GetValueOrDefault(row.AccountId) == nameof(AccountTypeDto.Bank);

        var notes = new List<string>();
        var real = (overview.AccountCoverage ?? []).Where(static row =>
            row.State is not (FamilyAccountCoverageStates.Paper or FamilyAccountCoverageStates.Unassigned)).ToArray();
        var investment = real.Where(row => !IsBank(row)).ToArray();
        foreach (var row in investment)
        {
            if (!await canRead(Guid.Parse(row.AccountId)).ConfigureAwait(false))
                return null;
        }

        if (investment.Length < real.Length)
            notes.Add("Bank accounts are not measured. Money moved between a bank account and an investment account counts as paid in or taken out.");
        var counted = investment.Where(static row => row.IsInTotal).ToArray();
        if (counted.Length < investment.Length)
            notes.Add($"{counted.Length} of {investment.Length} investment accounts are counted in the total and measured. Left out: "
                + string.Join(", ", investment.Where(static row => !row.IsInTotal).Select(static row => row.DisplayName)) + ".");

        var scopes = new List<FamilyReturnScopeDto>();
        if (_returnHistory is null)
            notes.Add("The brokerage history service is not registered, so returns cannot be measured.");
        else if (counted.Length > 0)
        {
            static HouseholdReturns.Account Account(FamilyAccountCoverageDto row) => new(Guid.Parse(row.AccountId), row.DisplayName);
            var returns = new HouseholdReturns(_returnHistory, [.. investment.Select(Account)], overview.BaseCurrency, from, to);
            scopes.Add(await returns.MeasureAsync("Total", overview.FamilyOfficeId, overview.DisplayName,
                [.. counted.Select(Account)], ct).ConfigureAwait(false));
            foreach (var owner in counted.GroupBy(static row => row.OwnerEntityId)
                .OrderBy(static group => group.First().OwnerName ?? "No recorded owner", StringComparer.OrdinalIgnoreCase))
                scopes.Add(await returns.MeasureAsync("Entity", owner.Key ?? "unassigned", owner.First().OwnerName ?? "No recorded owner",
                    [.. owner.Select(Account)], ct).ConfigureAwait(false));
            foreach (var row in counted)
                scopes.Add(await returns.MeasureAsync("Account", row.AccountId, row.DisplayName, [Account(row)], ct).ConfigureAwait(false));
        }

        return new FamilyReturnsDto(overview.FamilyOfficeId, overview.DisplayName, overview.BaseCurrency, scopes, notes, _timeProvider.GetUtcNow());
    }
}
