using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Ledger;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewGroupTests
{
    private static async Task<ExternalGlPolicyDraftDto> IncomeAsync(ExternalGlReviewFixture f, string? fault = null)
    {
        f.Provider.Transform = source => source with
        {
            ChartAccounts = [source.ChartAccounts[0], source.ChartAccounts[1] with { AccountType = "Income" }],
            TrialBalance = [source.TrialBalance[0], source.TrialBalance[1] with
            {
                AccountType = "Income", Currency = fault == "currency" ? "EUR" : "USD"
            }]
        };
        var draft = await f.DraftRequestAsync();
        var period = f.Period(1);
        var journals = f.Journals[period.PeriodId];
        journals.Clear();
        journals.Add(ExternalGlReviewFixture.Entry(period, 25.3401m, "Cash", "Dividends", 1, LedgerAccountType.Revenue));
        journals.Add(ExternalGlReviewFixture.Entry(period, 49.9999m, "Cash", "Fees", 2, LedgerAccountType.Revenue));
        journals.Add(ExternalGlReviewFixture.Entry(period, 50m, "Cash", fault == "missing" ? "Fees" : "Interest",
            3, fault == "type" ? LedgerAccountType.Equity : LedgerAccountType.Revenue));
        return draft with
        {
            Accounts = [new("Cash", "100"), new("Dividends", "200"), new("Fees", "200"), new("Interest", "200")],
            Groups = [new("200", "Monthly income")]
        };
    }

    [Fact]
    public async Task Income_MatchesOnlyInAggregateAndRetainsComponentsAcrossRevisions()
    {
        using var f = new ExternalGlReviewFixture();
        var draft = await IncomeAsync(f);
        var policy = await f.CertifyAsync(draft);
        var period = f.Periods.Single();
        var run = await f.Review.StartAsync(f.Scope, new("income", [new(period.PeriodId, draft.ChartRevisionId)]), "operator");
        var result = run.Periods.Single();
        result.SourceReceipt!.RevisionId.Should().Be(draft.ChartRevisionId);
        result.PolicyId.Should().Be(policy.PolicyId);
        result.Comparison!.IsReconciled.Should().BeTrue();
        var income = result.Comparison.Accounts.Single(a => a.ExternalAccountId == "200");
        income.Meridian.Closing.Should().Be(-125.34m);
        income.Difference.Closing.Should().Be(0m);
        income.Group!.ComparisonScope.Should().Be("AggregateOnly");
        income.Group.Contributions.Select(c => c.Balance!.Closing).Should().Equal(-25.3401m, -49.9999m, -50m);
        var transfer = () => f.Review.PrepareExportAsync(f.Scope, new(run.RunId, period.PeriodId,
            [income.MeridianJournalIds.First()], ["evidence"]), "operator");
        await transfer.Should().ThrowAsync<InvalidOperationException>().WithMessage("*groups*");
        var revised = await f.CertifyAsync(draft with
        {
            SupersedesId = policy.PolicyId,
            Groups = [new("200", "New purpose")],
            Accounts = [.. draft.Accounts, new("Rent", "200")]
        });
        revised.PolicyId.Should().NotBe(policy.PolicyId);
        f.Restart().GetRun(f.Scope, run.RunId).Should().BeEquivalentTo(run);
    }

    [Theory]
    [InlineData("missing", "MissingRequiredMember")]
    [InlineData("type", "IncompatibleMemberClassification")]
    [InlineData("currency", "CurrencyConversionRequired")]
    public async Task IncompleteEvidence_BlocksAgreement(string fault, string issue)
    {
        using var f = new ExternalGlReviewFixture();
        var draft = await IncomeAsync(f, fault);
        await f.CertifyAsync(draft);
        var run = await f.Review.StartAsync(f.Scope, new("invalid",
            [new(f.Periods.Single().PeriodId, draft.ChartRevisionId)]), "operator");
        var result = run.Periods.Single().Comparison!;
        result.IsReconciled.Should().BeFalse();
        result.Issues.Concat(result.Accounts.SelectMany(a => a.Issues)).Should().Contain(issue);
    }

    [Fact]
    public async Task ZeroNetOpening_StillNeedsAnExternalGroupBalance()
    {
        using var f = new ExternalGlReviewFixture();
        var draft = await IncomeAsync(f);
        var january = f.Periods.Single();
        f.Journals[january.PeriodId].Clear();
        var february = f.Period(2);
        f.Journals[february.PeriodId] =
        [
            ExternalGlReviewFixture.Entry(february, 25.34m, "Cash", "Dividends", 1, LedgerAccountType.Revenue),
            ExternalGlReviewFixture.Entry(february, 50m, "Cash", "Fees", 2, LedgerAccountType.Revenue),
            ExternalGlReviewFixture.Entry(february, 50m, "Cash", "Interest", 3, LedgerAccountType.Revenue)
        ];
        await f.CertifyAsync(draft);
        var income = f.Provider.Transform!;
        f.Provider.Transform = source => income(source) with
        {
            Summary = source.Summary with { JournalEntryCount = 0, TrialBalanceLineCount = 1 },
            JournalEntries = [],
            TrialBalance = [source.TrialBalance[0] with { Debit = 0m }]
        };
        await f.Integration.ImportAsync(f.Provider.Request(f.Scope));
        var opening = f.Integration.ReviewHistory(f.Scope).Revisions.First().RevisionId;
        f.Provider.Transform = income;
        var run = await f.Review.StartAsync(f.Scope, new("opening",
            [new(february.PeriodId, FetchProvider: true, OpeningImportRevisionId: opening)]), "operator");
        var result = run.Periods.Single();
        result.OpeningReceipt!.RevisionId.Should().Be(opening);
        var group = result.Comparison!.Accounts.Single(a => a.ExternalAccountId == "200");
        group.Difference.Closing.Should().Be(0m);
        group.Issues.Should().Contain("MissingGroupOpeningBalance");
        result.Comparison.IsReconciled.Should().BeFalse();
    }

    [Fact]
    public async Task DifferentBasis_IsNeverIncludedInTheGroup()
    {
        using var f = new ExternalGlReviewFixture();
        var draft = await IncomeAsync(f);
        var period = f.Periods.Single();
        var journals = f.Journals[period.PeriodId];
        journals[2] = journals[2] with { AccountingBasis = Meridian.Contracts.Ledger.AccountingBasisKindDto.Tax };
        await f.CertifyAsync(draft);
        var run = await f.Review.StartAsync(f.Scope, new("basis", [new(period.PeriodId, draft.ChartRevisionId)]), "operator");
        var result = run.Periods.Single().Comparison!;
        result.Issues.Should().Contain("BookPolicyChanged");
        var income = result.Accounts.Single(a => a.ExternalAccountId == "200");
        income.Meridian.Closing.Should().Be(-75.34m);
        income.Group!.Contributions.Single(c => c.MeridianAccount == "Interest").Balance.Should().BeNull();
    }

    [Fact]
    public async Task SharedTargets_RequireAnExplicitPurposeAndUniqueMembers()
    {
        using var f = new ExternalGlReviewFixture();
        var draft = await IncomeAsync(f);
        foreach (var invalid in new[]
        {
            draft with { Groups = null },
            draft with { RequiredForClose = false, EffectiveFrom = draft.EffectiveFrom.AddDays(1) },
            draft with { Groups = [new("200", " ")] },
            draft with { Groups = [new("200", "One"), new("200", "Two")] },
            draft with { Accounts = [.. draft.Accounts, new(" FEES ", "100")] }
        })
        {
            var save = () => f.Review.DraftAsync(f.Scope, invalid, "maker");
            await save.Should().ThrowAsync<ArgumentException>();
        }
    }
}
