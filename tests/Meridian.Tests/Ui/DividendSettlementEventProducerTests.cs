using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Tests pay-date settlement of dividend receivables: the producer settles posted accruals
/// from the workbench, never a recomputed entitlement.
/// </summary>
public sealed class DividendSettlementEventProducerTests
{
    private const string Fund = "fund-alpha";
    private const string Account = "acct-1";
    private static readonly Guid SecurityId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid BookId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly DateOnly ExDate = new(2026, 6, 20);
    private static readonly DateOnly PayDate = new(2026, 7, 4);
    private static readonly DateTimeOffset AsOf = new(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PostedAccrual_PaidInWindow_ProducesReceiptForTheBookedAmount()
    {
        var action = Dividend();
        var accrual = Accrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 25m);
        var producer = CreateProducer([accrual], [action]);

        var production = await producer.ProduceAsync(Request());

        production.Skipped.Should().BeEmpty();
        var received = production.Events.Should().ContainSingle().Which;
        received.Kind.Should().Be(AutomatedJournalEventKind.DividendReceived);
        received.Amount.Should().Be(25m);
        received.EffectiveDate.Should().Be(PayDate);
        received.FinancialAccountId.Should().Be(Account);
        received.SecurityId.Should().Be(SecurityId);
        received.IdempotencyKey.Should().Be($"corp-act-dividend-paid|{action.CorpActId:N}|{Account}");
        received.EvidenceReferences.Should().Contain(reference =>
            reference.Uri == $"manual-journal://{accrual.JournalEntryId:D}");
    }

