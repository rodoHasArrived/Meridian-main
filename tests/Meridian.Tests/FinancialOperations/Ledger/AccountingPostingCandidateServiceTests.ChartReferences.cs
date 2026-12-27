using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;

namespace Meridian.Tests.FinancialOperations.Ledger;

/// <summary>
/// A candidate posting names accounts from its book's configured chart, so its journal lines carry
/// that chart's reference. The reference records the chart as posted; retrying a posting after the
/// chart moved on is still a retry.
/// </summary>
public sealed partial class AccountingPostingCandidateServiceTests
{
    private static readonly string[] LoanPaymentCodes = ["9100", "9200", "9300"];

    [Fact]
    public async Task ChartReferences_ActiveCodedChart_AreKeptOnEveryJournalLine()
    {
        var ledger = await RuleLedger.CreateAsync();
        await AssignCodesAsync(ledger);
        var active = await ledger.ActivateAsync();

        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));

        var lines = ledger.Store.Appended.Should().ContainSingle().Subject.Entry.Lines;
        lines.Select(line => (line.Account.Name, line.ChartAccount)).Should().BeEquivalentTo(new[]
        {
            ("Operating Cash", new LedgerAccountChartReference("cash", active.ConfigurationVersion, "9100")),
            ("Loan Principal", new LedgerAccountChartReference("loan-principal", active.ConfigurationVersion, "9200")),
            ("Interest Income", new LedgerAccountChartReference("interest-income", active.ConfigurationVersion, "9300")),
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ChartReferences_DraftOrUncodedChart_VouchForNothing(bool coded, bool activated)
    {
        var ledger = await RuleLedger.CreateAsync();
        if (coded)
            await AssignCodesAsync(ledger);
        if (activated)
            await ledger.ActivateAsync();

        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));

        ledger.Store.Appended.Should().ContainSingle().Subject.Entry.Lines
            .Should().OnlyContain(line => line.ChartAccount == null);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public Task ChartReferences_PostgresRetryAfterAChartRevision_IsStillAReplay()
        => RetryAfterTheChartMovedOnAsync(codedWhenPosted: true);

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public Task ChartReferences_PostgresRetryOfAJournalPostedWithoutReferences_IsStillAReplay()
        => RetryAfterTheChartMovedOnAsync(codedWhenPosted: false);

    private static async Task RetryAfterTheChartMovedOnAsync(bool codedWhenPosted)
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        // Only the coded chart can post while unknown accounts are refused.
        database.Options.ChartEnforcement = codedWhenPosted ? LedgerChartEnforcementMode.Enforce : LedgerChartEnforcementMode.Report;
        var book = await database.JournalStore.SaveLedgerBookAsync(BuildLedgerBook(Guid.NewGuid(), AccountingBasisKindDto.Gaap));
        var period = await database.JournalStore.SavePeriodAsync(BuildPeriod(Guid.NewGuid(), book.LedgerBookId), 0);
        var ledger = await RuleLedger.CreateAsync(book.LedgerBookId, period.PeriodId);
        if (codedWhenPosted)
            await AssignCodesAsync(ledger);
        var posted = await ledger.ActivateAsync();
        var reviewed = await ReviewAsync(ledger.Candidates(), ledger.LoanPayment());
        await new AccountingPostingCandidatePostService(ledger.Candidates(), database.JournalStore).PostCandidateAsync(reviewed);

        if (!codedWhenPosted)
            await AssignCodesAsync(ledger);
        (await ledger.ActivateAsync()).ConfigurationVersion.Should().NotBe(posted.ConfigurationVersion);
        (await new AccountingPostingCandidatePostService(ledger.Candidates(), database.RestartJournalStore()).PostCandidateAsync(reviewed))
            .WasReplay.Should().BeTrue();

        (await database.JournalStore.GetByPeriodAsync(period.PeriodId)).Should().ContainSingle().Subject.Entry.Lines
            .Select(line => line.ChartAccount?.Revision)
            .Should().OnlyContain(revision => revision == (codedWhenPosted ? posted.ConfigurationVersion : null));
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task ChartReferences_PostgresEnforcement_StillRefusesAnUncodedConfiguredAccount()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        database.Options.ChartEnforcement = LedgerChartEnforcementMode.Enforce;
        var book = await database.JournalStore.SaveLedgerBookAsync(BuildLedgerBook(Guid.NewGuid(), AccountingBasisKindDto.Gaap));
        var period = await database.JournalStore.SavePeriodAsync(BuildPeriod(Guid.NewGuid(), book.LedgerBookId), 0);
        var ledger = await RuleLedger.CreateAsync(book.LedgerBookId, period.PeriodId);
        await ledger.ActivateAsync();
        var reviewed = await ReviewAsync(ledger.Candidates(), ledger.LoanPayment());

        var act = () => new AccountingPostingCandidatePostService(ledger.Candidates(), database.JournalStore).PostCandidateAsync(reviewed);

        await act.Should().ThrowAsync<LedgerValidationException>();
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId)).Should().BeEmpty();
    }

    [Fact]
    public void ChartReferences_RetainedReference_IsRestoredOnlyForTheSameChartAccount()
    {
        var retained = new LedgerAccountChartReference("cash", "v1", "9100");

        Restored(new("cash", "v2", "9100"), retained).Should().Be(retained);
        Restored(new("cash", "v2", "9100"), null).Should().BeNull();
        Restored(null, retained).Should().Be(retained);
        Restored(new("other-cash", "v2", "9100"), retained)!.NodeId.Should().Be("other-cash");
        Restored(new("cash", "v2", "9999"), retained)!.AccountCode.Should().Be("9999");

        static LedgerAccountChartReference? Restored(LedgerAccountChartReference? rebuilt, LedgerAccountChartReference? retained)
            => PostingChartAccounts.WithRetainedReferences(Entry(rebuilt), Entry(retained)).Lines[0].ChartAccount;

        static JournalEntry Entry(LedgerAccountChartReference? reference)
        {
            var id = Guid.NewGuid();
            var at = DateTimeOffset.UnixEpoch;
            return new JournalEntry(id, at, "entry",
            [
                new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Operating Cash", LedgerAccountType.Asset), 5m, 0m, "entry") { ChartAccount = reference },
                new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Interest Income", LedgerAccountType.Revenue), 0m, 5m, "entry"),
            ]);
        }
    }

    [Fact]
    public void ChartReferences_FindByAccount_NeverGuesses()
    {
        ChartOfAccountsNodeDto[] chart =
        [
            new("cash-a", "assets/cash-a", "Operating Cash", "Asset"),
            new("cash-b", "assets/cash-b", "Operating Cash", "Asset"),
            new("fees", "expenses/fees", "Fees", "Expense"),
            new("old-fees", "expenses/old-fees", "Fees", "Expense", IsArchived: true),
            new("bound", "assets/bound", "Custody Cash", "Asset", FinancialAccountId: "custody-1"),
        ];
        string? Find(string name, LedgerAccountType type, string? nodeId = null, string? financialAccountId = null)
            => PostingChartAccounts.FindByAccount(chart, new LedgerAccount(name, type, FinancialAccountId: financialAccountId), nodeId)?.NodeId;

        Find("Fees", LedgerAccountType.Expense).Should().Be("fees");
        Find("Operating Cash", LedgerAccountType.Asset).Should().BeNull("two accounts share the name");
        Find("Operating Cash", LedgerAccountType.Asset, "cash-b").Should().Be("cash-b");
        Find("Fees", LedgerAccountType.Expense, "cash-a").Should().BeNull("the named node is another account");
        Find("Fees", LedgerAccountType.Asset).Should().BeNull();
        Find("fees", LedgerAccountType.Expense).Should().BeNull("balances are keyed by exact name");
        Find("Custody Cash", LedgerAccountType.Asset).Should().BeNull("the node is bound to one custody account");
        Find("Custody Cash", LedgerAccountType.Asset, financialAccountId: "custody-1").Should().Be("bound");
    }

    private static async Task AssignCodesAsync(RuleLedger ledger)
    {
        var chart = (await ledger.Configuration.GetWorkspaceAsync("fund-alpha", ledger.Book)).ChartOfAccounts;
        foreach (var (id, code) in new[] { "cash", "loan-principal", "interest-income" }.Zip(LoanPaymentCodes))
        {
            await ledger.Configuration.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest("fund-alpha",
                chart.Single(node => node.NodeId == id) with { AccountCode = code },
                "controller@meridian.local", LedgerBookId: ledger.Book));
        }
    }
}
