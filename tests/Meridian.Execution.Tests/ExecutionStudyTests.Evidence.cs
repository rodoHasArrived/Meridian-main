using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Execution.Tests;

public sealed partial class ExecutionStudyTests
{
    [Theory]
    [InlineData("fill-1", "fill-2", 101)]
    [InlineData(null, null, 110)]
    [InlineData("fill-1", "fill-1", 110)]
    public async Task ContradictoryEvidenceAtOneCumulativeQuantityIsNeverCollapsed(string? first, string? second, int price)
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("q"));
        var a = Report("q", 1, OrderStatus.PartiallyFilled, 5, 101);
        var b = Report("q", 2, OrderStatus.PartiallyFilled, 5, price);
        await journal.AppendAsync(a with { Report = a.Report! with { LastFillQuantity = 5, ExecutionId = first } });
        await journal.AppendAsync(b with { Report = b.Report! with { LastFillQuantity = 5, ExecutionId = second } });
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(6), [Mid(6, 105)]);
        Assert.Equal("conflicting-execution", Assert.Single(report.Excluded).Reason);
        Assert.Empty(report.FirstFill);
        Assert.Null(report.TotalShortfall);
    }

    [Fact]
    public async Task BackfilledActivityTradeTimeCannotBecomeReceiptTime()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("q"));
        var before = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        await journal.AppendAsync(new(1, "activity:abc", "paper", Account, "q", "ActivityFill", At(2),
            ActivityFill: new("abc", "broker", "XYZ", OrderSide.Buy, 10, 110, At(2))));
        var after = await journal.ExecutionStudyAsync(Account, "paper", Window(5), [Mid(5, 105)]);
        Assert.Equal(1, after.History!.OmittedActivityFills);
        Assert.Equal(before.Completion, after.Completion);
        Assert.Equal(0m, Assert.Single(after.Orders).Filled);
        Assert.Contains("unconfirmed-broker-activity", Assert.Single(after.Orders).Gaps);
        Assert.Null(after.Orders[0].Cost.OpportunityCost);
        Assert.Null(after.TotalShortfall);
        var report = Report("q", 1, OrderStatus.PartiallyFilled, 4, 101);
        await journal.AppendAsync(report with { RecordedAt = At(6), Report = report.Report! with { GatewayOrderId = "broker" } });
        var current = await journal.ExecutionStudyAsync(Account, "paper", Window(7), []);
        Assert.Equal(4, Assert.Single(current.Orders).Filled);
        Assert.Equal(Sec(1), Assert.Single(current.FirstFill).Elapsed);
    }

    [Theory]
    [InlineData(BrokerageActivitySubtype.TradeBust, "broker", null)]
    [InlineData(BrokerageActivitySubtype.TradeCorrection, null, "exec1")]
    [InlineData(BrokerageActivitySubtype.TradeCorrection, null, "broker-fill")]
    public async Task PriorReportCanBeReproducedAndLaterCorrectionsRetractOnlyLinkedOrders(
        BrokerageActivitySubtype subtype, string? broker, string? related)
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("A"));
        var entry = Report("A", 1, OrderStatus.Filled, 10, 101);
        await journal.AppendAsync(entry with { Report = entry.Report! with { GatewayOrderId = "broker", ExecutionId = "exec1" } });
        await journal.AppendAsync(Dispatch("B"));
        await journal.AppendAsync(Report("B", 2, OrderStatus.Filled, 10, 102));
        var initial = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal(31.10m, initial.TotalShortfall);
        await journal.AppendAsync(new(1, "activity:broker-fill", "paper", Account, "external:broker", "ActivityFill", At(1),
            ActivityFill: new("broker-fill", "broker", "XYZ", OrderSide.Buy, 10, 101, At(1))));
        await journal.AppendAsync(new(1, "canonical:C", "paper", Account, "", "ProviderActivity", At(3),
            Activity: new("C", "CORR", BrokerageActivityCategory.Trade, subtype, At(3), "USD", 0,
                OrderId: broker, RelatedEventId: related)));
        var current = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal("B", Assert.Single(current.Orders).OrderId);
        Assert.Equal("trade-correction-or-bust", Assert.Single(current.Excluded).Reason);
        Assert.Equal("C", Assert.Single(current.History!.CorrectionEventIds));
        Assert.Empty(current.History.UnlinkedCorrections);
        Assert.Null(current.TotalShortfall);
        Assert.Equal(20.55m, current.CoveredShortfall);
        var prior = await journal.ExecutionStudyAsync(Account, "paper", Window(5), [],
            throughRevision: initial.History!.AccountRevision);
        Assert.Equal(initial.TotalShortfall, prior.TotalShortfall);
        Assert.Empty(prior.History!.CorrectionEventIds);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => journal.ExecutionStudyAsync(Account, "paper",
            Window(5), [], throughRevision: current.History.AccountRevision + 1));
    }

    [Fact]
    public async Task UnlinkedCorrectionWithNoIdentifierWithholdsTheAffectedScopeOnly()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("A"));
        await journal.AppendAsync(Report("A", 1, OrderStatus.Filled, 10, 101));
        var bust = new ExecutionJournalEntry(1, "canonical:X", "other", Account, "", "ProviderActivity", At(1),
            Activity: new("X", "BUST", BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeBust,
                At(3), "USD", 0));
        await journal.AppendAsync(bust);
        Assert.Equal(10.55m, (await journal.ExecutionStudyAsync(Account, "paper", Window(5), [])).TotalShortfall);
        await journal.AppendAsync(bust with { Scope = "paper", EventId = "canonical:paper:X" });
        Assert.Equal(10.55m, (await journal.ExecutionStudyAsync(Account, "paper", Window(2), [])).TotalShortfall);
        var current = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal("X", Assert.Single(current.History!.UnlinkedCorrections));
        Assert.Equal("unresolved-trade-correction", Assert.Single(current.Excluded).Reason);
        Assert.Empty(current.Orders);
    }

    [Fact]
    public async Task StatusRereadChecksTheAverageAtItsRetainedPrecision()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("avg", quantity: 3));
        await journal.AppendAsync(Report("avg", 1, OrderStatus.PartiallyFilled, 1, 101));
        await journal.AppendAsync(Report("avg", 2, OrderStatus.Filled, 3, 102));
        var rounded = Report("avg", 3, OrderStatus.Filled, 3, 101.67m);
        await journal.AppendAsync(rounded with { Report = rounded.Report! with { FillPriceIsCumulativeAverage = true } });
        var consistent = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal(6.10m, consistent.TotalShortfall);
        Assert.Equal(2, Assert.Single(consistent.Orders).Fills.Count);

        var conflicting = Report("avg", 4, OrderStatus.Filled, 3, 110);
        await journal.AppendAsync(conflicting with { Report = conflicting.Report! with { FillPriceIsCumulativeAverage = true } });
        var invalid = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal("conflicting-fill-average", Assert.Single(invalid.Excluded).Reason);
        Assert.Null(invalid.TotalShortfall);
        Assert.Empty(invalid.Completion);
    }

    [Fact]
    public async Task SeparatelyRetainedActivityMatchingTheOmsFillDoesNotDoubleChargeIt()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("A"));
        await journal.AppendAsync(Report("A", 1, OrderStatus.Filled, 10, 101));
        await journal.AppendAsync(new(1, "activity:match", "paper", Account, "A", "ActivityFill", At(1),
            ActivityFill: new("match", "broker", "XYZ", OrderSide.Buy, 10, 101, At(1))));
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal(10.55m, report.TotalShortfall);
        Assert.Equal(1, report.History!.OmittedActivityFills);
        Assert.Single(Assert.Single(report.Orders).Fills);
    }

    [Fact]
    public async Task RepeatingIncrementalPricePreservesReportedCumulativeNotional()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("avg", quantity: 4));
        await journal.AppendAsync(Report("avg", 1, OrderStatus.PartiallyFilled, 1, 99));
        var average = Report("avg", 2, OrderStatus.Filled, 4, 100);
        await journal.AppendAsync(average with
        {
            Report = average.Report! with { LastFillQuantity = 3, FillPriceIsCumulativeAverage = true }
        });
        var current = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal(301m, Assert.Single(current.Orders).Fills[1].Notional);
        Assert.Equal(1.10m, current.TotalShortfall);
    }
}
