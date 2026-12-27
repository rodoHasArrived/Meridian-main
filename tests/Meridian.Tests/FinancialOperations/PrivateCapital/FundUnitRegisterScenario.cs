using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.FinancialOperations.PrivateCapital;

/// <summary>
/// One synthetic USD class used by the unit register tests, with figures worked by hand:
/// A subscribes 1,000,000 at 10 (100,000 units); B subscribes 200,000 at 10 (20,000 units); the
/// class gains 120,000, so 1,320,000 over 120,000 units is 11; A redeems 10,000 units for 110,000.
/// </summary>
internal sealed class FundUnitRegisterScenario(IPrivateCapitalRecordStore store, ILedgerJournalStore? journals = null)
{
    public const string Class = "class-a";
    public const string Maker = "maker";
    public const string Checker = "checker";
    public static readonly DateOnly Inception = new(2026, 1, 2);
    public static readonly DateOnly SecondDealing = new(2026, 3, 31);
    public static readonly DateOnly RedemptionDate = new(2026, 6, 30);
    public static readonly DateOnly RecordDate = new(2026, 9, 30);

    public Clock Time { get; } = new(new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero));
    public PrivateCapitalScopeDto Scope { get; init; } = new("tenant-1", "company-1", "57e691da-69dc-4b66-b61a-1b9dc03d84a4", "fund-1",
        Guid.Parse("99b9fbe5-bd7f-4b36-875d-6d556b81723f"), "USD");

    public FundUnitRegisterService Service => new(store, journals, Time);

    public Task<FundUnitRegisterView> OpenAsync() => Service.OpenAsync(Scope,
        new(Guid.NewGuid(), Class, new("Class A", 10m, Inception), "Synthetic class opened"), Maker);

    public static FundUnitRegisterDealingInput Dealing(DateOnly date, decimal? netAssets, params FundUnitRegisterOrder[] orders) =>
        new(date, date, [new("net-investments", FundValuationLineKind.Asset, netAssets, "synthetic valuation")], orders, "synthetic dealing sheet");

    public static FundUnitRegisterOrder Subscribe(string id, string investor, decimal cash, bool confirmed = true) =>
        new(id, investor, FundDealingOrderKind.Subscription, cash, null,
            confirmed ? FundSubscriptionCashStatus.Confirmed : FundSubscriptionCashStatus.NotConfirmed, confirmed ? "receipt-" + id : null);

    public static FundUnitRegisterOrder Redeem(string id, string investor, decimal units) =>
        new(id, investor, FundDealingOrderKind.Redemption, null, units);

    public async Task<FundUnitRegisterView> ProposeAsync(FundUnitRegisterDealingInput input)
    {
        var before = await Service.GetAsync(Scope, Class);
        return await Service.ProposeDealingAsync(Scope, Class, new(Guid.NewGuid(), before.Revision, input, "Priced from the dealing sheet"), Maker);
    }

    public async Task<FundUnitRegisterView> ApproveOpenAsync()
    {
        var view = await Service.GetAsync(Scope, Class);
        var open = view.Activities.Single(item => item.Status == FundUnitActivityStatus.Proposed);
        return await Service.DecideAsync(Scope, Class, open.ActivityId, new(Guid.NewGuid(), view.Revision, true, "Agreed to source"), Checker);
    }

    public async Task<FundUnitRegisterView> DealAsync(FundUnitRegisterDealingInput input)
    {
        await ProposeAsync(input);
        return await ApproveOpenAsync();
    }

    public async Task<FundUnitRegisterView> DistributeAsync(decimal amount = 11_000m)
    {
        var before = await Service.GetAsync(Scope, Class);
        await Service.ProposeDistributionAsync(Scope, Class, new(Guid.NewGuid(), before.Revision,
            new("dist-1", RecordDate, RecordDate.AddDays(7), amount, 1_210_000m, "synthetic declaration"), "Declared by the board"), Maker);
        return await ApproveOpenAsync();
    }

    /// <summary>Opens the class and deals all three dates. A holds 90,000 units and B 20,000.</summary>
    public async Task<FundUnitRegisterView> BuildAsync()
    {
        await OpenAsync();
        await DealAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 1_000_000m)));
        await DealAsync(Dealing(SecondDealing, 1_000_000m, Subscribe("sub-b", "investor-b", 200_000m)));
        return await DealAsync(Dealing(RedemptionDate, 1_320_000m, Redeem("red-a", "investor-a", 10_000m)));
    }

    public static Guid ActivityOn(FundUnitRegisterView view, DateOnly date) => view.Activities
        .Single(item => item.EffectiveDate == date && item.Status == FundUnitActivityStatus.Approved).ActivityId;

    internal sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
