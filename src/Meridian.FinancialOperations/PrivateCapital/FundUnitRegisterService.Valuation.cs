using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

public sealed partial class FundUnitRegisterService
{
    private const int MaximumValuationLines = 500;

    /// <summary>
    /// The valuation a dealing for <paramref name="shareClassId"/> on <paramref name="valuationDate"/>
    /// can be priced on, read from the posted ledger instead of typed in. A single-class book gives
    /// its asset and liability balances; a book with several classes gives each class its net assets
    /// after the classes' common prior dealing, less what it distributed since, plus its pro-rata share of
    /// the book's performance since. Class figures that do not add up to the book are not offered.
    /// The capital journals of dealings valued on that date, and of distributions made to the holders
    /// after them, are left out, so the figure is before dealing.
    /// </summary>
    /// <exception cref="NotSupportedException">No ledger journal store is configured.</exception>
    public async Task<FundLedgerValuation> ReadLedgerValuationAsync(PrivateCapitalScopeDto scope, string shareClassId, DateOnly valuationDate,
        CancellationToken ct = default)
    {
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        var classId = PrivateCapitalAuthorityRules.Id(shareClassId, nameof(shareClassId));
        if (valuationDate == default)
            throw new ArgumentException("A valuation date is required.", nameof(valuationDate));
        var classes = await LoadClassesAsync(scope, ct).ConfigureAwait(false);
        if (classes.All(state => state.ShareClassId != classId))
            throw new KeyNotFoundException("No unit register was retained for this class.");
        var posted = await ReadPostedAsync(scope, ct).ConfigureAwait(false);
        var position = LedgerPosition(scope, classes, posted, valuationDate);
        if (position.Foreign.Count > 0 && classes.Count > 1)
            return Unavailable(classId, valuationDate, position.NetAssets,
                $"Account '{position.Foreign[0]}' is evidenced in another functional currency than {scope.Currency}, so the book's movement cannot be allocated.");

        if (classes.Count == 1)
        {
            var balances = position.Balances.Where(static pair => pair.Value != 0m).OrderBy(static pair => pair.Key.AccountType)
                .ThenBy(static pair => LineId(pair.Key), StringComparer.Ordinal).ToArray();
            if (balances.Length == 0)
                return Unavailable(classId, valuationDate, position.NetAssets, "The ledger holds no asset or liability balance by this date.");
            if (balances.Length > MaximumValuationLines)
                return Unavailable(classId, valuationDate, position.NetAssets,
                    $"The ledger holds {balances.Length} balances, more than the {MaximumValuationLines} lines a dealing takes. Summarise the valuation by asset class instead.");
            var source = $"Ledger book {scope.LedgerBookId:D} journals posted effective to {valuationDate:yyyy-MM-dd} before dealing";
            var lines = balances.Select(pair => new FundValuationLine(LineId(pair.Key),
                pair.Value > 0m ? FundValuationLineKind.Asset : FundValuationLineKind.Liability,
                position.Foreign.Contains(LineId(pair.Key)) ? null : Math.Abs(pair.Value), source)).ToArray();
            return new(classId, valuationDate, FundLedgerValuationBasis.SingleClassBook, position.NetAssets, position.NetAssets, lines, [], null);
        }

        // Several classes share the book: each starts from its own net assets after the classes'
        // common prior dealing and takes its share of the performance the book earned since. A class
        // redeemed in full owns nothing until it is dealt again, so it neither shares nor sets the date.
        var prior = classes.Select(state => (State: state, Dealing: InEffectDealings(state)
            .Where(item => item.Dealing!.Input.ValuationDate < valuationDate).LastOrDefault())).ToArray();
        var dealt = prior.Where(static item => HoldsUnits(item.Dealing)).ToArray();
        if (dealt.Length == 0)
            return Unavailable(classId, valuationDate, position.NetAssets, "No class in this book holds units dealt before this date, so there is no prior class split to allocate by.");
        var common = dealt.Select(static item => item.Dealing!.Dealing!.Input.ValuationDate).Distinct().ToArray();
        if (common.Length != 1)
            return Unavailable(classId, valuationDate, position.NetAssets,
                "The classes were last dealt on different dates, so their shares of the book cannot be read from one prior dealing. Value this class by hand.");
        var priorDate = common[0];
        var performance = Performance(scope, posted, priorDate, valuationDate);
        if (performance is not { } movement)
            return Unavailable(classId, valuationDate, position.NetAssets,
                $"A journal between {priorDate:yyyy-MM-dd} and {valuationDate:yyyy-MM-dd} is evidenced in another functional currency than {scope.Currency}.");
        // The cents a full redemption's rounding left in the book belong to the classes that remain.
        var residual = prior.Where(item => item.Dealing is { } redeemed && !HoldsUnits(redeemed) && redeemed.Dealing!.Input.ValuationDate == priorDate)
            .Sum(static item => item.Dealing!.Dealing!.Strike.NetAssetsAfter ?? 0m);
        movement += residual;
        var shares = prior.Select(item => HoldsUnits(item.Dealing)
            ? new FundClassNavShare(item.State.ShareClassId, item.Dealing!.Dealing!.Strike.NetAssetsAfter ?? 0m, DistributedSince(item.State, item.Dealing, valuationDate))
            : new FundClassNavShare(item.State.ShareClassId, 0m)).ToArray();
        IReadOnlyList<FundClassNavAllocation> allocation;
        try
        {
            allocation = FundClassNavAllocator.Allocate(shares, movement, scope.Currency);
        }
        catch (InvalidOperationException exception)
        {
            return Unavailable(classId, valuationDate, position.NetAssets, exception.Message);
        }
        var total = allocation.Sum(static item => item.NetAssets);
        if (Math.Abs(total - position.NetAssets) > MinorUnit(scope.Currency))
            return Unavailable(classId, valuationDate, position.NetAssets, FormattableString.Invariant(
                $"The classes' net assets after {priorDate:yyyy-MM-dd}, less their distributions, plus the performance since add up to {total} {scope.Currency}, but the ledger states {position.NetAssets} for the book. Post or correct the journals behind the {total - position.NetAssets} difference, or value this class by hand."));
        var share = allocation.Single(item => item.ShareClassId == classId);
        var allocationSource = FormattableString.Invariant(
            $"{FundClassNavAllocator.Method}: {share.Weight:0.##########} of book movement {movement} from {priorDate:yyyy-MM-dd} to {valuationDate:yyyy-MM-dd} in ledger book {scope.LedgerBookId:D}");
        var classLines = new List<FundValuationLine>
        {
            new($"class-net-assets-after:{priorDate:yyyy-MM-dd}", FundValuationLineKind.Asset, share.PriorNetAssets,
                $"Class net assets after the dealing valued {priorDate:yyyy-MM-dd}, from the retained register")
        };
        if (share.Distributed != 0m)
            classLines.Add(new($"class-distributions:{priorDate:yyyy-MM-dd}:{valuationDate:yyyy-MM-dd}", FundValuationLineKind.Liability, share.Distributed,
                $"Distributed to the class's holders since the dealing valued {priorDate:yyyy-MM-dd}, from the retained register"));
        if (share.AllocatedMovement != 0m)
            classLines.Add(new($"allocated-performance:{priorDate:yyyy-MM-dd}:{valuationDate:yyyy-MM-dd}",
                share.AllocatedMovement > 0m ? FundValuationLineKind.Asset : FundValuationLineKind.Liability, Math.Abs(share.AllocatedMovement), allocationSource));
        return new(classId, valuationDate, FundLedgerValuationBasis.ClassAllocation, position.NetAssets, share.NetAssets, classLines, allocation, null);
    }

