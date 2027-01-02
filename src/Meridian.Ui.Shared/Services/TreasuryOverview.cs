using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Banking;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;
using Meridian.FinancialOperations.Banking;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Ui.Shared.Services;

/// <summary>Uses retained account observations. No aggregator holdings or undrawn facilities enter totals.</summary>
internal static partial class TreasuryOverview
{
    private static string Version(object data) => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(data));
    private static string? Currency(string? code) =>
        ProviderCurrencyCodes.TryNormalizeMajorUnit(code, out var stated, out _) &&
        CurrencyCodeCatalog.TryNormalizeCurrent(stated, out var currency) ? currency : null;
    private static string? Number(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);
    private static decimal? Parse(string? value) =>
        value is null ? null : decimal.Parse(value, CultureInfo.InvariantCulture);

    internal static TreasuryCashRead Cash(AccountBalanceSnapshotDto balance) => Cash(balance, Number);

    internal static TreasuryCashRead Cash(AccountBalanceSnapshotDto balance, Func<decimal?, string?> amount) => new(
        balance.SnapshotId, amount(balance.CashBalance), amount(TreasuryCashBasis.ReportedSettlement(balance)),
        Currency(balance.Currency), balance.AsOfDate, balance.RecordedAt, balance.Source, balance.ProviderBalanceAt, balance.FetchedAt);

    internal static bool FromPlaid(AccountBalanceSnapshotDto? row) =>
        row?.Source?.Trim().StartsWith("Plaid", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool FromBroker(AccountBalanceSnapshotDto? row) =>
        row?.Source?.Trim().StartsWith("brokerage-sync:", StringComparison.OrdinalIgnoreCase) == true;

    private static bool VerifiedDeposit(AccountBalanceSnapshotDto row) =>
        row.Source is BankBalanceEvidence.ValidatedPlaidSource or BankBalanceEvidence.ValidatedPlaidTestSource &&
        !string.IsNullOrWhiteSpace(row.ExternalReference);

    // Reconfirm the institution after a bank remap. An ambiguous read has no stable identity.
    internal static string? BankVersion(AccountBalanceSnapshotDto? row)
    {
        if (row is null || !FromPlaid(row))
            return null;
        return VerifiedDeposit(row)
            ? Version(new { row.Source, row.ExternalReference })
            : Version(new { row.Source, row.SnapshotId });
    }

    internal static TreasuryCashRead CompareCash(AccountBalanceSnapshotDto selected, AccountBalanceSnapshotDto read)
    {
        var result = Cash(read);
        if (selected.SnapshotId == read.SnapshotId || selected.AccountId != read.AccountId || selected.FundId != read.FundId ||
            result.Currency is null || Currency(selected.Currency) != result.Currency || read.AsOfDate > selected.AsOfDate ||
            read.AsOfDate == selected.AsOfDate && read.RecordedAt > selected.RecordedAt)
            return result;

        // A cached Plaid balance has no verified environment. Never compare it to a fresh read.
        if ((FromPlaid(selected) || FromPlaid(read)) &&
            (!VerifiedDeposit(selected) || !VerifiedDeposit(read) || selected.Source != read.Source ||
                selected.ExternalReference != read.ExternalReference))
            return result;

        // Reusing a fund account for a different broker must not imply a continuous cash balance.
        if ((FromBroker(selected) || FromBroker(read)) && (selected.Source != read.Source ||
            string.IsNullOrWhiteSpace(selected.ExternalReference) || selected.ExternalReference != read.ExternalReference))
            return result;

        return result with
        {
            SelectedLessRead = Number(TreasuryAmount.SumExact([selected.CashBalance, -read.CashBalance]))
        };
    }

    internal static string? InstitutionCashExclusion(AccountBalanceSnapshotDto? balance, string? brokerEnvironment,
        bool verifiedBrokerOrigin)
    {
        if (FromBroker(balance) &&
            (!verifiedBrokerOrigin || !string.Equals(brokerEnvironment, "live", StringComparison.OrdinalIgnoreCase)))
            return "A verified balance from the current live broker link is required for institution totals.";
        if (balance is not null && FromPlaid(balance) &&
            (!VerifiedDeposit(balance) || balance.Source != BankBalanceEvidence.ValidatedPlaidSource))
            return "A verified production deposit account is required for institution totals.";
        return null;
    }

    internal static string FacilityVersion(ExternalLiabilityObservationDto observation) =>
        Version(new { observation.FacilityId, observation.LenderName, observation.FacilityKind, observation.Currency });

    internal static async Task<TreasuryOverviewDto> ReadAsync(
        ExternalLiabilityListDto liabilities, TreasuryRegister records, IAccountQueryService query,
        Guid fund, IReadOnlyList<AccountSummaryDto> accounts, IReadOnlySet<Guid> tradeAccess,
        BrokeragePortfolioSyncService? sync, CancellationToken ct)
    {
        var observations = new Dictionary<Guid, AccountBalanceSnapshotDto?>();
        foreach (var account in accounts)
        {
            var balance = await query.GetLatestBalanceSnapshotAsync(account.AccountId, ct).ConfigureAwait(false);
            if (account.FundId != fund || balance is not null &&
                (balance.AccountId != account.AccountId || balance.FundId != fund || balance.SnapshotId == Guid.Empty))
                throw new InvalidDataException("The account balance is outside the selected scope.");
            observations.Add(account.AccountId, balance);
        }
        var register = records with
        {
            Institutions = records.Institutions.Where(e => e.Observation.AccountId is not { } id || observations.ContainsKey(id)).ToArray(),
            Pledges = records.Pledges.Where(e => tradeAccess.Contains(e.Observation.AccountId) &&
                observations.ContainsKey(e.Observation.AccountId)).ToArray(),
            Funding = records.Funding.Where(e => observations.ContainsKey(e.Observation.AccountId)).ToArray()
        };
        var subjects = accounts.Select(account =>
            FundOperationsWorkspaceReadService.ToScopeRow(account, observations[account.AccountId])).ToArray();
        var evidence = await TreasuryAccountScope.ReadEvidenceAsync(subjects, sync, ct, selected: observations).ConfigureAwait(false);
        var scope = TreasuryAccountScope.Resolve(subjects, evidence);
        var cashIds = scope.Counted.Select(row => row.AccountId).ToHashSet();
        var uniqueLinks = UniqueVisibleLinks(scope.States.Values, tradeAccess);
        var marginIds = scope.MarginAccounts.Select(row => row.AccountId).ToHashSet();
        var notes = new List<string>(scope.Notes);
        var reviews = new List<TreasuryAccountReview>();
        var current = CurrentPledges(register);
        foreach (var account in accounts.OrderBy(a => a.AccountCode, StringComparer.Ordinal))
        {
            var id = account.AccountId;
            var state = scope.States.GetValueOrDefault(id);
            var allow = tradeAccess.Contains(id) && sync is not null;
            var balance = observations[id];
            var version = Version(new
            {
                account.AccountId,
                account.AccountCode,
                account.BaseCurrency,
                account.Institution,
                account.AccountType,
                Link = state?.LinkId,
                Provider = state?.ProviderId,
                Connection = state?.ConnectionId,
                External = state?.ExternalAccountId,
                Environment = state?.Environment,
                Bank = BankVersion(balance)
            });
            var margin = TreasuryMarginBasis.CanCarryMargin(account.AccountType);
            var marginExcluded = !margin ? "Not a margin account." : !allow ? "Broker reports unavailable." :
                !marginIds.Contains(id) ? "Duplicate or test account." :
                !string.Equals(state?.Environment, "live", StringComparison.OrdinalIgnoreCase)
                    ? "A live broker account is unconfirmed." : null;
            var counted = cashIds.Contains(id);
            var omitted = !counted ? scope.LeftOut.GetValueOrDefault(id) ?? "Excluded by treasury account review." :
                balance is not null && Currency(balance.Currency) is null ? "Observed currency unknown." : null;
            omitted ??= InstitutionCashExclusion(balance, state?.Environment, evidence.VerifiedOrigins.Contains(id));
            var unique = uniqueLinks.Contains(id);
            var active = allow && counted && unique && state?.LinkId is { } verified && verified != Guid.Empty
                ? await sync!.GetAccountingEvidenceAsync(id, ct).ConfigureAwait(false) : null;
            if (active is not null && sync is not null)
            {
                var time = active.PortfolioRetrievedAt ?? active.SyncedAt;
                if (time > sync.Now || sync.Now - time > sync.StaleAfter)
                    active = null;
            }
            var (holdings, note) = Holdings(id, allow ? state : null, active, current);
            if (allow && !unique && state is not null)
                note = "A unique broker account link is required to verify pledged and available quantities.";
            reviews.Add(new(id, account.DisplayName ?? account.AccountCode, account.AccountCode, account.Institution,
                version, account.BaseCurrency, balance is null ? null : Cash(balance), omitted,
                allow ? state?.ProviderId : null, allow ? state?.Environment : null,
                allow && state?.ReportedAt is not null ? Number(state.MarginDebit) : null,
                allow ? Currency(state?.Currency) : null, allow ? state?.ReportedAt : null,
                marginExcluded, holdings, note)
            {
                IsBank = account.AccountType == AccountTypeDto.Bank,
                SupportsPhysicalProfile = PhysicalAccountProfileQuery.Supports(account.AccountType)
            });
        }
        return Build(liabilities, register, reviews, notes);
    }

    // Resolve duplicate active links before applying trade grants. An unseen pledge on a second
    // local account must not turn into an apparently free quantity on the cash representative.
    internal static HashSet<Guid> UniqueVisibleLinks(IEnumerable<BrokerReportedAccountStateDto> states,
        IReadOnlySet<Guid> tradeAccess) =>
        BrokerFinancingCapacity.GroupSameAccount(states)
            .Where(group => group.Length == 1 && tradeAccess.Contains(group[0].FundAccountId))
            .Select(group => group[0].FundAccountId).ToHashSet();

    internal static RecordHoldingPledgeRequest[] CurrentPledges(TreasuryRegister register)
    {
        var superseded = register.Pledges.Select(p => p.Observation.Supersedes).OfType<Guid>().ToHashSet();
        return register.Pledges.Select(e => e.Observation).Where(p => !superseded.Contains(p.ObservationId)).ToArray();
    }

    internal static (IReadOnlyList<TreasuryHolding> Rows, string? Note) Holdings(Guid accountId,
        BrokerReportedAccountStateDto? state, FundAccountBrokerageSyncActivityDto? activity,
        IReadOnlyList<RecordHoldingPledgeRequest> pledges)
    {
        if (state?.LinkId is not { } linkId || linkId == Guid.Empty || activity is null ||
            activity.FundAccountId != accountId || activity.Link.FundAccountId != accountId || state.FundAccountId != accountId ||
            activity.Link.LinkId != linkId || state.ProviderId != activity.Link.ProviderId ||
            state.ConnectionId != activity.Link.ConnectionId || state.Environment != activity.Link.Environment ||
            state.ExternalAccountId != activity.Link.ExternalAccountId || state.SyncedAt != activity.SyncedAt ||
            !string.Equals(activity.Link.Environment, "live", StringComparison.OrdinalIgnoreCase) ||
            activity.Status.PortfolioReceived != true || activity.Status.PortfolioComplete != true ||
            activity.Status.LinkId != linkId || activity.Status.IsStale || !state.IsComplete)
            return ([], "A current, complete live holding report on an explicit link is required.");
        var rows = new List<TreasuryHolding>();
        var duplicates = 0;
        var groups = activity.Positions.GroupBy(position => Version(new
        {
            accountId,
            linkId,
            position.PositionId,
            position.Symbol,
            position.AssetClass,
            position.Currency,
            SecurityId = position.Security?.SecurityId
        })).ToArray();
        var unique = groups.Where(g => g.Count() == 1 && !string.IsNullOrWhiteSpace(g.First().Symbol))
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var unverified = pledges.Any(p => p.AccountId == accountId && p.Quantity > 0m &&
            (p.LinkId != linkId || !unique.Contains(p.HoldingId)));
        foreach (var group in groups)
        {
            if (group.Count() != 1 || string.IsNullOrWhiteSpace(group.First().Symbol))
            {
                duplicates++;
                continue;
            }
            var position = group.Single();
            var matched = pledges.Where(p => p.AccountId == accountId && p.LinkId == linkId && p.HoldingId == group.Key).ToArray();
            var pledged = TreasuryAmount.SumExact(matched.Select(p => p.Quantity).Prepend(0m))
                ?? throw new InvalidDataException("Combined pledge quantity is not representable.");
            if (position.Quantity <= 0m && pledged == 0m)
                continue;
            var readAt = activity.PortfolioRetrievedAt ?? activity.SyncedAt;
            var warning = pledged > position.Quantity ? "Pledged quantity exceeds the holding. Verify both records." :
                unverified ? "An earlier pledge cannot be matched to a current holding. Verify the account before relying on free quantities." :
                matched.Any(p => p.Quantity > 0 && p.AsOf > DateOnly.FromDateTime(readAt.UtcDateTime))
                    ? "The pledge is newer than the holding. Refresh the broker." : null;
            var unpledged = warning is null ? TreasuryAmount.SumExact([position.Quantity, -pledged]) : null;
            if (unpledged is null)
                warning ??= "The remaining quantity cannot be displayed exactly.";
            rows.Add(new(group.Key, linkId, position.Symbol, Currency(position.Currency),
                Number(position.Quantity)!, readAt, Number(pledged)!, Number(unpledged), warning));
        }
        return (rows, duplicates > 0 ? "Some positions have ambiguous identities and cannot be pledged." : null);
    }
}