    [Fact]
    public async Task PostedWithholding_SettlesNetCashAndClearsPayableAgainstTheSameReceivable()
    {
        var action = Dividend();
        var producer = CreateProducer(
            [
                Accrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 25m),
                WithholdingAccrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 5m)
            ],
            [action]);

        var production = await producer.ProduceAsync(Request());

        production.Skipped.Should().BeEmpty();
        var received = production.Events.Single(e => e.Kind == AutomatedJournalEventKind.DividendReceived);
        var withheld = production.Events.Single(e => e.Kind == AutomatedJournalEventKind.DividendWithholdingSettled);
        received.Amount.Should().Be(20m);
        withheld.Amount.Should().Be(5m);
        withheld.IdempotencyKey.Should().Be($"corp-act-dividend-wht-settled|{action.CorpActId:N}|{Account}");

        // Accrual + settlement must leave the receivable and the payable at zero and cash at net.
        var balances = new Dictionary<LedgerAccount, decimal>();
        var journals = new[]
        {
            new AutomatedJournalEvent(AutomatedJournalEventKind.DividendDeclared, "AAPL", 25m, AsOf, Account, SecurityId: SecurityId),
            new AutomatedJournalEvent(AutomatedJournalEventKind.WithholdingTaxAccrued, "AAPL", 5m, AsOf, Account, SecurityId: SecurityId),
            received,
            withheld
        };
        foreach (var line in journals.SelectMany(static e => AutomatedJournalDraftProjector.Project(e).Lines))
            balances[line.account] = balances.GetValueOrDefault(line.account) + line.debit - line.credit;

        balances[LedgerAccounts.DividendReceivable(LedgerSecurityKey.From(SecurityId, "AAPL"), Account)].Should().Be(0m);
        balances[LedgerAccounts.WithholdingTaxPayableFor(Account)].Should().Be(0m);
        balances[LedgerAccounts.CashAccount(Account)].Should().Be(20m);
    }

    [Fact]
    public async Task UnpostedAccrual_IsNotSettled()
    {
        var action = Dividend();
        var producer = CreateProducer([Accrual(action.CorpActId, ManualJournalEntryStatusDto.Approved, 25m)], [action]);

        var production = await producer.ProduceAsync(Request());

        production.Events.Should().BeEmpty("cash is never booked against a receivable that is not on the books");
        production.Skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task PendingWithholdingAccrual_BlocksSettlementWithAReason()
    {
        var action = Dividend();
        var producer = CreateProducer(
            [
                Accrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 25m),
                WithholdingAccrual(action.CorpActId, ManualJournalEntryStatusDto.Submitted, 5m)
            ],
            [action]);

        var production = await producer.ProduceAsync(Request());

        production.Events.Should().BeEmpty();
        production.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("must post or be rejected");
    }

    [Fact]
    public async Task ExistingSettlementDraft_IsNotProducedAgain()
    {
        var action = Dividend();
        var settled = Accrual(action.CorpActId, ManualJournalEntryStatusDto.Draft, 25m) with
        {
            JournalEntryId = Guid.NewGuid(),
            TreasuryContext = new TreasuryLedgerContextDto(
                IdempotencyKey: $"corp-act-dividend-paid|{action.CorpActId:N}|{Account}")
        };
        var producer = CreateProducer([Accrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 25m), settled], [action]);

        var production = await producer.ProduceAsync(Request());

        production.Events.Should().BeEmpty();
        production.Skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task PayDateAfterAsOf_IsNotYetDue()
    {
        var action = Dividend();
        var producer = CreateProducer([Accrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 25m)], [action]);

        var production = await producer.ProduceAsync(Request() with
        {
            AsOf = new DateTimeOffset(2026, 7, 3, 23, 0, 0, TimeSpan.Zero)
        });

        production.Events.Should().BeEmpty();
        production.Skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task PayDateBeforeWindow_IsSurfacedNotSilentlyDropped()
    {
        var action = Dividend();
        var producer = CreateProducer([Accrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 25m)], [action]);

        var production = await producer.ProduceAsync(Request() with
        {
            WindowStart = new DateOnly(2026, 8, 1),
            WindowEnd = new DateOnly(2026, 8, 31),
            AsOf = new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero)
        });

        production.Events.Should().BeEmpty();
        production.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("before this run's window");
    }

    [Fact]
    public async Task CancelledOrUndatedAction_IsSkippedWithAReason()
    {
        var cancelled = Dividend() with { LifecycleState = CorporateActionLifecycleStates.Cancelled };
        var undated = Dividend() with { PayDate = null };
        var producer = CreateProducer(
            [
                Accrual(cancelled.CorpActId, ManualJournalEntryStatusDto.Posted, 25m),
                Accrual(undated.CorpActId, ManualJournalEntryStatusDto.Posted, 10m)
            ],
            [cancelled, undated]);

        var production = await producer.ProduceAsync(Request());

        production.Events.Should().BeEmpty();
        production.Skipped.Select(static skip => skip.Reason).Should().Contain(reason => reason.Contains("reverse the accrual"))
            .And.Contain(reason => reason.Contains("no pay date"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AmendedAfterPosting_WaitsForACorrection_AndOnlyTheReplacementSettles(int amendments)
    {
        var original = Dividend() with { DividendPerShare = 0.50m };
        var chain = new List<CorporateActionDto> { original };
        for (var index = 0; index < amendments; index++)
        {
            chain.Add(Dividend() with { DividendPerShare = 0.40m, SupersedesCorpActId = chain[^1].CorpActId });
        }

        var replacement = chain[^1];
        var stale = Accrual(original.CorpActId, ManualJournalEntryStatusDto.Posted, 100m);

        var beforeReview = await CreateProducer([stale], chain).ProduceAsync(Request());

        beforeReview.Events.Should().BeEmpty("the books carry $100 for a dividend that now pays $80");
        beforeReview.Skipped.Should().ContainSingle().Which.Reason.Should()
            .Contain("was replaced by").And.Contain(replacement.CorpActId.ToString("N"));

        var afterReview = await CreateProducer(
            [
                stale with { Status = ManualJournalEntryStatusDto.Reversed },
                Accrual(replacement.CorpActId, ManualJournalEntryStatusDto.Posted, 80m)
            ],
            chain).ProduceAsync(Request());

        afterReview.Skipped.Should().BeEmpty();
        afterReview.Events.Should().ContainSingle().Which.Amount.Should().Be(80m);
    }

    [Fact]
    public async Task CancelledAfterAnAmendment_AsksForAReversal()
    {
        var original = Dividend();
        var cancelled = Dividend() with
        {
            SupersedesCorpActId = original.CorpActId,
            LifecycleState = CorporateActionLifecycleStates.Cancelled
        };
        var production = await CreateProducer(
            [Accrual(original.CorpActId, ManualJournalEntryStatusDto.Posted, 25m)], [original, cancelled]).ProduceAsync(Request());

        production.Events.Should().BeEmpty();
        production.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("reverse the accrual");
    }

    [Fact]
    public async Task AccrualFromAnotherBookOrCurrency_IsOutOfScope()
    {
        var action = Dividend();
        var producer = CreateProducer(
            [
                Accrual(action.CorpActId, ManualJournalEntryStatusDto.Posted, 25m) with { LedgerBookId = Guid.NewGuid() },
            ],
            [action]);

        var production = await producer.ProduceAsync(Request());

        production.Events.Should().BeEmpty();
        production.Skipped.Should().BeEmpty();
    }

    private static DividendSettlementRequest Request()
        => new(Fund, "USD", new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), AsOf, BookId, "entity-1", "tenant-1", "company-1");

    private static DividendSettlementEventProducer CreateProducer(
        IReadOnlyList<ManualJournalEntryDraftDto> drafts,
        IReadOnlyList<CorporateActionDto> actions)
    {
        var store = Substitute.For<IManualJournalEntryDraftStore>();
        store.ListAsync(Fund, BookId, Arg.Any<CancellationToken>(), "tenant-1", "company-1").Returns(drafts);
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetCorporateActionsAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(actions);
        return new DividendSettlementEventProducer(store, securityMaster);
    }

    private static CorporateActionDto Dividend()
        => new(
            CorpActId: Guid.NewGuid(),
            SecurityId: SecurityId,
            EventType: CorporateActionEventTypes.Dividend,
            ExDate: ExDate,
            PayDate: PayDate,
            DividendPerShare: 0.25m,
            Currency: "USD",
            SplitRatio: null,
            NewSecurityId: null,
            DistributionRatio: null,
            AcquirerSecurityId: null,
            ExchangeRatio: null,
            SubscriptionPricePerShare: null,
            RightsPerShare: null);

    private static ManualJournalEntryDraftDto Accrual(Guid corpActId, ManualJournalEntryStatusDto status, decimal amount)
        => Draft(
            status,
            $"corp-act-dividend|{corpActId:N}|{Account}",
            new ManualJournalEntryLineDto(
                "auto-1", AccountingTemplateLineSideDto.Debit, amount, "USD", "Assets/Dividend Receivable",
                SecurityId: SecurityId, LedgerAccountSymbol: "AAPL", LedgerAccountFinancialAccountId: Account)
            {
                LedgerAccountSecurityId = SecurityId
            },
            new ManualJournalEntryLineDto(
                "auto-2", AccountingTemplateLineSideDto.Credit, amount, "USD", "Income/Dividend Income",
                LedgerAccountFinancialAccountId: Account));

    private static ManualJournalEntryDraftDto WithholdingAccrual(Guid corpActId, ManualJournalEntryStatusDto status, decimal amount)
        => Draft(
            status,
            $"corp-act-dividend-wht|{corpActId:N}|{Account}",
            new ManualJournalEntryLineDto(
                "auto-1", AccountingTemplateLineSideDto.Debit, amount, "USD", "Expenses/Withholding Tax",
                LedgerAccountFinancialAccountId: Account),
            new ManualJournalEntryLineDto(
                "auto-2", AccountingTemplateLineSideDto.Credit, amount, "USD", "Liabilities/Withholding Tax Payable",
                LedgerAccountFinancialAccountId: Account));

    private static ManualJournalEntryDraftDto Draft(
        ManualJournalEntryStatusDto status,
        string idempotencyKey,
        params ManualJournalEntryLineDto[] lines)
        => new(
            JournalEntryId: Guid.NewGuid(),
            Status: status,
            FundProfileId: Fund,
            LedgerBookId: BookId,
            AccountingBasis: AccountingBasisKindDto.Primary,
            AccountingDate: ExDate,
            PeriodId: "2026-06",
            EntityId: "entity-1",
            FundNodeId: null,
            Currency: "USD",
            Memo: "Dividend declared for AAPL",
            PreparedBy: "automated-journal",
            CreatedAtUtc: AsOf,
            UpdatedAtUtc: AsOf,
            Version: 1,
            Lines: lines,
            EvidenceLinks: [],
            ValidationIssues: [],
            TreasuryContext: new TreasuryLedgerContextDto(EffectiveDate: ExDate, IdempotencyKey: idempotencyKey));
}