    /// <summary>
    /// Every dealing in effect in the book compared with the ledger as it reads now. A difference
    /// larger than <paramref name="tolerance"/> (one minor unit of the book currency when omitted)
    /// means a journal dated on or before the valuation date was posted, corrected or revalued after
    /// the strike.
    /// </summary>
    /// <exception cref="NotSupportedException">No ledger journal store is configured.</exception>
    public async Task<FundLedgerValuationCheck> CheckLedgerValuationsAsync(PrivateCapitalScopeDto scope, decimal? tolerance = null, CancellationToken ct = default)
    {
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        if (tolerance is < 0m)
            throw new ArgumentException("The tolerance cannot be negative.", nameof(tolerance));
        var limit = tolerance ?? MinorUnit(scope.Currency);
        var classes = await LoadClassesAsync(scope, ct).ConfigureAwait(false);
        var posted = await ReadPostedAsync(scope, ct).ConfigureAwait(false);
        var dealings = classes.SelectMany(state => InEffectDealings(state).Select(item => (state.ShareClassId, Activity: item))).ToArray();
        var rows = new List<FundLedgerValuationCheckRow>();
        foreach (var date in dealings.GroupBy(static item => item.Activity.Dealing!.Input.ValuationDate).OrderBy(static group => group.Key))
        {
            var atDate = date.ToArray();
            var classIds = atDate.Select(static item => item.ShareClassId).Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            var activities = atDate.Select(static item => item.Activity.ActivityId).ToArray();
            var candidates = StruckNetAssets(classes, atDate.GroupBy(static item => item.ShareClassId, static item => item.Activity, StringComparer.Ordinal), date.Key);
            var struck = candidates[0];
            FundLedgerValuationCheckRow Row(decimal? ledgerNav, FundLedgerValuationCheckStatus status, string? reason) =>
                new(date.Key, classIds, activities, struck, ledgerNav, ledgerNav - struck, status, reason);

            if (posted.Count == 0)
            {
                rows.Add(Row(null, FundLedgerValuationCheckStatus.NotComparable, "The ledger holds no posted journal for this book."));
                continue;
            }
            // In a book of several classes the ledger holds them all, so it compares only with a date every live class dealt on.
            // A class redeemed in full by then holds no net assets to miss.
            var missing = dealings.Where(item => item.Activity.Dealing!.Input.ValuationDate < date.Key && !classIds.Contains(item.ShareClassId))
                .GroupBy(static item => item.ShareClassId, StringComparer.Ordinal).Where(static group => HoldsUnits(group.Last().Activity))
                .Select(static group => group.Key).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
            {
                rows.Add(Row(null, FundLedgerValuationCheckStatus.NotComparable,
                    $"Class {string.Join(", ", missing)} was not dealt on this date, so the book's net assets cannot be compared with this strike."));
                continue;
            }
            var position = LedgerPosition(scope, classes, posted, date.Key);
            if (position.Foreign.Count > 0)
            {
                rows.Add(Row(null, FundLedgerValuationCheckStatus.NotComparable,
                    $"Account '{position.Foreign[0]}' is evidenced in another functional currency than {scope.Currency}."));
                continue;
            }
            // Every dealing on the date has to agree, so the one furthest from the ledger is reported.
            struck = candidates.MaxBy(candidate => Math.Abs(position.NetAssets - candidate));
            var variance = position.NetAssets - struck;
            rows.Add(Math.Abs(variance) <= limit
                ? Row(position.NetAssets, FundLedgerValuationCheckStatus.Agrees, null)
                : Row(position.NetAssets, FundLedgerValuationCheckStatus.Differs, FormattableString.Invariant(
                    $"Struck on net assets of {struck} {scope.Currency}; the ledger now states {position.NetAssets} for the close of {date.Key:yyyy-MM-dd}, a difference of {variance}.")));
        }
        return new(scope, limit, rows);
    }

