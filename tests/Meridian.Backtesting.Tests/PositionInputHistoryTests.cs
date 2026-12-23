using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Operations;
using Meridian.Ledger;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Every close retains all market inputs its position has used. These tests pin that evidence to
/// the full-list serialization, and pin the cost of posting a close to a fixed amount rather than
/// one that grows with the number of fills the position has held.
/// </summary>
public sealed class PositionInputHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EveryClose_RetainsAllInputsThePositionHadUsedByThen()
    {
        var ledger = new BacktestLedger(LedgerPolicy.Trading());
        var portfolio = CreatePortfolio(ledger);
        var used = new List<MarketDataInputEvidence>();
        var expectedByFill = new Dictionary<Guid, string>();

        for (var index = 0; index < 60; index++)
        {
            var closes = index % 2 == 1;
            var fill = Fill(index, closes ? -5 : 10);
            used.Add(Input(index));
            portfolio.ProcessFill(fill);
            if (closes)
                expectedByFill[fill.FillId] = MarketDataInputEvidenceTags.Create(used)[MarketDataInputEvidenceTags.InputsTag];
        }

        // Read after the run: earlier closes must not have picked up inputs of later fills.
        var closing = ledger.Journal.Where(entry => entry.Metadata.ActivityType == "sell").ToArray();
        closing.Should().HaveCount(30);
        foreach (var entry in closing)
        {
            var tags = entry.Metadata.Tags!;
            var expected = expectedByFill[entry.Metadata.FillId!.Value];
            tags[MarketDataInputEvidenceTags.InputsTag].Should().Be(expected);
            tags.TryGetValue(MarketDataInputEvidenceTags.InputsTag.ToUpperInvariant(), out var ignoringCase).Should().BeTrue();
            ignoringCase.Should().Be(expected);
            tags.Single(tag => tag.Key == MarketDataInputEvidenceTags.InputsTag).Value.Should().Be(expected);
            tags.Values.Should().Contain(expected);
            tags.Should().HaveCount(tags.Count).And.Contain("marketData.coverage", "conservative-position-history");

            // Durable journals, and copies made by later metadata edits, carry the full text.
            var reloaded = JsonSerializer.Deserialize<JournalEntryMetadata>(JsonSerializer.Serialize(entry.Metadata))!;
            reloaded.Tags!.ToArray().Should().Equal(tags.ToArray());
            entry.Metadata.Normalize().Tags!.ToArray().Should().Equal(tags.ToArray());
        }
    }

    [Fact]
    public void PostingAClose_DoesNotCostMoreAsThePositionAccumulatesFills()
    {
        var portfolio = CreatePortfolio(new BacktestLedger(LedgerPolicy.Trading()));
        var closeBytes = new List<long>();
        for (var index = 0; index < 2_000; index++)
        {
            // The position never goes flat, so its input history keeps growing. Opening and closing
            // the same quantity keeps the number of open lots constant.
            var fill = Fill(index, index == 0 ? 20 : index % 2 == 1 ? -10 : 10);
            var before = GC.GetAllocatedBytesForCurrentThread();
            portfolio.ProcessFill(fill);
            if (index % 2 == 1)
                closeBytes.Add(GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // Medians exclude the occasional list or dictionary growth. Copying the history into each
        // close costs about 500 KB by the end of this run.
        var early = Median(closeBytes.Skip(50).Take(101));
        var late = Median(closeBytes.TakeLast(101));
        late.Should().BeLessThan(early * 2);
    }

    private static long Median(IEnumerable<long> values)
    {
        var ordered = values.Order().ToArray();
        return ordered[ordered.Length / 2];
    }

    private static SimulatedPortfolio CreatePortfolio(BacktestLedger ledger)
        => new(1_000_000m, new FixedCommissionModel(0m), annualMarginRate: 0, annualShortRebateRate: 0, ledger, Start)
        {
            MarketDataInputEvidence = (_, at) => [Input((int)(at - Start).TotalDays)]
        };

    private static FillEvent Fill(int index, long quantity)
        => new(Guid.NewGuid(), Guid.NewGuid(), "SPY", quantity, 400m + (index % 7), 0m, Start.AddDays(index));

    private static MarketDataInputEvidence Input(int index)
        => new(ProviderId: "synthetic", EventReference: $"synthetic:SPY:HistoricalBar:{index}",
            ObservedAt: Start.AddDays(index));
}
