using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.Operations;
using Meridian.Ledger;
using Xunit;
using MarkStatus = Meridian.FSharp.Ledger.MarkStatus;
using MarkTierAction = Meridian.FSharp.Ledger.MarkTierAction;

namespace Meridian.Tests.Application.Accounting;

public sealed class WaterfallMarkSelectionTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 07, 03, 21, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Session = DateOnly.FromDateTime(Cutoff.UtcDateTime);
    private static readonly MarkPriceQuote Primary = new(101m, "primary", "evidence:old", PriceAsOf: Session.AddDays(-4));
    private static readonly MarkPriceQuote Secondary = new(103m, "secondary", "evidence:fresh", PriceAsOf: Session);

    private static DailyMarkToMarketRequest Request() => new(
        new DailyPortfolioPricingPolicy("entity", "daily", "Daily", "market-close", "reviewer", Cutoff.AddMonths(-1)),
        "2026-07", Cutoff, "USD", [new MarkToMarketPosition("ABC", 10m, 98m)], "operator", "daily close");

    private static PriceSourceTier Tier(MarkPriceQuote? quote, bool advance = true) =>
        new(new Source(quote), FairValueLevel.Level1, "exchange") { ContinueIfStale = advance };

    [Fact]
    public async Task AuthorizedFallback_RetainsRejectedEvidenceAndUsesOnlyTheFreshMark()
    {
        var unused = new Source(null);
        var waterfall = new WaterfallMarkPriceSource([
            Tier(Primary),
            new(new Source(null), FairValueLevel.Level2, "empty"),
            new(new Source(Secondary), FairValueLevel.Level2, "vendor"),
            new(unused, FairValueLevel.Level3, "manual")
        ]);
        // A raw lookup has no authority to substitute a stale observation.
        (await waterfall.SelectAsync("ABC", Session)).Quote!.Price.Should().Be(101m);
        var service = new DailyMarkToMarketService(waterfall);
        (await service.PreviewAsync(Request())).BlockedPositionCount.Should().Be(0);
        var run = await service.PrepareAsync(Request());
        run.RejectedMarks.Should().BeEmpty();
        run.UnpricedSymbols.Should().BeEmpty();
        var decision = run.SourceSelections.Single().Selection;
        decision.UsedFallback.Should().BeTrue();
        decision.TierLabel.Should().Be("vendor");
        decision.Attempts.Select(a => a.Status).Should().Equal(MarkStatus.Stale, MarkStatus.MissingPrice, MarkStatus.Current);
        decision.Attempts.Select(a => a.Action).Should().Equal(MarkTierAction.Advance, MarkTierAction.Advance, MarkTierAction.Select);
        unused.Calls.Should().Be(0);
        var line = run.Projection!.Lines.Single();
        line.MarketValue.Should().Be(1030m);
        line.PriceSource.Should().Be("secondary");
        line.FairValueLevel.Should().Be(FairValueLevel.Level2);
        line.IsStalePriced.Should().BeFalse();
        var draft = run.Approval!.Draft;
        draft.IsBalanced.Should().BeTrue();
        draft.Metadata.EvidenceReferences.Single(r => r.Kind == "price-mark").Uri.Should().Be("evidence:fresh");
        var skipped = draft.Metadata.EvidenceReferences.Single(r => r.Kind == "rejected-stale-mark");
        skipped.Uri.Should().Be("evidence:old");
        skipped.EffectiveDate.Should().Be(Session.AddDays(-4));
        var replay = await service.PrepareAsync(Request());
        replay.Approval!.Draft.Metadata.IdempotencyKey.Should().Be(draft.Metadata.IdempotencyKey);
        var changed = new DailyMarkToMarketService(new WaterfallMarkPriceSource([
            Tier(Primary with { EvidenceReference = "evidence:corrected" }),
            new(new Source(Secondary), FairValueLevel.Level2, "vendor")
        ]));
        (await changed.PrepareAsync(Request())).Approval!.Draft.Metadata.IdempotencyKey.Should().NotBe(draft.Metadata.IdempotencyKey);
    }

    [Fact]
    public async Task SingleSourceAndCrossCheckedPreviews_KeepEvidenceIncludingFailuresInOneRead()
    {
        var primary = new Source(Secondary);
        var service = new DailyMarkToMarketService(new CrossCheckedMarkPriceSource(primary, () => []));
        var preview = await service.PreviewWithSourcesAsync(Request(), Cutoff);
        var selected = preview.SourceSelections.Single().Selection;
        selected.Quote!.Source.Should().Be("secondary");
        selected.Quote.Confidence.Should().Be(DailyPortfolioPriceConfidence.Medium);
        selected.Quote.EvidenceReference.Should().Contain("unavailable");
        selected.Attempts.Single().Action.Should().Be(MarkTierAction.Select);
        selected.Attempts.Single().Quote.Should().Be(selected.Quote);
        selected.UsedFallback.Should().BeFalse();
        primary.Calls.Should().Be(1);

        foreach (var (quote, status) in new (MarkPriceQuote?, MarkStatus)[]
        {
            (null, MarkStatus.MissingPrice),
            (Primary, MarkStatus.Stale),
            (Secondary with { EvidenceReference = "" }, MarkStatus.UnsupportedEvidence),
            (Secondary with { Confidence = DailyPortfolioPriceConfidence.Low }, MarkStatus.InsufficientConfidence)
        })
        {
            var source = new Source(quote);
            var result = await new DailyMarkToMarketService(source).PreviewWithSourcesAsync(Request(), Cutoff);
            result.Freshness.BlockedPositionCount.Should().Be(1);
            var rejected = result.SourceSelections.Single().Selection;
            rejected.Attempts.Single().Status.Should().Be(status);
            rejected.Quote.Should().BeNull();
            rejected.RejectedQuote.Should().Be(quote);
            source.Calls.Should().Be(1);
        }
    }

    [Fact]
    public async Task PreviewShowsPolicyAndEachSourceFromOnePassWithAnExplicitReportTime()
    {
        var first = new Source(Primary);
        var second = new Source(Secondary);
        var service = new DailyMarkToMarketService(new WaterfallMarkPriceSource([
            new(first, FairValueLevel.Level1, "exchange") { ContinueIfStale = true },
            new(second, FairValueLevel.Level2, "dealer")
        ]));
        var request = Request() with { QualityPolicy = new MarkPriceQualityPolicy(TimeSpan.FromDays(2), DailyPortfolioPriceConfidence.High) };
        var preview = await service.PreviewWithSourcesAsync(request, Cutoff.ToOffset(TimeSpan.FromHours(3)));
        preview.Freshness.EvaluatedAtUtc.Should().Be(Cutoff);
        preview.Freshness.EvaluatedAtUtc.Offset.Should().Be(TimeSpan.Zero);
        var entry = preview.SourceSelections.Single();
        entry.Policy.Version.Should().Be(preview.Freshness.PolicyVersion);
        entry.Policy.MaximumAgeDays.Should().Be(2);
        entry.Policy.MinimumConfidence.Should().Be(DailyPortfolioPriceConfidence.High);
        entry.Selection.Attempts.Select(a => a.ContinueIfStale).Should().Equal(true, false);
        entry.Selection.Attempts.Select(a => a.Label).Should().Equal("exchange", "dealer");
        entry.Selection.Quote!.Source.Should().Be("secondary");
        first.Calls.Should().Be(1);
        second.Calls.Should().Be(1);
        var draft = await service.PrepareAsync(request);
        draft.SourceSelections.Should().BeEquivalentTo(preview.SourceSelections);
    }

    [Fact]
    public async Task TierPolicy_UsesTheResolvedAgeAndConfidenceAndHonorsTheInclusiveBoundary()
    {
        var current = Primary with { PriceAsOf = Session.AddDays(-3) };
        var waterfall = new WaterfallMarkPriceSource([Tier(current), Tier(Secondary)]);
        var service = new DailyMarkToMarketService(waterfall);
        (await service.PrepareAsync(Request())).Projection!.Lines.Single().PriceSource.Should().Be("primary");
        var strict = Request() with { QualityPolicy = new MarkPriceQualityPolicy(TimeSpan.FromDays(1), DailyPortfolioPriceConfidence.High) };
        (await service.PrepareAsync(strict)).Projection!.Lines.Single().PriceSource.Should().Be("secondary");
        var disputed = new DailyMarkToMarketService(new WaterfallMarkPriceSource([
            Tier(current with { Confidence = DailyPortfolioPriceConfidence.Medium }), Tier(Secondary)
        ]));
        (await disputed.PreviewAsync(strict)).BlockedPositionCount.Should().Be(1);
        (await disputed.PrepareAsync(strict)).IsBlocked.Should().BeTrue();
    }

    [Fact]
    public async Task InvalidDisputedOrUnauthorizedMark_BlocksBeforeAnyLowerTierIsRead()
    {
        foreach (var tier in new[]
        {
            Tier(Primary, advance: false),
            Tier(Primary with { Confidence = DailyPortfolioPriceConfidence.Low }),
            Tier(Primary with { Confidence = (DailyPortfolioPriceConfidence)99 }),
            Tier(Primary with { Price = 0 }),
            Tier(Primary with { PriceAsOf = null }),
            Tier(Primary with { PriceAsOf = DateOnly.MinValue }),
            Tier(Primary with { PriceAsOf = Session.AddDays(1) }),
            Tier(Primary with { EvidenceReference = "" }),
            Tier(Primary with { Provenance = DataProvenance.Simulated }),
            Tier(Secondary with { Confidence = DailyPortfolioPriceConfidence.Low })
        })
        {
            var unused = new Source(Secondary);
            var service = new DailyMarkToMarketService(new WaterfallMarkPriceSource([
                tier, new(unused, FairValueLevel.Level2, "other")
            ]));
            var run = await service.PrepareAsync(Request());
            unused.Calls.Should().Be(0);
            run.HeldMarkRejected.Should().BeTrue();
            run.Approvals.Should().BeEmpty();
            run.SourceSelections.Single().Selection.Quote.Should().BeNull();
            run.SourceSelections.Single().Selection.Attempts.Single().Action.Should().Be(MarkTierAction.Block);
        }
    }

    [Fact]
    public async Task ExhaustingTiersPreservesTheOriginalStaleRejection()
    {
        var service = new DailyMarkToMarketService(new WaterfallMarkPriceSource([Tier(Primary), Tier(null)]));
        var run = await service.PrepareAsync(Request());
        run.IsBlocked.Should().BeTrue();
        run.StalePricedSymbols.Should().Equal("ABC");
        run.RejectedMarks.Single().EvidenceReference.Should().Be("evidence:old");
        run.SourceSelections.Single().Selection.UsedFallback.Should().BeFalse();
    }

    [Fact]
    public async Task RealMark_CannotFallThroughToSimulatedOrUndocumentedReplacement()
    {
        foreach (var replacement in new[] { Secondary with { Provenance = DataProvenance.Simulated }, Secondary with { Source = "" } })
        {
            var service = new DailyMarkToMarketService(new WaterfallMarkPriceSource([Tier(Primary), Tier(replacement)]));
            var run = await service.PrepareAsync(Request());
            run.IsBlocked.Should().BeTrue();
            run.SourceSelections.Single().Selection.Attempts.Last().Status.Should().Be(MarkStatus.UnsupportedEvidence);
            run.Approvals.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task CancellationWhileReadingATier_StopsBeforeSelectingOrTryingTheNextTier()
    {
        using var cancel = new CancellationTokenSource();
        var next = new Source(Secondary);
        var waterfall = new WaterfallMarkPriceSource([
            new(new Source(Primary, cancel.Cancel), FairValueLevel.Level1, "primary") { ContinueIfStale = true },
            new(next, FairValueLevel.Level2, "secondary")
        ]);
        var act = () => waterfall.SelectForValuationAsync("ABC", Session, ValuationFreshnessPolicy.Default, cancel.Token).AsTask();
        await act.Should().ThrowAsync<OperationCanceledException>();
        next.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void TierEvidenceRequiresANonblankLabel(string? label)
    {
        var configure = () => new WaterfallMarkPriceSource([Tier(Primary) with { Label = label! }]);
        configure.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DirectProjection_RejectsMisclassifiedOrUndocumentedAgeFallback()
    {
        var valid = new SkippedStaleMark("exchange", Primary.Source, Primary.EvidenceReference,
            Primary.Price, Session.AddDays(-4), DailyPortfolioPriceConfidence.High);
        var selected = new DailyPortfolioPriceMark("ABC", 10m, 98m, 103m, "secondary", "evidence:fresh", PriceObservedOn: Session);
        DailyPortfolioPricingProjection Project(DailyPortfolioPriceMark mark) =>
            DailyPortfolioPricingProjector.Project(new(Request().Policy, "2026-07", Cutoff, "USD", [mark]));
        var evidence = new[] { valid };
        var projected = Project(selected with { SkippedStaleMarks = evidence });
        evidence[0] = valid with { Price = 0m };
        projected.Lines.Single().SkippedStaleMarks.Should().ContainSingle().Which.Should().Be(valid);
        foreach (var invalid in new[]
        {
            valid with { ObservedOn = Session }, valid with { ObservedOn = Session.AddDays(1) },
            valid with { ObservedOn = Session.AddDays(-3) }, valid with { Price = -1m },
            valid with { Confidence = DailyPortfolioPriceConfidence.Low }, valid with { Tier = " " },
            valid with { Source = "" }, valid with { EvidenceReference = "" }, null!
        })
        {
            var project = () => Project(selected with { SkippedStaleMarks = [invalid] });
            project.Should().Throw<InvalidOperationException>();
        }
        var simulated = new DailyPortfolioPriceMark("ABC", 10m, 98m, 103m, "model", "evidence:model",
            PriceObservedOn: Session, Provenance: DataProvenance.Simulated)
        { SkippedStaleMarks = [valid] };
        var fabricated = () => Project(simulated);
        fabricated.Should().Throw<InvalidOperationException>();
    }

    private sealed class Source(MarkPriceQuote? quote, Action? onRead = null) : IMarkPriceSource
    {
        public int Calls { get; private set; }

        public Task<MarkPriceQuote?> GetMarkPriceAsync(string symbol, DateOnly asOf, CancellationToken ct = default)
        {
            Calls++;
            onRead?.Invoke();
            return Task.FromResult(quote);
        }
    }
}