    /// <summary>
    /// The book's net assets before any dealing valued on the date, as each dealing states them. The
    /// first figure adds each class's first dealing. A class can deal again on a later day at the same
    /// valuation; that valuation already holds what the earlier dealing moved, so it is taken back to
    /// the same point and gives a further figure for the book instead of being added to it.
    /// </summary>
    private static IReadOnlyList<decimal> StruckNetAssets(IReadOnlyList<FundUnitRegisterState> classes,
        IEnumerable<IGrouping<string, FundUnitActivity>> byClass, DateOnly date)
    {
        var groups = byClass.Select(static group => (ShareClassId: group.Key, Dealings: group.ToArray())).ToArray();
        var first = groups.Sum(static group => group.Dealings[0].Dealing!.Strike.NetAssetsBefore ?? 0m);
        var figures = new List<decimal> { first };
        foreach (var (classId, dealings) in groups.Where(static group => group.Dealings.Length > 1))
        {
            var distributions = InEffectDistributions(classes.Single(state => state.ShareClassId == classId)).Where(item => item.EffectiveDate <= date).ToArray();
            var opening = dealings[0].Dealing!.Strike.NetAssetsBefore ?? 0m;
            var dealt = 0m;
            for (var index = 1; index < dealings.Length; index++)
            {
                var earlier = dealings[index - 1].Dealing!.Strike;
                dealt += (earlier.NetAssetsAfter ?? 0m) - (earlier.NetAssetsBefore ?? 0m);
                var distributed = distributions.Where(item => Follows(item, dealings[0]) && !Follows(item, dealings[index]))
                    .Sum(static item => item.Distribution!.Allocation.AllocatedTotal ?? 0m);
                figures.Add(first - opening + (dealings[index].Dealing!.Strike.NetAssetsBefore ?? 0m) - dealt + distributed);
            }
        }
        return figures;
    }

