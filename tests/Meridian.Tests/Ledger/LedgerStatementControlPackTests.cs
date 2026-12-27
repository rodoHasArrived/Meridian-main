using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using NSubstitute;

namespace Meridian.Tests.Ledger;

public sealed class LedgerStatementControlPackTests
{
    private static readonly DateTimeOffset Start = new(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = new(2026, 7, 31, 23, 59, 59, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PeriodStatementsAndDetailShareExactBoundariesWithBackdatedAndTiedPostings(bool controlled)
    {
        var ledger = new Meridian.Ledger.Ledger();
        void Profit(DateTimeOffset at, string label, decimal amount) =>
            ledger.PostLines(at, label, [(LedgerAccounts.Cash, amount, 0m), (LedgerAccounts.RealizedGain, 0m, amount)]);

        Profit(End.AddTicks(1), "future", 1000m);
        Profit(End, "last-a", 3m);
        Profit(Start, "first-a", 5m);
        Profit(Start.AddTicks(-1), "prior", 100m);
        Profit(Start, "first-b", 7m);
        Profit(End, "last-b", 11m);

        var request = Request() with { StatementControl = controlled ? Definition() : null };
        var report = LedgerReportPackBuilder.Build(ledger, request);

        var activity = controlled ? 26m : 14m;
        report.Statements.CashFlow!.PeriodStart.Should().Be(Start);
        report.Statements.CashFlow.BeginningCash.Should().Be(126m - activity);
        report.Statements.CashFlow.NetCashFlow.Should().Be(activity);
        report.Statements.PartnersCapital!.EndingCapital.Should().Be(126m);
        report.Statements.PartnersCapital.AllocatedResult.Should().Be(activity);
        if (controlled)
            report.Statements.PeriodIncome!.NetIncome.Should().Be(activity);
        else
            report.Statements.PeriodIncome.Should().BeNull();

        var detail = report.Artifacts.Single(item => item.Name == "gl-detail.csv").Content;
        var expected = ledger.Journal.Where(entry => entry.Timestamp <= End &&
            (controlled ? entry.Timestamp >= Start : entry.Timestamp > Start))
            .OrderBy(entry => entry.Timestamp).ThenBy(entry => entry.JournalEntryId)
            .SelectMany(entry => entry.Lines.OrderBy(line => line.EntryId)).Select(line => line.EntryId);
        detail.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(row => Guid.Parse(row.Split(',')[2])).Should().Equal(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void ABlankAccountScope_CoversEveryAccount_InTheControlsAndTheStatements(string? financialAccountId)
    {
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(Start.AddDays(1), "Account profit",
            [(LedgerAccounts.CashAccount("account-1"), 25m, 0m), (LedgerAccounts.RealizedGain, 0m, 25m)]);

        var report = LedgerReportPackBuilder.Build(ledger, Request() with { StatementControl = Definition() },
            financialAccountId: financialAccountId);

        report.Statements.NetAssets.Should().Be(25m);
        report.StatementControl!.Rows.Single(row => row.Statement == "Cash Bridge" && row.RowKey == "ending-cash" && row.Measure == "Total")
            .Amount.Should().Be(25m);
        report.StatementControl.LineMappings.Should().HaveCount(2);
    }

    [Fact]
    public void BuildsTiedPeriodControlsFromAllJournalLinesIncludingClosingAndExchangeEffects()
    {
        var ledger = new Meridian.Ledger.Ledger();
        var foreignCash = LedgerAccounts.CashInCurrency("EUR");
        var instrument = Guid.NewGuid();
        ledger.PostLines(Start.AddDays(-1), "Opening capital", [(foreignCash, 1000m, 0m), (LedgerAccounts.CapitalAccount, 0m, 1000m)]);
        ledger.PostLines(Start.AddDays(1), "Realized profit", [(LedgerAccounts.Cash, 100m, 0m), (LedgerAccounts.RealizedGain, 0m, 100m)],
            new JournalEntryMetadata(Symbol: "ABC", SecurityId: instrument));
        ledger.PostLines(Start.AddDays(2), "Market mark", [(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("ABC")), 60m, 0m), (LedgerAccounts.UnrealizedGain, 0m, 60m)],
            new JournalEntryMetadata(Symbol: "ABC", SecurityId: instrument));
        ledger.PostLines(Start.AddDays(3), "Cash revaluation", [(foreignCash, 5m, 0m), (LedgerAccounts.UnrealizedFxGain, 0m, 5m)]);
        var fxJournal = ledger.Journal.Last().JournalEntryId;
        ledger.PostLines(End, "Hard close", [(LedgerAccounts.RealizedGain, 100m, 0m), (LedgerAccounts.UnrealizedGain, 60m, 0m),
            (LedgerAccounts.UnrealizedFxGain, 5m, 0m), (LedgerAccounts.RetainedEarnings, 0m, 165m)]);

        var report = LedgerReportPackBuilder.Build(ledger, Request() with
        {
            StatementControl = Definition() with { CashFxRevaluationJournalIds = [fxJournal] }
        });
        var controls = report.StatementControl!;

        controls.Rows.Single(row => row.RowKey == "net-income").Amount.Should().Be(165m);
        controls.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(1165m);
        controls.Rows.Single(row => row.RowKey == "ending-cash").Amount.Should().Be(1105m);
        controls.Rows.Single(row => row.RowKey == "exchange-rate-effects").Amount.Should().Be(5m);
        report.Statements.CashFlow!.NetCashFlow.Should().Be(100m);
        controls.Rows.Where(row => row.InstrumentId == instrument).Select(row => row.Amount).Should().BeEquivalentTo([100m, 60m]);
        controls.Rows.Where(row => row.Statement == "Agreement Controls").Should().OnlyContain(row => row.Amount == 0m);
        controls.LineMappings.Should().HaveCount(ledger.Journal.Sum(entry => entry.Lines.Count));
        controls.LineMappings.Where(line => line.IsClosingTransfer).Should().HaveCount(4)
            .And.OnlyContain(line => line.ProfitAndLossRowKey == null);
        report.Artifacts.Single(artifact => artifact.Name == LedgerStatementControlPack.ArtifactName).Content.Should().Be(controls.Serialize());
    }

    [Fact]
    public void RejectsAnUnbalancedDimensionalSubsetBeforeGivingItCertifiedControls()
    {
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(Start.AddDays(1), "Unbalanced perimeter",
        [
            (LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("ABC")), 100m, 0m, new LedgerLineDimensionSet(EntityId: "account-a")),
            (LedgerAccounts.CapitalAccount, 0m, 100m, new LedgerLineDimensionSet(EntityId: "account-b"))
        ]);
        var request = Request(new LedgerLineDimensionSet(EntityId: "account-a")) with { StatementControl = Definition() };

        var build = () => LedgerReportPackBuilder.Build(ledger, request);

        build.Should().Throw<LedgerValidationException>().WithMessage("*does not reconcile*");
    }

    [Fact]
    public void ControlledPackReadsAsOfJournalsAndEachAccountsScopedSupportOnce()
    {
        var book = new Meridian.Ledger.Ledger();
        var revenue = new LedgerAccount("Revenue:Fees", LedgerAccountType.Revenue);
        book.PostLines(Start.AddTicks(-1), "previous", [(LedgerAccounts.Cash, 7m, 0m), (revenue, 0m, 7m)]);
        book.PostLines(Start, "activity", [(LedgerAccounts.Cash, 3m, 0m), (revenue, 0m, 3m)]);
        book.PostLines(End, "close", [(revenue, 10m, 0m), (LedgerAccounts.RetainedEarnings, 0m, 10m)]);
        var ledger = Substitute.For<IReadOnlyLedger>();
        ledger.Journal.Returns(book.Journal);
        ledger.Accounts.Returns(book.Accounts);
        ledger.TrialBalanceAsOf(Arg.Any<DateTimeOffset>()).Returns(call => book.TrialBalanceAsOf(call.Arg<DateTimeOffset>()));
        ledger.GetJournalEntries(to: End).Returns(book.GetJournalEntries(to: End));
        ledger.GetEntries(Arg.Any<LedgerAccount>(), null, End).Returns(call => book.GetEntries(call.Arg<LedgerAccount>(), null, End));

        var pack = LedgerReportPackBuilder.Build(ledger, Request() with { StatementControl = Definition() });

        ledger.Received(1).GetJournalEntries(to: End);
        foreach (var account in book.Accounts)
            ledger.Received(1).GetEntries(account, null, End);
        var trial = pack.LineProvenance.Single(row => row.ArtifactName == "trial-balance.csv" && row.RowKey == "Revenue");
        var income = pack.LineProvenance.Single(row => row.ArtifactName == "income-statement.csv" && row.RowKey == "Revenue");
        trial.LedgerJournalEntryIds.Should().Equal(book.Journal.Select(entry => entry.JournalEntryId));
        income.LedgerJournalEntryIds.Should().Equal(book.Journal[1].JournalEntryId);
        income.Value.Should().Be(3m);
        pack.Artifacts.Single(artifact => artifact.Name == "gl-detail.csv").Content.Should().Contain(book.Journal[2].JournalEntryId.ToString("D"));
        pack.Artifacts.Single(artifact => artifact.Name == "pnl-by-strategy-symbol.csv").Content.Should().Contain(",,3,0,3");
    }

    [Fact]
    public void AnnualPackSeparatesClosingTransfersAndKeepsFirstDayIncomeInAllExports()
    {
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(Start.AddTicks(-1), "Opening capital",
            [(LedgerAccounts.Cash, 1000m, 0m), (LedgerAccounts.CapitalAccount, 0m, 1000m)]);
        ledger.PostLines(Start, "First day profit",
            [(LedgerAccounts.Cash, 100m, 0m), (LedgerAccounts.RealizedGain, 0m, 100m)]);
        var profit = ledger.Journal.Last().JournalEntryId;
        ledger.PostLines(End, "Close retained earnings",
            [(LedgerAccounts.RealizedGain, 100m, 0m), (LedgerAccounts.RetainedEarnings, 0m, 100m)]);
        var request = Request() with
        {
            StatementControl = Definition() with { FiscalYearCloseReceiptId = Guid.NewGuid() }
        };

        var report = LedgerReportPackBuilder.Build(ledger, request);

        report.Statements.NetIncome.Should().Be(0m);
        report.Statements.PeriodIncome!.NetIncome.Should().Be(100m);
        report.Statements.CashFlow!.BeginningCash.Should().Be(1000m);
        report.StatementControl!.Rows.Single(row => row.RowKey == "net-income").Amount.Should().Be(100m);
        report.StatementControl.Rows.Where(row => row.Statement == "Fiscal Close" && row.Label == "Retained Earnings")
            .Select(row => (row.Measure, row.Amount)).Should().Equal(
                ("Before closing transfers", 0m), ("Posted closing transfers", 100m),
                ("After closing transfers", 100m), ("Next-year opening", 100m));
        report.Artifacts.Single(item => item.Name == "income-statement.csv").Content.Should().Contain("Realized Gain");
        report.LineProvenance.Where(item => item.ArtifactName == "income-statement.csv")
            .Should().OnlyContain(item => item.LedgerJournalEntryIds.Count == 1 && item.LedgerJournalEntryIds[0] == profit);
    }

    private static LedgerReportPackRequest Request(LedgerLineDimensionSet? scope = null) =>
        new("report-1", "fund-a", "2026-07", Start, End, End, "USD", "controller", End, lineDimensions: scope);

    private static LedgerStatementControlDefinition Definition() => new(LedgerStatementControlDefinition.CurrentVersion, AccountingBasisKindDto.Gaap);
}
