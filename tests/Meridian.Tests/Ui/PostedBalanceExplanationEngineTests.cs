using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using static Meridian.Tests.Ui.PostedBalanceExplanationFixture;

namespace Meridian.Tests.Ui;

public sealed class PostedBalanceExplanationEngineTests
{
    [Fact]
    public void ClosingBridgeRetainsUnknownTwentyAndCancelsInheritedOpeningOnce()
    {
        var opening = Record(1000m, "Opening", prior: true);
        var income = Record(100m);
        var unknown = Record(20m, activity: null, evidence: false);
        var result = Explain([opening, income, unknown], [opening]);
        Assert.Equal("Incomplete", result.Status);
        Assert.Equal(1000m, result.PriorBalance);
        Assert.Equal(1120m, result.CurrentBalance);
        Assert.Equal(120m, result.Change);
        Assert.Equal(100m, result.ClassifiedChange);
        Assert.Equal(20m, result.UnclassifiedChange);
        Assert.Equal(0m, result.ReconciliationResidual);
        Assert.True(result.ArithmeticReconciled);
        Assert.Equal("NotPerformed", result.EvidenceVerification);
        Assert.Equal(1, result.MissingEvidenceCount);
        Assert.Equal(1, result.UnclassifiedEntryCount);
        Assert.Equal(1, result.CancelledInheritedEntryCount);
        Assert.Equal(2, result.TotalEntryCount);
        Assert.Equal(income.Entry.JournalEntryId, Assert.Single(result.Entries, item => item.ActivityType == "CouponIncome").JournalEntryId);
        Assert.Equal("Unreviewed", Assert.Single(Assert.Single(result.Entries, item => item.ActivityType == "CouponIncome").EvidenceReferences).ReviewStatus);
    }

    [Fact]
    public void OffsettingUnknownEntriesRemainIncompleteDespiteZeroNetChange()
    {
        var opening = Record(1000m, "Opening", prior: true);
        var result = Explain([opening, Record(20m, null), Record(-20m, null)], [opening]);
        Assert.Equal(0m, result.Change);
        Assert.Equal(0m, result.UnclassifiedChange);
        Assert.Equal(2, result.UnclassifiedEntryCount);
        Assert.Equal(2, result.TotalEntryCount);
        Assert.Equal("Incomplete", result.Status);
        Assert.Equal(0m, Assert.Single(result.Drivers).Change);
        Assert.Equal(2, Assert.Single(result.Drivers).EntryCount);
    }

    [Fact]
    public void MovementComparisonExplainsCurrentMinusPriorWithoutImplyingOpeningCash()
    {
        var result = Explain([Record(200m, type: LedgerAccountType.Revenue)],
            [Record(150m, prior: true, type: LedgerAccountType.Revenue)], PostedComparisonMeasureDto.Movements);
        Assert.Equal(PostedComparisonMeasureDto.Movements, result.Measure);
        Assert.Equal(150m, result.PriorBalance);
        Assert.Equal(200m, result.CurrentBalance);
        Assert.Equal(50m, result.ClassifiedChange);
        var driver = Assert.Single(result.Drivers);
        Assert.Equal(150m, driver.PriorAmount);
        Assert.Equal(200m, driver.CurrentAmount);
        Assert.Equal(50m, driver.Change);
        Assert.Equal(0, result.CancelledInheritedEntryCount);
        Assert.Equal(2, result.Entries.Count);
    }

    [Theory]
    [InlineData(LedgerAccountType.Asset)]
    [InlineData(LedgerAccountType.Expense)]
    [InlineData(LedgerAccountType.Liability)]
    [InlineData(LedgerAccountType.Revenue)]
    [InlineData(LedgerAccountType.Equity)]
    public void DecreasesKeepEachAccountNormalBalanceSign(LedgerAccountType type)
    {
        var opening = Record(100m, "Opening", prior: true, type: type);
        var result = Explain([opening, Record(-20m, "Adjustment", type: type)], [opening]);
        Assert.Equal(80m, result.CurrentBalance);
        Assert.Equal(-20m, result.ClassifiedChange);
        Assert.Equal(-20m, Assert.Single(result.Entries).Change);
    }

    [Fact]
    public void MissingReferencesDoNotBecomeIndependentVerificationEvenWhenArithmeticIsReady()
    {
        var result = Explain([Record(100m, evidence: false)], []);
        Assert.Equal("Ready", result.Status);
        Assert.True(result.ArithmeticReconciled);
        Assert.Equal(1, result.MissingEvidenceCount);
        Assert.Equal("NotPerformed", result.EvidenceVerification);
    }

    [Fact]
    public void ExactLargeAndFractionalAmountsAreNotRoundedOrPassedThroughFloatingPoint()
    {
        var opening = Record(9007199254740993.01m, prior: true);
        var result = Explain([opening, Record(0.0000000001m)], [opening]);
        Assert.Equal(9007199254740993.0100000001m, result.CurrentBalance);
        Assert.Equal(0.0000000001m, result.Change);
        Assert.Equal(0m, result.ReconciliationResidual);
    }

    [Fact]
    public void ChangedComparisonOperandRetainsAnExplicitResidual()
    {
        var sources = new[] { Record(100m) };
        var comparison = Comparison(sources, []);
        var key = AccountKey(comparison);
        comparison = comparison with
        {
            Lines = comparison.Lines.Select(line => line.AccountKey == key
                ? line with { CurrentBalance = 120m, Change = 120m } : line).ToArray()
        };
        var result = PostedBalanceExplanationEngine.Build(comparison, key, sources, [], Project(sources), []);
        Assert.Equal(100m, result.ClassifiedChange);
        Assert.Equal(20m, result.ReconciliationResidual);
        Assert.False(result.ArithmeticReconciled);
        Assert.Equal("Incomplete", result.Status);
    }