    /// <summary>
    /// What the ledger check adds to a statement's blockers; empty without a configured ledger. Like the
    /// register's own blockers, a dealing counts for every statement ending on or after its dealing date:
    /// the units it priced are in each later opening balance.
    /// </summary>
    private async Task<IReadOnlyList<string>> LedgerStatementBlockersAsync(PrivateCapitalScopeDto scope, string shareClassId, DateOnly periodEnd, CancellationToken ct)
    {
        if (journals is null)
            return [];
        var classId = PrivateCapitalAuthorityRules.Id(shareClassId, nameof(shareClassId));
        var check = await CheckLedgerValuationsAsync(scope, null, ct).ConfigureAwait(false);
        if (check.Agrees)
            return [];
        var dealt = InEffectDealings(await LoadAsync(scope, classId, null, ct).ConfigureAwait(false))
            .Where(item => item.EffectiveDate <= periodEnd).Select(static item => item.ActivityId).ToHashSet();
        return check.Rows.Where(row => row.Status == FundLedgerValuationCheckStatus.Differs && row.ActivityIds.Any(dealt.Contains))
            .Select(static row => $"The dealing valued on {row.ValuationDate:yyyy-MM-dd} no longer agrees with the ledger. {row.Reason} Correct the dealing or the journal first.")
            .ToArray();
    }

    private static IEnumerable<FundUnitActivity> InEffectDealings(FundUnitRegisterState state) =>
        state.View(DateOnly.MaxValue).Activities.Where(static item => item.Status == FundUnitActivityStatus.Approved && item.Dealing is not null
            && item.Dealing.Strike.Status == FundDealingStrikeStatus.Struck).OrderBy(static item => item.Dealing!.Input.ValuationDate).ThenBy(static item => item.EffectiveDate);

    private static bool HoldsUnits(FundUnitActivity? dealing) => dealing?.Dealing!.Strike.UnitsAfter > 0m;

    private static IEnumerable<FundUnitActivity> InEffectDistributions(FundUnitRegisterState state) =>
        state.View(DateOnly.MaxValue).Activities.Where(static item => item.Status == FundUnitActivityStatus.Approved && item.Distribution is not null);

    // Holders of record include the day's dealing, so a distribution on the dealing date comes after
    // it. One on the valuation date of a dealing made later is already in that valuation.
    private static bool Follows(FundUnitActivity distribution, FundUnitActivity dealing) =>
        dealing.Dealing!.Input is var input && (distribution.EffectiveDate > input.ValuationDate
            || distribution.EffectiveDate == input.ValuationDate && distribution.EffectiveDate >= input.DealingDate);

    /// <summary>Distributions in effect on the date that go to holders after a dealing valued on it.</summary>
    private static IEnumerable<FundUnitActivity> DistributionsAfterDealing(FundUnitRegisterState state, DateOnly date)
    {
        var dealings = InEffectDealings(state).Where(item => item.Dealing!.Input.ValuationDate == date).ToArray();
        return InEffectDistributions(state).Where(item => item.EffectiveDate == date && dealings.Any(dealing => Follows(item, dealing)));
    }

    /// <summary>What the class distributed after its prior dealing and before any dealing valued on the date.</summary>
    private static decimal DistributedSince(FundUnitRegisterState state, FundUnitActivity prior, DateOnly date)
    {
        var after = DistributionsAfterDealing(state, date).Select(static item => item.ActivityId).ToHashSet();
        return InEffectDistributions(state).Where(item => item.EffectiveDate <= date && Follows(item, prior) && !after.Contains(item.ActivityId))
            .Sum(static item => item.Distribution!.Allocation.AllocatedTotal ?? 0m);
    }

    private sealed record LedgerPositionResult(decimal NetAssets, IReadOnlyDictionary<LedgerAccount, decimal> Balances, IReadOnlyList<string> Foreign);

