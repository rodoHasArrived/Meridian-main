using FluentAssertions;
using Meridian.Contracts.AccountingSystem;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewRunTests
{
    [Fact]
    public async Task Resume_ReusesCompletedPeriodsAndOnlyReadsTheFailedOneAfterRestart()
    {
        using var f = new ExternalGlReviewFixture();
        await f.CertifyAsync(await f.DraftRequestAsync());
        var january = f.Period(1);
        var february = f.Period(2);
        var march = f.Period(3);
        f.Provider.FailOn = february.StartDate;
        var request = new ExternalGlReviewRunRequestDto("q1",
            [new(march.PeriodId, FetchProvider: true), new(january.PeriodId, FetchProvider: true), new(february.PeriodId, FetchProvider: true)]);
        var result = await f.Review.StartAsync(f.Scope, request, "operator");
        result.Status.Should().Be("Partial");
        result.Periods.Select(p => p.Status).Should().Equal("Completed", "Failed", "Completed");
        result.Periods[1].Recovery.Should().NotContain("sensitive");
        f.Provider.Calls.Should().Be(4);
        var service = f.Restart();
        (await service.StartAsync(f.Scope, request, "operator")).Should().BeEquivalentTo(result);
        var collision = () => service.StartAsync(f.Scope, request with { Periods = [request.Periods[0]] }, "operator");
        await collision.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already bound*");
        f.Provider.FailOn = null;
        var repaired = await service.ResumeAsync(f.Scope, result.RunId, "reviewer");
        repaired.Status.Should().Be("Completed");
        repaired.Periods[0].Should().BeEquivalentTo(result.Periods[0]);
        repaired.Periods[2].Should().BeEquivalentTo(result.Periods[2]);
        repaired.Periods[1].Attempts.Should().Be(2);
        repaired.Periods.Should().OnlyContain(p => p.Comparison!.IsReconciled);
        (await service.ResumeAsync(f.Scope, result.RunId, "operator")).Should().BeEquivalentTo(repaired);
        f.Provider.Calls.Should().Be(5);
        service.GetRun(f.Scope with { CompanyId = "different" }, result.RunId).Should().BeNull();
        service.ListRuns(f.Scope with { LedgerBookId = Guid.NewGuid() }).Should().BeEmpty();
    }

    [Fact]
    public async Task GrossActivity_RevealsOffsettingErrorsAndAggregatesManyMeridianAccountsForward()
    {
        using var f = new ExternalGlReviewFixture();
        var request = await f.DraftRequestAsync();
        request = request with { Accounts = [.. request.Accounts, new("Bank", "100")], Groups = [new("100", "Cash reporting")] };
        await f.CertifyAsync(request);
        var january = f.Period(1);
        var february = f.Period(2);
        foreach (var period in f.Periods)
        {
            f.Journals[period.PeriodId].Add(ExternalGlReviewFixture.Entry(period, 3.67m, "Bank", "Capital", 2));
            f.Journals[period.PeriodId].Add(ExternalGlReviewFixture.Entry(period, 3.67m, "Capital", "Cash", 3, Meridian.Ledger.LedgerAccountType.Asset));
        }
        var run = await f.Review.StartAsync(f.Scope, new("gross",
            [new(january.PeriodId, request.ChartRevisionId), new(february.PeriodId, FetchProvider: true)]), "operator");
        run.Status.Should().Be("Completed");
        var comparison = run.Periods[1].Comparison!;
        comparison.IsReconciled.Should().BeFalse();
        var cash = comparison.Accounts.Single(r => r.ExternalAccountId == "100");
        cash.MeridianAccounts.Should().BeEquivalentTo("Bank", "Cash");
        cash.Meridian.Debit.Should().Be(129.01m);
        cash.Meridian.Credit.Should().Be(3.67m);
        cash.Difference.Closing.Should().Be(0m);
        cash.Difference.Debit.Should().Be(-3.67m);
        cash.Difference.Credit.Should().Be(-3.67m);
        cash.FirstObserved.Should().Be(january.StartDate);
        cash.Issues.Should().Contain("OffsettingGrossActivity");
        cash.MeridianJournalIds.Should().HaveCount(3);
        f.Provider.Calls.Should().Be(2);
    }

    [Fact]
    public async Task CumulativeBalances_RequireAnOpeningSnapshotAndShowUnexplainedClosingResiduals()
    {
        using var f = new ExternalGlReviewFixture();
        var jan = f.Period(1);
        var feb = f.Period(2);
        f.Provider.Transform = source => source with
        {
            Summary = source.Summary with { TrialBalanceBasis = new(jan.StartDate, [], null) }
        };
        var request = await f.DraftRequestAsync();
        await f.CertifyAsync(request);
        var run = await f.Review.StartAsync(f.Scope, new("opening",
            [new(jan.PeriodId, request.ChartRevisionId), new(feb.PeriodId, FetchProvider: true)]), "operator");
        var first = run.Periods.First().Comparison!;
        first.Issues.Should().Contain("OpeningUnavailable");
        first.IsReconciled.Should().BeFalse();
        var second = run.Periods[1];
        second.OpeningImportRevisionId.Should().Be(request.ChartRevisionId);
        var cash = second.Comparison!.Accounts.Single(r => r.ExternalAccountId == "100");
        cash.Provider.Opening.Should().Be(125.34m);
        cash.Provider.Unexplained.Should().Be(-125.34m);
        cash.Meridian.Closing.Should().Be(250.68m);
        cash.Issues.Should().Contain("ProviderRollForwardResidual");
    }

    [Fact]
    public async Task InvalidScopesAndDatesFailBeforeNetworkUseAndRateLimitsPauseTheBatch()
    {
        using var f = new ExternalGlReviewFixture();
        var one = f.Period(1);
        var two = f.Period(2);
        var policy = await f.DraftRequestAsync();
        await f.CertifyAsync(policy);
        var mismatched = () => f.Review.StartAsync(f.Scope, new("mismatch", [new(two.PeriodId, policy.ChartRevisionId)]), "operator");
        await mismatched.Should().ThrowAsync<InvalidOperationException>();
        var foreign = () => f.Review.StartAsync(f.Scope, new("foreign", [new(Guid.NewGuid(), FetchProvider: true)]), "operator");
        await foreign.Should().ThrowAsync<InvalidOperationException>();
        f.Provider.Calls.Should().Be(1);
        f.Provider.Transform = _ => throw new HttpRequestException("sensitive", null, System.Net.HttpStatusCode.TooManyRequests);
        var throttled = await f.Review.StartAsync(f.Scope,
            new("pause", [new(one.PeriodId, FetchProvider: true), new(two.PeriodId, FetchProvider: true)]), "operator");
        throttled.Periods.Select(row => row.Status).Should().Equal("Failed", "Pending");
        f.Provider.Calls.Should().Be(2);
        f.Provider.Transform = null;
        (await f.Review.ResumeAsync(f.Scope, throttled.RunId, "operator")).Status.Should().Be("Completed");
    }

    [Theory]
    [InlineData("duplicate", "DuplicateOrMissingExternalJournalId")]
    [InlineData("imbalance", "UnbalancedTrialBalance")]
    [InlineData("currency", "CurrencyConversionRequired")]
    public async Task InvalidProviderEvidence_MustNotProduceAReconciledDecision(string issue, string diagnostic)
    {
        using var f = new ExternalGlReviewFixture();
        var period = f.Period(1);
        await f.CertifyAsync(await f.DraftRequestAsync());
        f.Provider.Transform = source => issue switch
        {
            "duplicate" => source with
            {
                Summary = source.Summary with { JournalEntryCount = 2 },
                JournalEntries = [.. source.JournalEntries, source.JournalEntries[0]]
            },
            "imbalance" => source with { TrialBalance = [source.TrialBalance[0], source.TrialBalance[1] with { Credit = 125m }] },
            _ => source with { TrialBalance = [source.TrialBalance[0], source.TrialBalance[1] with { Currency = "GBP" }] }
        };
        var run = await f.Review.StartAsync(f.Scope, new(issue, [new(period.PeriodId, FetchProvider: true)]), "operator");
        run.Periods.Single().Comparison!.Issues.Should().Contain(diagnostic);
        run.Periods.Single().Comparison!.IsReconciled.Should().BeFalse();
    }
}