    [Fact]
    public void ADescriptionMentioningCouponNeverClassifiesMissingActivityMetadata()
    {
        var result = Explain([Record(100m, activity: null)], []);
        Assert.Null(Assert.Single(result.Entries).ActivityType);
        Assert.False(Assert.Single(result.Drivers).IsClassified);
        Assert.Equal(100m, result.UnclassifiedChange);
    }

    [Fact]
    public void MissingRawSourceCannotBeRepresentedAsZeroOrComplete()
    {
        var sources = new[] { Record(100m) };
        var comparison = Comparison(sources, []);
        var result = PostedBalanceExplanationEngine.Build(comparison, AccountKey(comparison), [], [], Project(sources), []);
        AssertUnavailable(result);
    }

    [Fact]
    public void ProjectionCannotChangeRetainedAmountsOrCanonicalIdentity()
    {
        var sources = new[] { Record(100m, securityId: Guid.NewGuid(), symbol: "SYN") };
        var projected = Project(sources);
        foreach (var identityChange in new[] { false, true })
        {
            var altered = projected.Select(journal => journal with
            {
                Lines = journal.Lines.Select(line => line.AccountName == "Selected account"
                    ? identityChange ? line with { SecurityId = Guid.NewGuid() } : line with { Debit = 101m } : line).ToArray()
            }).ToArray();
            var comparison = Comparison(sources, []) with { Lines = PostedPeriodComparisonService.CompareLines(altered, []) };
            AssertUnavailable(PostedBalanceExplanationEngine.Build(comparison, AccountKey(comparison), sources, [], altered, []));
        }
    }

    [Fact]
    public void DuplicateProjectedLinesFailClosed()
    {
        var sources = new[] { Record(100m) };
        var comparison = Comparison(sources, []);
        var projected = Project(sources).Select(journal => journal with { Lines = [.. journal.Lines, journal.Lines[0]] }).ToArray();
        AssertUnavailable(PostedBalanceExplanationEngine.Build(comparison, AccountKey(comparison), sources, [], projected, []));
    }

    [Fact]
    public void ConflictingInheritedJournalContentCannotCancelAsIfItWereTheSameFact()
    {
        var original = Record(100m, prior: true);
        var revised = original with
        {
            Entry = new JournalEntry(original.Entry.JournalEntryId, original.Entry.Timestamp, original.Entry.Description,
                original.Entry.Lines, original.Entry.Metadata with { ActivityType = "DifferentActivity" })
        };
        AssertUnavailable(Explain([revised], [original]));
    }

    [Fact]
    public void FutureKnowledgeCannotSupportTheExplanation()
    {
        var future = Record(100m) with { CreatedAt = Cutoff.AddSeconds(1) };
        AssertUnavailable(Explain([future], []));
    }

    [Fact]
    public void ReorderingEquivalentInputPopulationsProducesTheSameExplanation()
    {
        var sources = new[] { Record(50m, "CouponIncome", sequence: 1), Record(-5m, "Fee", sequence: 2) };
        var comparison = Comparison(sources, []);
        var first = PostedBalanceExplanationEngine.Build(comparison, AccountKey(comparison), sources, [], Project(sources), []);
        var reversed = sources.Reverse().ToArray();
        var second = PostedBalanceExplanationEngine.Build(comparison, AccountKey(comparison), reversed, [], Project(reversed), []);
        Assert.Equal(first.ExplanationHash, second.ExplanationHash);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));
    }

    [Fact]
    public void SourceLimitReturnsUnavailableInsteadOfTruncatingIntoAnApparentCompleteBridge()
    {
        var sources = Enumerable.Range(0, PostedBalanceExplanationEngine.MaximumContributingEntries + 1)
            .Select(index => Record(1m, sequence: index)).ToArray();
        var result = Explain(sources, []);
        AssertUnavailable(result);
        Assert.Contains("limit", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OverflowReturnsNoPartialFinancialAmounts()
    {
        var sources = new[] { Record(1m) };
        var comparison = Comparison(sources, []);
        var key = AccountKey(comparison);
        comparison = comparison with
        {
            Lines = comparison.Lines.Select(line => line.AccountKey == key
                ? line with { PriorBalance = -decimal.MaxValue, CurrentBalance = decimal.MaxValue } : line).ToArray()
        };
        AssertUnavailable(PostedBalanceExplanationEngine.Build(comparison, key, sources, [], Project(sources), []));
    }

    private static PostedBalanceExplanationDto Explain(IReadOnlyList<LedgerJournalEntryRecord> current,
        IReadOnlyList<LedgerJournalEntryRecord> prior, PostedComparisonMeasureDto measure = PostedComparisonMeasureDto.ClosingBalances)
    {
        var comparison = Comparison(current, prior, measure);
        return PostedBalanceExplanationEngine.Build(comparison, AccountKey(comparison), current, prior, Project(current), Project(prior));
    }

    private static void AssertUnavailable(PostedBalanceExplanationDto result)
    {
        Assert.Equal("Unavailable", result.Status);
        Assert.Null(result.CurrentBalance);
        Assert.Null(result.Change);
        Assert.Null(result.ClassifiedChange);
        Assert.Null(result.ExplanationHash);
        Assert.Empty(result.Drivers);
        Assert.Empty(result.Entries);
        Assert.False(result.ArithmeticReconciled);
    }
}
