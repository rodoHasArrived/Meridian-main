using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;
using static Meridian.Tests.FinancialOperations.AccountingClassification.AccountingRuleBookTests;
using static Meridian.Tests.FinancialOperations.AccountingClassification.TransactionClassifierTests;
using Fixture = Meridian.Tests.FinancialOperations.AccountingClassification.StatementAccountingWorkflowTests.Fixture;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

public sealed class ClassificationProjectionTests
{
    [Fact]
    public async Task InactiveOrAmbiguousChartsBlockDraftsAndVersionChangesStopApproval()
    {
        var fixture = new Fixture();
        fixture.Accept(Credit);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 0, Credit) with { Treatment = StatementTreatment.CashInterest });
        var original = fixture.Workspace;
        var prepare = fixture.Command(StatementAccountingAction.Prepare, 1, Credit);
        fixture.Workspace = original with { ConfigurationVersion = "" };
        (await fixture.ExecuteAsync(prepare)).Outcomes.Single().Status.Should().Be("Blocked");
        fixture.Workspace = original with
        {
            ChartOfAccounts = [.. Fixture.Chart, new("cash-two", "Assets:OtherCash", "Cash", "Asset")]
        };
        (await fixture.ExecuteAsync(prepare)).Outcomes.Single().Status.Should().Be("Blocked");
        (await fixture.AllDrafts()).Should().BeEmpty();
        fixture.Workspace = original;
        (await fixture.ExecuteAsync(prepare)).Outcomes.Single().Status.Should().Be("Draft");
        var draft = (await fixture.AllDrafts()).Single();
        fixture.Workspace = original with { ConfigurationVersion = "v2" };
        var submit = () => fixture.SubmitAsync(draft);
        await submit.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed*");
    }

    [Theory]
    [InlineData(StatementTreatment.BorrowFee, "borrow-fee", "Expenses:Borrow")]
    [InlineData(StatementTreatment.PaymentInLieu, "payment-in-lieu", "Expenses:InLieu")]
    public async Task ShortPaymentsRecomputeExactLotTermsAndRejectOverlap(
        StatementTreatment treatment, string code, string expense)
    {
        var fixture = new Fixture();
        var security = Guid.NewGuid();
        var lotId = Guid.NewGuid();
        var borrow = treatment == StatementTreatment.BorrowFee;
        var liability = LedgerAccounts.ShortSecuritiesPayable(LedgerSecurityKey.Resolved(security, "ACME"), Subject.FundAccountId.ToString("D"));
        var start = new DateOnly(2026, 1, 1);
        var evidence = new RetainedEvidenceIdentityDto("lot-source", "urn:synthetic", new string('a', 64),
            "Synthetic", "synthetic", "Accepted", "operator", Now, start, 1, Now, "operator",
            "OpenLotAcquisition", lotId.ToString("D"));
        var lot = new LedgerTaxLotRecord(lotId, Subject.LedgerBookId, liability, "lot", start,
            100, 100, 10, "USD", Now, Now, SecurityId: security, BookPositionId: Guid.NewGuid(),
            Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, "USD", "USD", 1, 1000, 1000, start, null, [evidence])
            { Direction = OpenLotDirection.Short });
        fixture.Ledger.GetTaxLotsByIdsAsync(Subject.LedgerBookId, Arg.Any<IReadOnlyList<Guid>>(), default)
            .Returns(_ => Task.FromResult<IReadOnlyList<LedgerTaxLotRecord>>([lot]));
        var movement = Credit with
        {
            Record = Credit.Record with
            {
                Kind = borrow ? StatementRecordKind.Fee : StatementRecordKind.Dividend,
                ActivityType = borrow ? "fee" : "dividend",
                ProviderActivityCode = code,
                Symbol = "ACME",
                SecurityId = security,
                Description = "Lender deduction",
                CashAmount = -15
            }
        };
        var repeated = movement with { EconomicId = "duplicate", Record = movement.Record with { ExternalTransactionId = "another" } };
        fixture.Accept(movement, repeated);
        var terms = new StatementCarryTerms(lotId, "lot", start, start.AddDays(borrow ? 15 : 14), "100",
            "10", "0.365", 365, "0.15");
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 0, movement) with
        { Treatment = treatment, ShortCarry = terms });
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 1, repeated) with
        { Treatment = treatment, ShortCarry = terms, EvidenceId = "other-document" });
        var outcomes = (await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 2, movement, repeated))).Outcomes;
        outcomes[0].Status.Should().Be("Draft", outcomes[0].Message);
        outcomes[1].Status.Should().Be("Blocked");
        var draft = (await fixture.AllDrafts()).Single();
        draft.Lines.Select(l => l.AccountPath).Should().Equal(expense, "Assets:Cash");
        draft.EvidenceLinks.Should().Contain(ClassificationEvidence.Link("TaxLot", lotId.ToString("D")));
        draft.Lines.Select(l => l.Amount).Should().Equal(15, 15);
        lot = lot with { OpenQuantity = 0 };
        var submit = () => fixture.SubmitAsync(draft);
        await submit.Should().ThrowAsync<ArgumentException>().WithMessage("*fully covered*");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task DividendReceiptClearsThePostedDeclarationExactlyOnceAndRetainsPositionEvidence()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var original = await Fixture.PostgresAsync(db);
        var securities = Substitute.For<ISecurityMasterQueryService>();
        var positions = Substitute.For<IAutomatedJournalDividendPositionResolver>();
        var security = Guid.NewGuid();
        var date = Credit.Record.TradeDate;
        var action = new CorporateActionDto(Guid.NewGuid(), security, CorporateActionEventTypes.Dividend,
            date, date.AddDays(2), 0.15m, "USD", null, null, null, null, null, null, null)
        {
            LifecycleState = CorporateActionLifecycleStates.Paid,
            RecordDate = date
        };
        var empty = JsonSerializer.SerializeToElement(new { });
        var detail = new SecurityDetailDto(security, "Equity", SecurityStatusDto.Active, "ACME", "USD",
            empty, empty, [], [], 1, Now.AddYears(-2), null);
        securities.GetByIdAsync(security, default).Returns(detail);
        securities.GetByIdAsOfAsync(security, Arg.Any<DateTimeOffset>(), default).Returns(detail);
        securities.GetCorporateActionsAsync(security, default).Returns(new[] { action });
        var snapshot = new JournalEvidenceReference("pos-1", "snapshot://positions/1", "position", "retained", Now, "operator");
        var holding = new DividendAccrualPosition("ACME", 100, security, Subject.FundAccountId.ToString("D"),
            new DateTimeOffset(date.AddDays(-1).ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero), [snapshot]);
        positions.ResolveAsync(Arg.Any<AutomatedJournalScheduleWorkItem>(), Arg.Any<DateTimeOffset>(), default)
            .Returns(new AutomatedJournalDividendPositionResolution([holding], [new("pos-1", "snapshot", null, null, Now)], []));
        var fixture = new Fixture(original.Ledger, original.Store, new PostgresManualJournalEntryDraftStore(db.Options),
            securities, positions);
        var declaration = Credit with
        {
            Record = Credit.Record with
            {
                Symbol = "ACME",
                SecurityId = security,
                ActivityType = "dividend",
                ProviderActivityCode = "dividend-declaration",
                Description = "ACME entitlement",
                Kind = StatementRecordKind.Dividend
            }
        };
        var receipt = declaration with
        {
            EconomicId = "paid",
            Record = declaration.Record with
            {
                TradeDate = date.AddDays(2),
                Description = "ACME cash",
                ProviderActivityCode = "dividend-receipt",
                ExternalTransactionId = "pay"
            }
        };
        fixture.Accept(declaration, receipt);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 0, declaration)
            with
        { Treatment = StatementTreatment.DividendDeclaration, PositionRunId = "pos-1" });
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 1, receipt)
            with
        { Treatment = StatementTreatment.DividendReceipt });
        var result = await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 2, declaration, receipt));
        var issues = (await fixture.AllDrafts()).SelectMany(d => d.ValidationIssues).Select(i => i.Message);
        result.Outcomes[0].Status.Should().Be("Draft", result.Outcomes[0].Message + string.Join(" ", issues));
        result.Outcomes[1].Status.Should().Be("Blocked");
        var accrued = (await fixture.AllDrafts()).Single();
        accrued.EvidenceLinks.Should().Contain(snapshot.Uri);
        await PostAsync(accrued);
        var settlement = (await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 3, receipt))).Outcomes.Single();
        settlement.Status.Should().Be("Draft", settlement.Message);
        var paid = (await fixture.AllDrafts()).Single(d => d.JournalEntryId == settlement.JournalEntryId);
        paid.Lines.Select(l => l.AccountPath).Should().Equal("Assets:Cash", "Assets:Receivable");
        paid.EvidenceLinks.Should().Contain($"manual-journal://{accrued.JournalEntryId:D}");
        await PostAsync(paid);
        (await fixture.CloseAsync()).Status.Should().Be("Ready");
        (await db.JournalStore.GetByPeriodAsync(Period)).Should().HaveCount(2);

        async Task PostAsync(ManualJournalEntryDraftDto draft)
        {
            var submitted = await fixture.SubmitAsync(draft);
            var approved = await fixture.ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, "reviewer");
            await fixture.ActAsync(approved, JournalEntryLifecycleActionDto.Post, "controller");
        }
    }
}
