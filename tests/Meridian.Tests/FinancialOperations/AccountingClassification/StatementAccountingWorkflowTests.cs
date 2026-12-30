using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;
using static Meridian.Tests.FinancialOperations.AccountingClassification.AccountingRuleBookTests;
using static Meridian.Tests.FinancialOperations.AccountingClassification.TransactionClassifierTests;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

public sealed partial class StatementAccountingWorkflowTests
{
    [Fact]
    public async Task PreparationNeedsAnAuthoritativeReportingOrganization()
    {
        var fixture = new Fixture { OrganizationId = null };
        fixture.Accept(Credit);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 0, Credit)
            with
        { Treatment = StatementTreatment.CashInterest });
        var population = await fixture.LoadAsync(Subject, Period, default);
        var current = await fixture.Projector.ReadAsync(population, default);
        var prepare = () => fixture.Projector.ProjectAsync(population, population.Classifier.Evaluate(Credit),
            current, "preparer", Now, default);
        await prepare.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reporting organization*");
        (await fixture.AllDrafts()).Should().BeEmpty();
        (await fixture.Store.ReadAsync(Subject, default)).Version.Should().Be(1);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task DurableReservationResumesAndOnlyAnIndependentWorkbenchPostingClearsTheSource()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var fixture = await Fixture.PostgresAsync(db);
        fixture.Accept(Credit);
        var review = fixture.Command(StatementAccountingAction.Adjudicate, 0, Credit) with { Treatment = StatementTreatment.CashInterest };
        var before = await fixture.CloseAsync();
        before.Status.Should().Be("Blocked");
        var decision = await fixture.ExecuteAsync(review);
        decision.Version.Should().Be(1);
        (await fixture.ExecuteAsync(review)).Replayed.Should().BeTrue();
        var stale = () => fixture.ExecuteAsync(review with { CommandId = Guid.NewGuid() });
        await stale.Should().ThrowAsync<InvalidOperationException>();
        var preview = await fixture.Service.SimulateAsync(new(Subject.ForPeriod(Period)), "tenant", "company", "preparer", default);
        preview.Debits.Should().Be("15");
        preview.Credits.Should().Be("15");
        (await fixture.AllDrafts()).Should().BeEmpty();
        (await fixture.Store.ReadAsync(Subject, default)).Version.Should().Be(1);

        // A process stops between committing its reservation and starting workbench intake.
        var population = await fixture.LoadAsync(Subject, Period, default);
        var projection = await fixture.Projector.ProjectAsync(population, population.Classifier.Evaluate(Credit),
            await fixture.Projector.ReadAsync(population, default), "preparer", Now, default);
        await fixture.Store.AppendAsync([new(Subject, 1, new(Guid.NewGuid(), "retained", "preparer", Now,
            "Approved policy", "statement", Claim: projection.Claim), Period)], default);
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        var restarted = new Fixture(db.JournalStore, new PostgresClassificationStore(db.Options), new PostgresManualJournalEntryDraftStore(db.Options));
        restarted.Accept(Credit);
        var prepare = restarted.Command(StatementAccountingAction.Prepare, 2, Credit);
        var resumed = await restarted.ExecuteAsync(prepare);
        resumed.Outcomes.Single().JournalEntryId.Should().Be(projection.Claim.JournalEntryId);
        var draft = (await restarted.AllDrafts()).Should().ContainSingle().Which;
        draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft);
        draft.Lines.Select(l => l.AccountPath).Should().Equal("Assets:Cash", "Income:Interest");
        draft.Lines.Select(l => l.Amount).Should().Equal(15m, 15m);
        draft.Lines.Should().OnlyContain(line => line.Dimensions != null && line.Dimensions.FundId == "fund"
            && line.Dimensions.BookId == Fixture.Book.LedgerBookId.ToString("D")
            && line.Dimensions.OrganizationId == restarted.OrganizationId!.Value.ToString("D"));
        draft.EvidenceLinks.Should().Contain(ClassificationEvidence.Link("FinancialTransaction", Credit.EconomicId));
        (await db.JournalStore.GetByPeriodAsync(Period)).Should().BeEmpty();
        (await restarted.CloseAsync()).Status.Should().Be("Blocked");
        var forged = () => restarted.Workbench.SaveDraftAsync(new(draft with { EvidenceLinks = [], TreasuryContext = null },
            "preparer", TenantId: "tenant", CompanyId: "company"));
        await forged.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot be edited*");

        restarted.Accept(Credit with { Record = Credit.Record with { Description = "Changed source description" } });
        var changed = () => restarted.SubmitAsync(draft);
        await changed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed*");
        restarted.Accept(Credit);
        var submitted = await restarted.SubmitAsync(draft);
        var self = () => restarted.ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, "preparer");
        await self.Should().ThrowAsync<InvalidOperationException>();
        var approved = await restarted.ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, "reviewer");
        (await restarted.CloseAsync()).Status.Should().Be("Blocked");
        var originalOrganization = restarted.OrganizationId;
        restarted.OrganizationId = Guid.NewGuid();
        var wrongOwner = () => restarted.ActAsync(approved, JournalEntryLifecycleActionDto.Post, "controller");
        await wrongOwner.Should().ThrowAsync<InvalidOperationException>();
        (await db.JournalStore.GetByPeriodAsync(Period)).Should().BeEmpty();
        restarted.OrganizationId = originalOrganization;
        var posted = await restarted.ActAsync(approved, JournalEntryLifecycleActionDto.Post, "controller");
        posted.Status.Should().Be(ManualJournalEntryStatusDto.Posted);
        var entry = (await db.JournalStore.GetByPeriodAsync(Period)).Should().ContainSingle().Which.Entry;
        entry.Metadata.EvidenceReferences.Should().Contain(r => r.SubjectType == "FinancialTransaction" && r.SubjectId == Credit.EconomicId);
        entry.Metadata.EvidenceReferences.Should().Contain(r => r.SubjectType == "FinancialImportBatch" && r.SubjectId == Credit.BatchId.ToString("D"));
        entry.Lines.Should().OnlyContain(line => line.Dimensions != null &&
            line.Dimensions.BookId == Fixture.Book.LedgerBookId.ToString("D") &&
            line.Dimensions.OrganizationId == originalOrganization!.Value.ToString("D"));
        restarted.OrganizationId = Guid.NewGuid();
        (await restarted.CloseAsync()).Status.Should().Be("Blocked");
        restarted.OrganizationId = originalOrganization;
        var ready = await restarted.CloseAsync();
        ready.Status.Should().Be("Ready", ready.Message);
        ready.RecordIds.Should().NotEqual(before.RecordIds);
        await restarted.ExecuteAsync(prepare);
        (await restarted.AllDrafts()).Should().ContainSingle();
        restarted.Accept(Credit with { RevisionId = "v2", Record = Credit.Record with { CashAmount = 16m } });
        (await restarted.CloseAsync()).Status.Should().Be("Blocked");
        var corrected = await restarted.Service.GetAsync(Subject.ForPeriod(Period), "tenant", "company", default);
        corrected.Rows.Single().Status.Should().Be(ClassificationStatus.CorrectionRequired);
        (await db.JournalStore.GetByPeriodAsync(Period)).Should().ContainSingle();
        var exclusion = restarted.Command(StatementAccountingAction.RequestExclusion, corrected.Version)
            with
        { Events = [corrected.Rows.Single().Event] };
        var premature = () => restarted.ExecuteAsync(exclusion);
        await premature.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reversal*");
        await restarted.ActAsync(posted, JournalEntryLifecycleActionDto.Reverse, "correction-preparer");
        var reversal = (await restarted.AllDrafts()).Single(d => d.ReversalOfJournalEntryId == posted.JournalEntryId);
        reversal.EvidenceLinks.Should().NotContain(link => link.StartsWith(ClassificationEvidence.Prefix));
        reversal.EvidenceLinks.Should().Contain($"manual-journal://{posted.JournalEntryId:D}");
        await premature.Should().ThrowAsync<InvalidOperationException>();
        var reversalSubmitted = await restarted.SubmitAsync(reversal);
        var reversalApproved = await restarted.ActAsync(reversalSubmitted, JournalEntryLifecycleActionDto.Approve, "reviewer");
        await restarted.ActAsync(reversalApproved, JournalEntryLifecycleActionDto.Post, "controller");
        (await restarted.CloseAsync()).Status.Should().Be("Blocked");
        var requested = await restarted.ExecuteAsync(exclusion);
        await restarted.ExecuteAsync(exclusion with
        {
            Action = StatementAccountingAction.ApproveExclusion,
            ExpectedVersion = requested.Version,
            CommandId = Guid.NewGuid()
        }, "controller");
        (await restarted.CloseAsync()).Status.Should().Be("Ready");
        (await db.JournalStore.GetByPeriodAsync(Period)).Should().HaveCount(2);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task SimultaneousAppendsHaveOneWinnerAndAStaleReceivingAccountRollsBackBothLegs()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var fixture = await Fixture.PostgresAsync(db);
        var receiving = Subject with { FundAccountId = Guid.NewGuid() };
        static ClassificationChange Change() => new(Guid.NewGuid(), "request", "operator", Now,
            "Review statement coverage", "statement", EnrolledPeriod: Period);

        async Task<bool> TryAppendAsync()
        {
            try
            {
                var connection = new PostgresClassificationStore(db.Options);
                await connection.AppendAsync([new(Subject, 0, Change(), Period)], default);
                return true;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("changed", StringComparison.Ordinal))
            {
                return false;
            }
        }

        (await Task.WhenAll(TryAppendAsync(), TryAppendAsync())).Should().ContainSingle(v => v);
        (await fixture.Store.ReadAsync(Subject, default)).Version.Should().Be(1);
        var invalid = () => fixture.Store.AppendAsync([
            new(Subject, 1, Change(), Period), new(receiving, 8, Change(), Period)
        ], default);
        await invalid.Should().ThrowAsync<InvalidOperationException>();
        (await fixture.Store.ReadAsync(Subject, default)).Version.Should().Be(1);
        (await fixture.Store.ReadAsync(receiving, default)).Version.Should().Be(0);
        (await fixture.Store.ReadAsync(Subject with { TenantId = "other" }, default)).Version.Should().Be(0);
        var missingPeriod = () => fixture.Store.AppendAsync([new(Subject, 1, Change(), Guid.NewGuid())], default);
        await missingPeriod.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer open*");
    }

    [Fact]
    public async Task UnmatchedOrRejectedRowsBlockUntilASecondReviewerAcceptsAnExactExclusion()
    {
        var fixture = new Fixture();
        fixture.Accept(Credit);
        var rejected = fixture.Command(StatementAccountingAction.Reject, 0, Credit);
        await fixture.ExecuteAsync(rejected);
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        var bypass = () => fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.ApproveExclusion, 1, Credit));
        await bypass.Should().ThrowAsync<InvalidOperationException>();
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.RequestExclusion, 1, Credit));
        var approve = fixture.Command(StatementAccountingAction.ApproveExclusion, 2, Credit);
        var self = () => fixture.ExecuteAsync(approve);
        await self.Should().ThrowAsync<UnauthorizedAccessException>();
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        await fixture.ExecuteAsync(approve, "controller");
        var ready = await fixture.CloseAsync();
        ready.Status.Should().Be("Ready");
        await fixture.Store.AppendAsync([new(Subject, 3, new(Guid.NewGuid(), "other", "operator", Now,
            "Coverage for a later month", "evidence", EnrolledPeriod: Guid.NewGuid()))], default);
        (await fixture.CloseAsync()).RecordIds.Should().Equal(ready.RecordIds);
        fixture.Accept(Credit with { RevisionId = "corrected" });
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        var changed = () => fixture.ExecuteAsync(rejected with { CommandId = Guid.NewGuid(), ExpectedVersion = 4 });
        await changed.Should().ThrowAsync<InvalidOperationException>();
        fixture.Accept();
        fixture.Issues = ["Missing retained evidence"];
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        fixture.FailRead = true;
        (await fixture.CloseAsync()).Status.Should().Be("Unavailable");
    }

    [Fact]
    public async Task IndependentRowsPrepareOnceWhileBlockedRowsRetainTheirReason()
    {
        var fixture = new Fixture();
        var debit = Credit with
        {
            EconomicId = "debit",
            Record = Credit.Record with
            { Kind = StatementRecordKind.Fee, ActivityType = "fee", CashAmount = -4.75m, Description = "Commission", ExternalTransactionId = "C" }
        };
        var foreign = Credit with { EconomicId = "fx", Record = Credit.Record with { Currency = "CAD", ExternalTransactionId = "FX" } };
        fixture.Accept(Credit, debit, foreign);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 0, Credit) with { Treatment = StatementTreatment.CashInterest });
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 1, debit) with { Treatment = StatementTreatment.Commission });
        var command = fixture.Command(StatementAccountingAction.Prepare, 2, debit, foreign, Credit);
        var result = await fixture.ExecuteAsync(command);
        result.Outcomes.Select(o => o.Status).Should().Equal("Draft", "Blocked", "Draft");
        result.Outcomes[1].Message.Should().Contain("foreign-currency");
        var replay = await fixture.ExecuteAsync(command);
        replay.Replayed.Should().BeTrue();
        var drafts = await fixture.AllDrafts();
        drafts.Should().HaveCount(2);
        drafts.Single(d => d.TotalDebits == 4.75m).Lines.Select(l => l.AccountPath).Should().Equal("Expenses:Commission", "Assets:Cash");
        var reused = () => fixture.ExecuteAsync(command with { EvidenceId = "other" });
        await reused.Should().ThrowAsync<InvalidOperationException>();
        var duplicate = () => fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 4, Credit, Credit));
        await duplicate.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task PurchasesBlockTheCloseUntilTheyArePostedAndAPostedOneCannotBeExcluded()
    {
        var fixture = new Fixture();
        var purchase = Credit with
        {
            EconomicId = "purchase",
            Record = Credit.Record with { ActivityType = "trade", Symbol = "ABC", Quantity = 5m, Price = 10m, CashAmount = -50m, ExternalTransactionId = "T-1", Description = "Bought 5 ABC" }
        };
        fixture.Accept(purchase);
        async Task<StatementTrade> ReadAsync() => StatementTradeLedger.Read(await fixture.LoadAsync(Subject, Period, default),
            await fixture.Ledger.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: Subject.LedgerBookId))).Single();
        void Post(params LedgerJournalEntryRecord[] journals) => fixture.Ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(journals);
        Task<StatementAccountingResult> ExcludeAsync(StatementAccountingAction action, int version, string actor)
            => fixture.ExecuteAsync(fixture.Command(action, version, purchase), actor);

        (await ReadAsync()).State.Should().Be(StatementTradeState.Open);
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");

        var journal = TradeJournal(LedgerStatementTradeMetadata.ActivityType, new()
        {
            [LedgerStatementTradeMetadata.EventTag] = purchase.EconomicId,
            [LedgerStatementTradeMetadata.RevisionTag] = purchase.RevisionId
        }) with
        { RuleId = LedgerStatementTradeMetadata.RuleId };
        // A matching event tag alone does not prove that the purchase acquired its lots.
        Post(journal);
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        journal = VerifiedPurchase(fixture, purchase, fromOrder: false);
        Post(journal);
        (await ReadAsync()).Should().BeEquivalentTo(new { State = StatementTradeState.Posted, Journals = new[] { journal } });
        (await fixture.CloseAsync()).Status.Should().Be("Ready");
        var exclude = () => ExcludeAsync(StatementAccountingAction.RequestExclusion, 0, "preparer");
        await exclude.Should().ThrowAsync<InvalidOperationException>().WithMessage("*correction of the posted journal*");

        // Once a correction reverses the journal, a second person can clear the row.
        Post(journal, TradeJournal("reversal", []) with { PostingKind = LedgerPostingKindDto.Adjustment, SourceJournalEntryId = journal.Entry.JournalEntryId });
        (await ReadAsync()).State.Should().Be(StatementTradeState.Held);
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        await ExcludeAsync(StatementAccountingAction.RequestExclusion, 0, "preparer");
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        await ExcludeAsync(StatementAccountingAction.ApproveExclusion, 1, "controller");
        (await ReadAsync()).State.Should().Be(StatementTradeState.Excluded);
        (await fixture.CloseAsync()).Status.Should().Be("Ready");
    }

    [Fact]
    public async Task APurchaseAlreadyPostedFromAnOrderDoesNotBlockTheClose()
    {
        var fixture = new Fixture();
        var purchase = Credit with
        {
            EconomicId = "purchase",
            Record = Credit.Record with { ActivityType = "trade", Symbol = "ABC", Quantity = 5m, Price = 10m, CashAmount = -50m, ExternalTransactionId = "T-1" }
        };
        fixture.Accept(purchase, purchase with { EconomicId = "second", Record = purchase.Record with { ExternalTransactionId = "T-2" } });
        fixture.Ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([TradeJournal("trade-fill", new()
        {
            [LedgerStatementTradeMetadata.SideTag] = LedgerStatementTradeMetadata.Buy,
            [LedgerStatementTradeMetadata.QuantityTag] = "5",
            [LedgerStatementTradeMetadata.PriceTag] = "10"
        })]);

        // An unverified legacy journal cannot clear the period, even with a single candidate.
        fixture.Accept(purchase);
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        var verified = VerifiedPurchase(fixture, purchase, fromOrder: true);
        fixture.Ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([verified]);
        // One fill explains one of two equal purchases, never both.
        fixture.Accept(purchase, purchase with { EconomicId = "second", Record = purchase.Record with { ExternalTransactionId = "T-2" } });
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
        fixture.Accept(purchase);
        (await fixture.CloseAsync()).Status.Should().Be("Ready");
    }

    private static LedgerJournalEntryRecord TradeJournal(string activityType, Dictionary<string, string> tags)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 1, 15, 15, 0, 0, TimeSpan.Zero);
        return new(new JournalEntry(id, at, "Trade",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CashFor("account"), 0m, 50m, "Trade"),
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CapitalAccountFor("account"), 50m, 0m, "Trade")
        ], new JournalEntryMetadata(ActivityType: activityType, Symbol: "ABC", EffectiveDate: new(2026, 1, 15), Tags: tags)),
            Subject.LedgerBookId, Period, null, null, 1, at);
    }

    [Fact]
    public async Task ScopedRulesReplayAdjudicationsButNeverClearAnUnpostedPopulation()
    {
        var fixture = new Fixture();
        var rows = Enumerable.Range(1, 81).Select(n => Credit with
        {
            EconomicId = $"credit-{n}",
            Record = Credit.Record with { ExternalTransactionId = $"external-{n}" }
        }).ToArray();
        fixture.Accept(rows);
        var version = 0;
        foreach (var row in rows.Take(80))
            await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, version++, row)
                with
            { Treatment = StatementTreatment.CashInterest });
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.SaveRule, version++)
            with
        { Definition = Interest, RuleId = Rule });
        var simulated = await fixture.Service.SimulateAsync(new(Subject.ForPeriod(Period), Interest, Rule),
            "tenant", "company", "reviewer", default);
        simulated.Promotion!.CanPromote.Should().BeTrue();
        simulated.Matches.Should().Be(81);
        simulated.Changed.Should().Be(1);
        (await fixture.AllDrafts()).Should().BeEmpty();
        var approve = fixture.Command(StatementAccountingAction.ApproveRule, version++) with { RuleId = Rule, RuleRevision = 1 };
        await fixture.ExecuteAsync(approve, "reviewer");
        var current = await fixture.Service.GetAsync(Subject.ForPeriod(Period), "tenant", "company", default);
        current.Rows.Last().RuleId.Should().Be(Rule);
        var before = await fixture.CloseAsync();
        before.Status.Should().Be("Blocked");
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.RetireRule, version) with
        { RuleId = Rule, RuleRevision = 1, RetireFrom = Interest.EffectiveFrom }, "reviewer");
        var after = await fixture.CloseAsync();
        after.Status.Should().Be("Blocked");
        after.RecordIds.Should().NotEqual(before.RecordIds);
        var foreign = () => fixture.Service.GetAsync(Subject.ForPeriod(Period), "other", "company", default);
        await foreign.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task TransferNeedsReciprocalReviewedLegsAndOneAtomicJournal()
    {
        var fixture = new Fixture();
        var other = Subject with { FundAccountId = Guid.NewGuid() };
        var from = Credit with
        {
            EconomicId = "from",
            Record = Credit.Record with
            { CashAmount = -15, ActivityType = "transfer", Description = "Between accounts" }
        };
        var to = Credit with
        {
            EconomicId = "to",
            Record = from.Record with
            { CashAmount = 15, Account = "other", ExternalTransactionId = "T" }
        };
        fixture.Accept(from);
        fixture.AcceptFor(other, to);
        var choice = fixture.Command(StatementAccountingAction.Adjudicate, 0, from) with
        {
            Treatment = StatementTreatment.InternalTransfer,
            CounterpartyAccountId = other.FundAccountId,
            CounterpartyEconomicId = to.EconomicId
        };
        await fixture.ExecuteAsync(choice);
        var prepare = fixture.Command(StatementAccountingAction.Prepare, 1, from);
        (await fixture.ExecuteAsync(prepare)).Outcomes.Single().Status.Should().Be("Blocked");
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 0, to) with
        {
            Scope = other.ForPeriod(Period),
            Treatment = StatementTreatment.InternalTransfer,
            CounterpartyAccountId = Subject.FundAccountId,
            CounterpartyEconomicId = from.EconomicId
        });
        var outcome = await fixture.ExecuteAsync(prepare);
        outcome.Outcomes.Single().Status.Should().Be("Draft");
        var receiving = (await fixture.Store.ReadAsync(other, default)).Changes.Last().Claim!;
        outcome.Outcomes.Single().JournalEntryId.Should().Be(receiving.JournalEntryId);
        var draft = (await fixture.AllDrafts()).Single();
        draft.Lines.Select(l => l.LedgerAccountFinancialAccountId).Should().Equal(
            other.FundAccountId.ToString("D"), Subject.FundAccountId.ToString("D"));
        draft.EvidenceLinks.Should().Contain(ClassificationEvidence.Link("FinancialTransaction", "to"));
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");
    }

    internal sealed class Fixture : IClassificationPopulationSource
    {
        internal static readonly LedgerBookRecord Book = new(Subject.LedgerBookId, Subject.FundProfileId,
            Subject.EntityId, FundStructureNodeKindDto.Entity, "Scoped", "USD", Now, Now);
        internal static readonly LedgerAccountingPeriod Open = new(Period, Book.LedgerBookId,
            2026, 1, "January", new(2026, 1, 1), new(2026, 1, 31), "Open", Now, null, 0)
        { MutationActor = "controller" };
        internal static readonly ChartOfAccountsNodeDto[] Chart =
        [
            new("cash", "Assets:Cash", "Cash", "Asset"),
            new("interest", "Income:Interest", "Cash Interest Income", "Revenue"),
            new("commission", "Expenses:Commission", "Commission Expense", "Expense"),
            new("borrow", "Expenses:Borrow", "Stock Borrow Fee Expense", "Expense"),
            new("in-lieu", "Expenses:InLieu", "Dividend Expense", "Expense"),
            new("tax", "Expenses:Tax", "Withholding Tax Expense", "Expense"),
            new("commissionPayable", "Liabilities:Commission", "Commission Payable", "Liability"),
            new("taxPayable", "Liabilities:Tax", "Withholding Tax Payable", "Liability"),
            new("dividend", "Income:Dividend", "Dividend Income", "Revenue"),
            new("receivable", "Assets:Receivable", "Dividend Receivable", "Asset")
        ];

        private readonly Dictionary<ClassificationSubject, AcceptedFinancialTransaction[]> _accepted = [];
        private readonly IManualJournalEntryDraftStore _drafts;
        private readonly ClassificationCloseContributor _close;

        internal Fixture(ILedgerJournalStore? ledger = null, IClassificationStore? store = null, IManualJournalEntryDraftStore? drafts = null,
            ISecurityMasterQueryService? securities = null, IAutomatedJournalDividendPositionResolver? positions = null)
        {
            Ledger = ledger ?? Substitute.For<ILedgerJournalStore>();
            if (ledger is null)
            {
                Ledger.GetLedgerBookAsync(Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(Book);
                Ledger.GetPeriodAsync(Period, Arg.Any<CancellationToken>()).Returns(Open);
                Ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                    .Returns(Array.Empty<LedgerJournalEntryRecord>());
            }
            Store = store ?? new MemoryStore();
            _drafts = drafts ?? new InMemoryManualJournalEntryDraftStore();
            Configuration = Substitute.For<IAccountingConfigurationService>();
            Configuration.GetWorkspaceAsync("fund", Book.LedgerBookId, Arg.Any<CancellationToken>(), "tenant", "company")
                .Returns(_ => Task.FromResult(Workspace));
            Projector = new(Ledger, Configuration, _drafts, this, new StatementJournalPreview(positions,
                securities is null ? null : new CorporateActionDividendEventProducer(securities),
                DividendSettlementEventProducer.CreateOrNull(_drafts, securities)));
            var guard = new ClassificationDraftGuard(this, Projector, TimeProvider.System);
            Workbench = new(_drafts, Configuration, new InMemoryAccountingActionAuditStore(), securities, journalStore: Ledger,
                classificationGuard: () => guard);
            Service = new(this, Store, Projector, guard, new StatementDraftIntake(new(Workbench, _drafts, Configuration)), TimeProvider.System);
            _close = new(this, Ledger, _drafts, null, null, true, TimeProvider.System);
        }

        internal static async Task<Fixture> PostgresAsync(LedgerPostgresTestDatabase db)
        {
            await db.JournalStore.SaveLedgerBookAsync(Book);
            await db.JournalStore.SavePeriodAsync(Open, 0);
            return new(db.JournalStore, new PostgresClassificationStore(db.Options), new PostgresManualJournalEntryDraftStore(db.Options));
        }

        internal IClassificationStore Store { get; }
        internal ILedgerJournalStore Ledger { get; }
        internal IAccountingConfigurationService Configuration { get; }
        internal AccountingConfigurationWorkspaceDto Workspace { get; set; } =
            new("fund", Book.LedgerBookId, AccountingConfigurationStatusDto.Active, "v1", Now, [], Chart,
                [], [], [], [], TenantId: "tenant", CompanyId: "company");
        internal ClassificationProjectionService Projector { get; }
        internal ManualJournalEntryWorkbenchService Workbench { get; }
        internal StatementAccountingService Service { get; }
        internal IReadOnlyList<string> Issues { get; set; } = [];
        internal bool FailRead { get; set; }
        internal Guid? OrganizationId { get; set; } = Guid.Parse("c20f6959-4fe0-4d98-afc3-53d477bdf071");

        internal void Accept(params AcceptedFinancialTransaction[] transactions) => AcceptFor(Subject, transactions);
        internal void AcceptFor(ClassificationSubject subject, params AcceptedFinancialTransaction[] transactions) => _accepted[subject] = transactions;

        public async Task<ClassificationPopulation> LoadAsync(ClassificationSubject subject, Guid periodId, CancellationToken ct)
        {
            if (FailRead)
                throw new IOException("Unavailable");
            if (!_accepted.TryGetValue(subject, out var rows) || periodId != Period)
                throw new UnauthorizedAccessException();
            var history = await Store.ReadAsync(subject, ct);
            return new(history, Book, Open, rows, 0, false, Issues, OrganizationId);
        }

        internal StatementAccountingCommand Command(StatementAccountingAction action, int expected, params AcceptedFinancialTransaction[] rows) =>
            new(Subject.ForPeriod(Period), Guid.NewGuid(), expected, action, "Reviewed retained statement",
                "source-doc", Events: rows.Select(StatementEventSelection.Of).ToArray());

        internal Task<StatementAccountingResult> ExecuteAsync(StatementAccountingCommand command, string actor = "preparer") =>
            Service.ExecuteAsync(command, "tenant", "company", actor, default);
        internal async Task<Meridian.Contracts.Workstation.FinancialCloseCheckDto> CloseAsync() =>
            (await _close.EvaluateAsync(Subject.ForPeriod(Period), "tenant", "company", default))!;
        internal Task<IReadOnlyList<ManualJournalEntryDraftDto>> AllDrafts() =>
            _drafts.ListAsync("fund", Book.LedgerBookId, default, "tenant", "company");
        internal Task<ManualJournalEntryDraftDto> SubmitAsync(ManualJournalEntryDraftDto draft) =>
            Workbench.SubmitApprovalAsync(new(draft.JournalEntryId, "fund", draft.PreparedBy, draft.Version,
                LedgerBookId: Book.LedgerBookId, TenantId: "tenant", CompanyId: "company"));
        internal async Task<ManualJournalEntryDraftDto> ActAsync(ManualJournalEntryDraftDto draft,
            JournalEntryLifecycleActionDto action, string actor)
        {
            var evidence = $"/api/workstation/evidence/subjects/accounting-record/review/{action}/tenant/tenant/company/company/ledger-book/{Book.LedgerBookId:D}/{Period:D}";
            return (await Workbench.ApplyLifecycleActionAsync(new(draft.JournalEntryId, "fund", action, actor,
                draft.Version, "Synthetic review", EvidenceLinks: [evidence], LedgerBookId: Book.LedgerBookId,
                TenantId: "tenant", CompanyId: "company"))).JournalEntry;
        }
    }

    private sealed class MemoryStore : IClassificationStore
    {
        private readonly List<ClassificationAppend> _history = [];
        public Task<ClassificationHistory> ReadAsync(ClassificationSubject subject, CancellationToken ct) =>
            Task.FromResult(new ClassificationHistory(subject, _history.Where(h => h.Subject == subject).Select(h => h.Change).ToArray()));

        public Task AppendAsync(IReadOnlyList<ClassificationAppend> changes, CancellationToken ct)
        {
            foreach (var append in changes)
            {
                _history.Count(c => c.Subject == append.Subject).Should().Be(append.ExpectedVersion);
                _history.Add(append);
            }
            return Task.CompletedTask;
        }
    }
}