    /// <summary>
    /// Asset and liability balances (debit positive) of journals effective by the close of the date,
    /// without the capital journals of any dealing valued on that date or of a distribution made after it.
    /// </summary>
    private static LedgerPositionResult LedgerPosition(PrivateCapitalScopeDto scope, IReadOnlyList<FundUnitRegisterState> classes,
        IReadOnlyList<LedgerJournalEntryRecord> posted, DateOnly date)
    {
        var dealtAtDate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distributedAfter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in classes)
        {
            var dealings = InEffectDealings(state).Where(item => item.Dealing!.Input.ValuationDate == date).Select(static item => item.ActivityId).ToHashSet();
            dealtAtDate.UnionWith(state.CapitalEvents().Where(item => dealings.Contains(item.ActivityId)).Select(static item => item.FundEventId));
            distributedAfter.UnionWith(DistributionsAfterDealing(state, date)
                .Select(item => FundUnitCapitalJournals.DistributionEventId(state.ShareClassId, item.Distribution!.Input.DistributionId)));
        }
        var balances = new Dictionary<LedgerAccount, decimal>();
        var foreign = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var record in posted.Where(record => EffectiveDate(record) <= date))
        {
            var type = record.Entry.Metadata.FundEventType;
            if (record.Entry.Metadata.FundEventId?.Trim() is { } eventId
                && ((IsDealing(type) || Same(type, FundUnitCapitalJournals.RedemptionPayment)) && dealtAtDate.Contains(eventId)
                    || (Same(type, nameof(ManualJournalEntryTypeDto.Distribution)) || Same(type, FundUnitCapitalJournals.DistributionPayment)) && distributedAfter.Contains(eventId)))
                continue;
            foreach (var line in record.Entry.Lines.Where(static line => line.Account.AccountType is LedgerAccountType.Asset or LedgerAccountType.Liability))
            {
                balances[line.Account] = balances.GetValueOrDefault(line.Account) + line.Debit - line.Credit;
                if (line.Currency is { } evidence && !Same(evidence.FunctionalCurrency, scope.Currency))
                    foreign.Add(LineId(line.Account));
            }
        }
        // Only an account that still holds a balance makes the valuation unavailable.
        var held = foreign.Where(id => balances.Any(pair => pair.Value != 0m && LineId(pair.Key) == id)).ToArray();
        return new(balances.Values.Sum(), balances, held);
    }

    /// <summary>Revenue less expense in (from, to] on journals that move net assets; null when a line is in another functional currency.</summary>
    private static decimal? Performance(PrivateCapitalScopeDto scope, IReadOnlyList<LedgerJournalEntryRecord> posted, DateOnly from, DateOnly to)
    {
        var total = 0m;
        foreach (var record in posted.Where(record => EffectiveDate(record) > from && EffectiveDate(record) <= to))
        {
            var lines = record.Entry.Lines;
            if (!lines.Any(static line => line.Account.AccountType is LedgerAccountType.Asset or LedgerAccountType.Liability))
                continue;
            foreach (var line in lines.Where(static line => line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense))
            {
                if (line.Currency is { } evidence && !Same(evidence.FunctionalCurrency, scope.Currency))
                    return null;
                total += line.Credit - line.Debit;
            }
        }
        return total;
    }

    private static string LineId(LedgerAccount account)
    {
        var id = $"{account.AccountType}:{account.Name}";
        if (!string.IsNullOrWhiteSpace(account.FinancialAccountId))
            id += "/" + account.FinancialAccountId.Trim();
        if (!string.IsNullOrWhiteSpace(account.Symbol))
            id += "/" + account.Symbol.Trim();
        if (account.SecurityId is { } security)
            id += "/" + security.ToString("D");
        return id.Length <= 200 ? id : id[..200];
    }

    private static FundLedgerValuation Unavailable(string classId, DateOnly date, decimal? bookNetAssets, string reason) =>
        new(classId, date, FundLedgerValuationBasis.Unavailable, bookNetAssets, null, [], [], reason);

    private static decimal MinorUnit(string currency)
    {
        var unit = 1m;
        for (var index = 0; index < CurrencyMinorUnits.GetPrecision(currency); index++)
            unit /= 10m;
        return unit;
    }
}
