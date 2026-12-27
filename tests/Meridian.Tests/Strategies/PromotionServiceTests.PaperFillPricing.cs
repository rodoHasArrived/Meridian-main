using FluentAssertions;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A live decision that rests on paper fills must say whether those fills could have been priced
/// on stale quotes, because in-process paper matching has no observation age limit by default.
/// </summary>
public sealed partial class PromotionServiceTests
{
    [Theory]
    [InlineData("unrecorded", true, "How paper fills were priced is not recorded")]
    [InlineData("unbounded", true, "Paper fills could use quotes of any age")]
    [InlineData("windowed", false, "Paper fills used recent quotes only")]
    [InlineData("windowed-scaffold", true, "Paper market orders could fill at a placeholder price")]
    [InlineData("unbounded-scaffold", true, "Paper market orders could fill at a placeholder price")]
    [InlineData("broker", false, "Paper fills came from the broker's paper venue")]
    public async Task Evaluate_PaperRun_DisclosesHowItsFillsWerePriced(string scenario, bool acknowledge, string title)
    {
        var service = BuildService(out var store);
        var source = CompletedBacktest();
        var paper = CompletedPaper(source.RunId);
        paper = scenario switch
        {
            "unbounded" => paper with { PaperFillPricing = PaperFillPricing.InProcess(null) },
            "windowed" => paper with { PaperFillPricing = PaperFillPricing.InProcess(TimeSpan.FromSeconds(30)) },
            "windowed-scaffold" => paper with { PaperFillPricing = PaperFillPricing.InProcess(TimeSpan.FromSeconds(30), true) },
            "unbounded-scaffold" => paper with { PaperFillPricing = PaperFillPricing.InProcess(null, true) },
            "broker" => paper with { PaperFillPricing = PaperFillPricing.BrokerPaper },
            _ => paper
        };
        await store.RecordRunAsync(source);
        await store.RecordRunAsync(paper);

        var result = await service.EvaluateAsync(paper.RunId);

        var disclosure = Disclosure(result, PromotionDisclosureCodes.PaperFillPricing);
        disclosure.Title.Should().Be(title);
        disclosure.RequiresAcknowledgement.Should().Be(acknowledge);
        if (scenario.EndsWith("scaffold", StringComparison.Ordinal))
            disclosure.Detail.Should().Contain("PaperTrading:Gateway:AllowScaffoldMarketFills").And.NotContain("only from quotes");
        if (scenario.StartsWith("windowed", StringComparison.Ordinal))
            disclosure.Detail.Should().Contain("at most 30 seconds old");
        if (scenario.StartsWith("unbounded", StringComparison.Ordinal))
            disclosure.Detail.Should().Contain("PaperTrading:Gateway:MaxObservationAgeSeconds");
    }

    [Fact]
    public async Task Evaluate_Backtest_HasNoPaperFillPricingDisclosure()
    {
        var service = BuildService(out var store);
        var run = CompletedBacktest();
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.Disclosures.Should().NotContain(disclosure => disclosure.Code == PromotionDisclosureCodes.PaperFillPricing);
    }
}
