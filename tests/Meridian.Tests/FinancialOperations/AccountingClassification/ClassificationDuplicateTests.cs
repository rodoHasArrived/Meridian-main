using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Xunit;
using static Meridian.Tests.FinancialOperations.AccountingClassification.AccountingRuleBookTests;
using static Meridian.Tests.FinancialOperations.AccountingClassification.TransactionClassifierTests;
using Fixture = Meridian.Tests.FinancialOperations.AccountingClassification.StatementAccountingWorkflowTests.Fixture;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

/// <summary>A batch and a file can deliver one bank credit under two provider IDs.</summary>
public sealed class ClassificationDuplicateTests
{
    private static readonly AcceptedFinancialTransaction Copy = Credit with
    {
        EconomicId = "event-2",
        RunId = "file",
        BatchId = Guid.Empty,
        Institution = "Bank feed",
        Record = Credit.Record with { ExternalTransactionId = "FEED-9", Description = "INT PAYMENT" }
    };

    private static ClassificationDisposition Disposition(params AcceptedFinancialTransaction[] rows) =>
        new(new(new(Subject, []), Fixture.Book, Fixture.Open, rows, 0, false, []), [], []);

    private static bool Flagged(AcceptedFinancialTransaction other)
    {
        var disposition = Disposition(Credit, other);
        var forward = disposition.Duplicates(Credit).Count > 0;
        (disposition.Duplicates(other).Count > 0).Should().Be(forward, "a match must hold both rows");
        return forward;
    }

