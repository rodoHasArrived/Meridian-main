using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.FixedIncome;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// W10-JRNL-001 / W10-BOND-001: a scheduled bond coupon occurrence runs the governed coupon
/// recognition and income preparation services through the recurring-journal runner and leaves
/// the resulting accounting-event candidate in review, never a second manual draft.
/// </summary>
public sealed partial class RecurringJournalCalculationTests
{
    private static readonly Guid CouponAccount = Guid.Parse("3c0f2e1a-1111-4222-8333-444455556666");
    private static readonly Guid CouponLot = Guid.Parse("8d4e5f60-7777-4888-9999-aaaabbbbcccc");
    private static readonly Guid CouponEvent = Guid.Parse("0b0c0d0e-1f20-4a3b-8c4d-5e6f70819203");

    [Fact]
    public async Task BondCouponIncome_RunnerPreparesCouponRecognitionThroughSpine_WithoutManualDraft()
    {
        await SeedAsync(BondCouponIncomeCalculation.CalculationKind, new(), CouponInputs(), endsOn: JanuaryEnd);
        var harness = new CouponHarness(_root);
        harness.PreviewReturns(hasChanges: true, earned: 4_166.67m);
        var fixture = await CreateFixtureAsync(extraCalculations: [harness.Calculation]);

        var result = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd))).Should().ContainSingle().Subject;

        result.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        result.Summary.Should().Contain("prepared for accounting review").And.Contain(CouponEvent.ToString("D"))
            .And.Contain("4166.67 earned");
        var expectedRun = BondCouponIncomeCalculation.RunId(ScheduleId, JanuaryEnd);
        _ = harness.Coupons.Received(1).PrepareAsync(
            Arg.Is<AccountCashForecastScopeDto>(scope => scope.TenantId == Tenant && scope.CompanyId == Company
                && scope.AccountId == CouponAccount.ToString("D") && scope.BookId == Book.ToString("D") && scope.BaseCurrency == "USD"),
            Arg.Is<BondCouponRecognitionRequest>(request => request.RunId == expectedRun && request.TaxLotRecordId == CouponLot
                && request.PeriodId == January && request.ThroughDate == JanuaryEnd && request.CashAllocations.Count == 0),
            "fingerprint-" + expectedRun, $"recurring-journal:{ScheduleId}", Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>());
        _ = harness.Spine.Received(1).ProjectAsync(Arg.Is<ProjectAssetAccountingEventRequestDto>(request =>
            request.Actor == "coupon-prep:" + expectedRun), Arg.Any<CancellationToken>());
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().BeEmpty("the spine candidate, not a manual draft, carries the coupon posting");
        harness.IncomePreparation.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task BondCouponIncome_NextOccurrenceWaitsUntilEarlierCouponIsPosted()
    {
        await SeedAsync(BondCouponIncomeCalculation.CalculationKind, new(), CouponInputs());
        var harness = new CouponHarness(_root);
        harness.PreviewReturns(hasChanges: true, earned: 4_166.67m);
        var fixture = await CreateFixtureAsync(extraCalculations: [harness.Calculation]);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        var waiting = (await fixture.Runner.RunDueAsync(Due(FebruaryEnd)))
            .Single(result => result.ScheduledForUtc.Month == 2);
        waiting.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        waiting.Blockers.Should().ContainSingle().Which.Should().Contain("awaiting approval and posting");
        _ = harness.Coupons.DidNotReceive().PrepareAsync(Arg.Any<AccountCashForecastScopeDto>(),
            Arg.Is<BondCouponRecognitionRequest>(request => request.ThroughDate == FebruaryEnd), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());

        harness.MarkPosted(BondCouponIncomeCalculation.RunId(ScheduleId, JanuaryEnd));
        var released = (await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1)))
            .Single(result => result.ScheduledForUtc.Month == 2);

        released.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        _ = harness.Coupons.Received(1).PrepareAsync(Arg.Any<AccountCashForecastScopeDto>(),
            Arg.Is<BondCouponRecognitionRequest>(request => request.ThroughDate == FebruaryEnd && request.PeriodId == February),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BondCouponIncome_IncludeAmortization_RunsBondIncomePreparationAgainstFreshPreview()
    {
        var inputs = CouponInputs();
        inputs["includeAmortization"] = "true";
        await SeedAsync(BondCouponIncomeCalculation.CalculationKind, new(), inputs, endsOn: JanuaryEnd);
        var harness = new CouponHarness(_root);
        harness.PreviewReturns(hasChanges: false, earned: 0m);
        var fixture = await CreateFixtureAsync(extraCalculations: [harness.Calculation]);

        var result = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd))).Should().ContainSingle().Subject;

        result.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        _ = harness.IncomePreparation.Received(1).PrepareAsync(
            Arg.Is<BondIncomePreparationRequestDto>(request => request.ExpectedFingerprint == "income-fingerprint"
                && request.PeriodId == January && request.Request.TaxLotRecordId == CouponLot
                && request.Request.LedgerBookId == Book && request.Request.ThroughDate == JanuaryEnd
                && request.Request.AccountId == CouponAccount),
            Tenant, Company, $"recurring-journal:{ScheduleId}", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        // No coupon movement remained, so nothing was prepared or projected for the coupon leg.
        _ = harness.Coupons.DidNotReceive().PrepareAsync(Arg.Any<AccountCashForecastScopeDto>(),
            Arg.Any<BondCouponRecognitionRequest>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>());
        harness.Spine.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task BondCouponIncome_WithoutGovernedServices_BlocksTheOccurrence()
    {
        await SeedAsync(BondCouponIncomeCalculation.CalculationKind, new(), CouponInputs(), endsOn: JanuaryEnd);
        var fixture = await CreateFixtureAsync(extraCalculations: [new BondCouponIncomeCalculation()]);

        var result = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd))).Should().ContainSingle().Subject;

        result.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        result.Blockers.Should().ContainSingle().Which.Should().Contain("recurring coupon income is blocked");
        fixture.Runner.MissingCalculationInputs(new JournalTemplateCalculation(BondCouponIncomeCalculation.CalculationKind, null))
            .Should().BeEquivalentTo("accountId", "taxLotRecordId");
    }

    [Fact]
    public async Task BondCouponIncome_BlocksWhileSameBookSchedulesFixedIncomeAccrual()
    {
        await SeedAsync(BondCouponIncomeCalculation.CalculationKind, new(), CouponInputs(), endsOn: JanuaryEnd);
        var store = new FileRecurringJournalStore(Path.Combine(_root, "recurring"));
        await using (var session = await store.OpenSessionAsync())
        {
            await session.RegisterTemplateAsync(new JournalTemplate("bridge-accrual", "Bridge accrual", "Fixed-income accrual", [],
                calculation: new JournalTemplateCalculation(FixedIncomeAccrualCalculation.CalculationKind, new Dictionary<string, string>
                {
                    ["securityId"] = Guid.NewGuid().ToString("D"),
                    ["ticker"] = "ACME",
                    ["bookPositionId"] = Guid.NewGuid().ToString("D")
                })), "controller", 0, Registered);
            await session.RegisterScheduleAsync(new RecurringJournalSchedule("bridge-accrual-schedule", "bridge-accrual",
                    new LedgerBookKey(Fund, "Fund"), RecurringJournalCadence.Monthly, FebruaryEnd, "controller", Registered,
                    new Dictionary<string, decimal>(), endsOn: FebruaryEnd),
                Scope, [Source()], "controller", 0, Registered);
        }
        var harness = new CouponHarness(_root);
        harness.PreviewReturns(hasChanges: true, earned: 4_166.67m);
        var fixture = await CreateFixtureAsync(extraCalculations: [harness.Calculation]);

        var result = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd)))
            .Single(item => item.ScheduleId == ScheduleId);

        result.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        result.Blockers.Should().ContainSingle().Which.Should().Contain("bridge-accrual-schedule")
            .And.Contain("not recognized twice");
        harness.Coupons.ReceivedCalls().Should().BeEmpty();
    }

    private static Dictionary<string, string> CouponInputs() => new()
    {
        ["accountId"] = CouponAccount.ToString("D"),
        ["taxLotRecordId"] = CouponLot.ToString("D")
    };

    private sealed class CouponHarness
    {
        private readonly HashSet<string> _posted = new(StringComparer.Ordinal);

        public CouponHarness(string root)
        {
            Spine.ProjectAsync(Arg.Any<ProjectAssetAccountingEventRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(new AssetAccountingEventSpineAppendResultDto(null!, false));
            Receipts.GetCouponRecognitionRunAsync(Arg.Any<AccountCashForecastScopeDto>(), CouponLot,
                    Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => { var runId = callInfo.ArgAt<string>(2); return Task.FromResult(_posted.Contains(runId) ? new BondCouponRecognitionReceiptDto(runId, Guid.NewGuid(), DateTimeOffset.UtcNow, null!) : null); });
            Income.PreviewAsync(Arg.Any<BondIncomePreviewRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => { var request = callInfo.ArgAt<BondIncomePreviewRequestDto>(0); return new BondIncomePreviewDto(request.LedgerBookId, request.TaxLotRecordId, "income-fingerprint", null!, null!, null!); });
            IncomePreparation.PrepareAsync(Arg.Any<BondIncomePreparationRequestDto>(), Arg.Any<string>(),
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
                .Returns(new BondIncomePreviewDto(Book, CouponLot, "income-fingerprint", null!, null!, null!));
            Calculation = new BondCouponIncomeCalculation(Coupons, Spine, new BondWorkspaceSnapshotStore(root),
                Receipts, Income, IncomePreparation);
        }

        public IBondCouponRecognitionService Coupons { get; } = Substitute.For<IBondCouponRecognitionService>();
        public IAssetAccountingEventSpineService Spine { get; } = Substitute.For<IAssetAccountingEventSpineService>();
        public IBondCouponRecognitionStore Receipts { get; } = Substitute.For<IBondCouponRecognitionStore>();
        public IBondIncomeService Income { get; } = Substitute.For<IBondIncomeService>();
        public IBondIncomePreparationService IncomePreparation { get; } = Substitute.For<IBondIncomePreparationService>();
        public BondCouponIncomeCalculation Calculation { get; }

        public void MarkPosted(string runId) => _posted.Add(runId);

        public void PreviewReturns(bool hasChanges, decimal earned)
        {
            Coupons.PreviewAsync(Arg.Any<AccountCashForecastScopeDto>(),
                    Arg.Any<BondCouponRecognitionRequest>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => { var request = callInfo.ArgAt<BondCouponRecognitionRequest>(1); return Preview(request, hasChanges, earned); });
            Coupons.PrepareAsync(Arg.Any<AccountCashForecastScopeDto>(),
                    Arg.Any<BondCouponRecognitionRequest>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var request = callInfo.ArgAt<BondCouponRecognitionRequest>(1);
                    return new BondCouponRecognitionPreparationDto(
                        Preview(request, hasChanges, earned),
                        new ProjectAssetAccountingEventRequestDto(AssetAccountingEventKindDto.Income, null!, null!, null!, null!,
                            earned, "USD", 1, "coupon-prep:" + request.RunId, DateTimeOffset.UnixEpoch));
                });
        }

        private static BondCouponRecognitionPreviewDto Preview(BondCouponRecognitionRequest request, bool hasChanges, decimal earned)
            => new("fingerprint-" + request.RunId, earned, 0m, earned, hasChanges,
                new BondCouponRecognitionInstructionDto(BondCouponRecognitionCalculator.ModelVersion, null!, request, null!,
                    CouponEvent, null, earned, 0m, 0m, [], [], []));
    }
}