    [Fact]
    public async Task MatchingGrossAndNetTradeCopiesNeedTheSameUnitsChargesOrderAndReportedGain()
    {
        var fixture = new Fixture();
        var sale = Credit with
        {
            Record = Credit.Record with
            {
                Symbol = "XYZ",
                Quantity = -10m,
                Price = 10m,
                CashAmount = 100m,
                ActivityType = "trade",
                FeesCommission = 1m,
                OrderId = "order",
                ReportedRealizedGain = 0m,
                SecurityId = Guid.NewGuid()
            }
        };
        var copy = Copy with { Record = sale.Record with { ExternalTransactionId = "copy", CashAmount = 99m } };
        var request = fixture.Command(StatementAccountingAction.RequestExclusion, 0, copy) with { CounterpartyEconomicId = sale.EconomicId };
        foreach (var candidate in new[]
        {
            sale.Record with { OrderId = "other" }, sale.Record with { ReportedRealizedGain = null },
            sale.Record with { Quantity = -5m, Price = 20m },
            sale.Record with { ActivityType = "buy" }, sale.Record with { FeesCommission = 0m, CashAmount = 99m },
            sale.Record with { SecurityId = null, Symbol = "", ActivityType = "deposit", CashAmount = 99m, Quantity = 0m, Price = 0m }
        })
        {
            fixture.Accept(sale with { Record = candidate }, copy);
            var conflict = () => fixture.ExecuteAsync(request);
            await conflict.Should().ThrowAsync<InvalidOperationException>().WithMessage("*same security*");
        }
        fixture.Accept(sale, copy);
        (await RowAsync(fixture, copy)).DuplicateCount.Should().Be(1);
        await fixture.ExecuteAsync(request);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.ApproveExclusion, 1, copy), "controller");
        (await RowAsync(fixture, copy)).Status.Should().Be(ClassificationStatus.Excluded);
        (await RowAsync(fixture, sale)).DuplicateCount.Should().Be(0);

        fixture.Accept(sale with { Record = sale.Record with { OrderId = "replacement" } }, copy);
        (await RowAsync(fixture, copy)).Status.Should().Be(ClassificationStatus.CorrectionRequired);
    }

    [Fact]
    public void OnlyMatchingEconomicsFromAnotherImportAreFlagged()
    {
        Flagged(Copy).Should().BeTrue();
        Flagged(Copy with { Record = Copy.Record with { Currency = " usd ", CashAmount = 15.00m } }).Should().BeTrue();
        Flagged(Copy with { Record = Copy.Record with { TradeDate = new(2026, 1, 16), SettlementDate = new(2026, 1, 15) } }).Should().BeTrue();
        Flagged(Copy with { Record = Copy.Record with { Symbol = "ABC" } }).Should().BeTrue();

        Flagged(Copy with { RunId = Credit.RunId }).Should().BeFalse("the import workflow reviews its own rows");
        Flagged(Copy with { Record = Copy.Record with { CashAmount = -15m } }).Should().BeFalse();
        Flagged(Copy with { Record = Copy.Record with { CashAmount = 15.01m } }).Should().BeFalse();
        Flagged(Copy with { Record = Copy.Record with { Currency = "EUR" } }).Should().BeFalse();
        Flagged(Copy with { Record = Copy.Record with { TradeDate = new(2026, 1, 16) } }).Should().BeFalse();
        var declared = Copy with { Record = Copy.Record with { Kind = StatementRecordKind.Dividend, ActivityType = "dividend-declaration", ProviderActivityCode = "dividend-declaration" } };
        declared.Record.IsDividendDeclaration.Should().BeTrue();
        Flagged(declared).Should().BeFalse();
        var held = Credit with { Record = Credit.Record with { Symbol = "ABC", SecurityId = Guid.NewGuid() } };
        Disposition(held, Copy with { Record = Copy.Record with { Symbol = "XYZ" } }).Duplicates(held).Should().BeEmpty();
        Disposition(held, Copy with { Record = Copy.Record with { Symbol = "ABC", SecurityId = Guid.NewGuid() } })
            .Duplicates(held).Should().BeEmpty();
        // Separate trades often settle together. A shared settlement date alone is not a match.
        var first = Credit with { Record = Credit.Record with { SettlementDate = new(2026, 1, 20) } };
        Disposition(first, Copy with { Record = Copy.Record with { TradeDate = new(2026, 1, 16), SettlementDate = new(2026, 1, 20) } })
            .Duplicates(first).Should().BeEmpty();
    }

    [Fact]
    public async Task AnApprovedCopyReleasesTheOriginalAndCannotExcludeBothSides()
    {
        var fixture = new Fixture();
        fixture.Accept(Credit, Copy);
        await Adjudicate(fixture, 0, Credit);
        (await RowAsync(fixture, Credit)).Status.Should().Be(ClassificationStatus.PossibleDuplicate);
        var blocked = (await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 1, Credit))).Outcomes.Single();
        blocked.Status.Should().Be("Blocked");
        blocked.Message.Should().Contain("FEED-9");
        (await fixture.CloseAsync()).Status.Should().Be("Blocked");

        // Both directions are requested before either is approved.
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.RequestExclusion, 1, Copy) with
        { CounterpartyEconomicId = Credit.EconomicId });
        (await RowAsync(fixture, Credit)).Status.Should().Be(ClassificationStatus.PossibleDuplicate, "one person cannot release it");
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.RequestExclusion, 2, Credit) with
        { CounterpartyEconomicId = Copy.EconomicId });
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.ApproveExclusion, 3, Copy), "reviewer");
        var both = () => fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.ApproveExclusion, 4, Credit), "reviewer");
        await both.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer matches*");

        var copy = await RowAsync(fixture, Copy);
        copy.Status.Should().Be(ClassificationStatus.Excluded);
        copy.Explanation.Should().StartWith("Copy of Bank 123.");
        copy.DuplicateCount.Should().Be(0);
        await Adjudicate(fixture, 4, Credit);
        (await RowAsync(fixture, Credit)).Status.Should().Be(ClassificationStatus.Classified);
        (await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 5, Credit)))
            .Outcomes.Single().Status.Should().Be("Draft");

        // The exclusion stands only while the activity it repeats is still present unchanged.
        fixture.Accept(Copy);
        (await RowAsync(fixture, Copy)).Status.Should().Be(ClassificationStatus.CorrectionRequired);
        fixture.Accept(Credit with { RevisionId = "v2" }, Copy);
        (await RowAsync(fixture, Copy)).Status.Should().Be(ClassificationStatus.CorrectionRequired);
    }

    [Fact]
    public async Task AnExclusionForAnotherReasonDoesNotReleaseItsMatch()
    {
        var fixture = new Fixture();
        fixture.Accept(Credit, Copy);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.RequestExclusion, 0, Copy));
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.ApproveExclusion, 1, Copy), "reviewer");
        (await RowAsync(fixture, Copy)).Status.Should().Be(ClassificationStatus.Excluded);
        // The copy may have been booked by another workflow, so the original would count it twice.
        (await RowAsync(fixture, Credit)).Status.Should().Be(ClassificationStatus.PossibleDuplicate);
    }

    [Fact]
    public async Task ConfirmingBothOccurredCoversExactlyTheReviewedActivity()
    {
        var fixture = new Fixture();
        fixture.Accept(Credit, Copy);
        await Adjudicate(fixture, 0, Credit);
        var row = await RowAsync(fixture, Credit);
        row.Duplicates.Should().ContainSingle(d => d.EconomicId == Copy.EconomicId && d.ExternalTransactionId == "FEED-9");
        var confirm = fixture.Command(StatementAccountingAction.ConfirmSeparate, 1, Credit) with { DuplicateFingerprint = row.DuplicateFingerprint };

        // A third delivery arrives after the operator read the page. It does not change the history version.
        var third = Copy with { EconomicId = "event-3", RunId = "file-2", Record = Copy.Record with { ExternalTransactionId = "FEED-10" } };
        fixture.Accept(Credit, Copy, third);
        var stale = () => fixture.ExecuteAsync(confirm);
        await stale.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Refresh*");
        fixture.Accept(Credit, Copy);
        await fixture.ExecuteAsync(confirm);

        (await RowAsync(fixture, Credit)).Status.Should().Be(ClassificationStatus.Classified);
        (await RowAsync(fixture, Copy)).DuplicateCount.Should().Be(0, "the decision covers both rows");
        var workspace = await fixture.Service.GetAsync(Subject.ForPeriod(Period), "tenant", "company", default);
        workspace.Audit[0].Action.Should().Be("ConfirmSeparate");
        workspace.Audit[0].EconomicId.Should().Be(Credit.EconomicId);
        var retry = await fixture.ExecuteAsync(confirm);
        retry.Replayed.Should().BeTrue();

        fixture.Accept(Credit, Copy, third);
        (await RowAsync(fixture, Credit)).Duplicates.Should().ContainSingle(d => d.EconomicId == third.EconomicId);
        fixture.Accept(Credit, Copy with { RevisionId = "v2" });
        (await RowAsync(fixture, Credit)).Status.Should().Be(ClassificationStatus.PossibleDuplicate, "a corrected source needs a new decision");
    }

    [Fact]
    public async Task ACopyArrivingAfterPreparationStopsTheExistingDraft()
    {
        var fixture = new Fixture();
        fixture.Accept(Credit);
        await Adjudicate(fixture, 0, Credit);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 1, Credit));
        var draft = (await fixture.AllDrafts()).Single();
        fixture.Accept(Credit, Copy);
        (await RowAsync(fixture, Credit)).Status.Should().Be(ClassificationStatus.PossibleDuplicate);
        var submit = () => fixture.SubmitAsync(draft);
        await submit.Should().ThrowAsync<InvalidOperationException>().WithMessage("*FEED-9*");

        var row = await RowAsync(fixture, Credit);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.ConfirmSeparate, 2, Credit) with
        { DuplicateFingerprint = row.DuplicateFingerprint });
        (await fixture.SubmitAsync(draft)).Status.Should().Be(ManualJournalEntryStatusDto.Submitted);
    }

    [Fact]
    public async Task RuleSimulationReportsTheHoldInsteadOfProposingEntries()
    {
        var fixture = new Fixture();
        fixture.Accept(Credit, Copy);
        var simulated = await fixture.Service.SimulateAsync(new(Subject.ForPeriod(Period), Interest, Rule), "tenant", "company", "reviewer", default);
        simulated.Proposable.Should().Be(0);
        simulated.Rows.Should().Contain(r => r.EconomicId == Credit.EconomicId && r.Status == ClassificationStatus.PossibleDuplicate);
    }

    [Fact]
    public void RetainedAndRetriedPayloadsKeepTheirShape()
    {
        var fixture = new Fixture();
        // The request digest identifies a retry. A new null field would orphan commands sent before an upgrade.
        JsonSerializer.Serialize(fixture.Command(StatementAccountingAction.Prepare, 0, Credit)).Should().NotContain("DuplicateFingerprint");
        var change = new ClassificationChange(Guid.NewGuid(), "digest", "preparer", Now, "Both occurred", "doc",
            Separate: new(Period, Credit, [new("event-2", "v1")]));
        var restored = JsonSerializer.Deserialize<ClassificationChange>(JsonSerializer.Serialize(change))!;
        restored.Validate();
        restored.Separate!.Others.Should().Equal(new StatementEventRevision("event-2", "v1"));
        JsonSerializer.Serialize(change with { Separate = null, EnrolledPeriod = Period }).Should().NotContain("Separate");
        var empty = () => (change with { Separate = new(Period, Credit, []) }).Validate();
        empty.Should().Throw<ArgumentException>();
    }

    private static Task<StatementAccountingResult> Adjudicate(Fixture fixture, int version, AcceptedFinancialTransaction row) =>
        fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, version, row) with
        { Treatment = StatementTreatment.CashInterest });

    private static async Task<StatementAccountingRow> RowAsync(Fixture fixture, AcceptedFinancialTransaction source) =>
        (await fixture.Service.GetAsync(Subject.ForPeriod(Period), "tenant", "company", default))
            .Rows.Single(r => r.Event.EconomicId == source.EconomicId);
}
