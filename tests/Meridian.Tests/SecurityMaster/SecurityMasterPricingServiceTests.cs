using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

// ISecurityMasterQueryService is declared in both Meridian.Application.SecurityMaster and
// Meridian.Contracts.SecurityMaster; the pricing service binds to the Application one.
using ISecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class SecurityMasterPricingServiceTests
{
    private static readonly Guid SecurityId = Guid.NewGuid();

    private static (SecurityMasterPricingService Service, ISecurityMasterPricingStore Store, ISecurityMasterQueryService QueryService)
        BuildSut()
    {
        var store = Substitute.For<ISecurityMasterPricingStore>();
        var queryService = Substitute.For<ISecurityMasterQueryService>();
        var service = new SecurityMasterPricingService(
            store, queryService, NullLogger<SecurityMasterPricingService>.Instance);
        return (service, store, queryService);
    }

    [Fact]
    public async Task ObservationPicker_RetainsSourceChoicesWithExactQuotationAndFreshness()
    {
        var (sut, store, query) = BuildSut();
        var asOf = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Bond"));
        var hierarchy = new SecurityPricingHierarchyDto(SecurityId, null,
            [new(1, "dealer", "Dealer", 1), new(2, "evaluated", "Evaluated", 1)], asOf.AddDays(-10), "operator");
        store.GetHierarchyAsOfAsync(SecurityId, null, asOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(hierarchy);
        var quotation = new SecurityPriceQuotationEvidence(SecurityPriceBasis.Clean,
            SecurityQuotationConvention.Per100Face, SecurityQuoteStatus.Bid, new(2026, 6, 2), "T+1");
        store.GetRawPricesAsync(SecurityId, asOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(
            new SecurityRawPriceDto[]
            {
                new("dealer", 98.5m, asOf, SecurityPriceUnit.PercentOfPar) { Quotation = quotation },
                new("evaluated", 99m, asOf.AddDays(-3), SecurityPriceUnit.PercentOfPar)
                    { Quotation = quotation with { Status = SecurityQuoteStatus.Evaluated } }
            });
        var observations = await sut.GetObservationSelectionsAsync(SecurityId, null, asOf);
        observations.Should().HaveCount(2);
        observations[0].Quotation.Should().Be(quotation);
        observations[0].IsStaleFallback.Should().BeFalse();
        observations[1].IsStaleFallback.Should().BeTrue();
        observations[0].Freshness!.Outcome.Should().Be(MarkFreshness.Fresh);
        observations[1].Freshness!.Outcome.Should().Be(MarkFreshness.Stale);
        observations.Should().OnlyContain(row => StaleMarkPolicy.MatchesReceipt(row, null));
        observations.Should().OnlyContain(row => row.SelectionReceiptId.HasValue && row.PriceKind == SecurityPriceKind.Raw);
        await store.Received(2).RetainPriceSelectionAsync(Arg.Any<SecurityPriceGoldenCopyDto>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IncompleteQuotation_IsExcludedAtWriteAndSelectionAndBlocksNewCloses()
    {
        var (service, store, query) = BuildSut();
        var instant = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        const SecurityPriceUnit unit = SecurityPriceUnit.PercentOfPar;
        var quote = new SecurityPriceQuotationEvidence(SecurityPriceBasis.Clean, SecurityQuotationConvention.Per100Face,
            SecurityQuoteStatus.Evaluated, new(2026, 6, 2), "T+1");
        var invalid = quote with { Status = SecurityQuoteStatus.Unspecified };
        var hierarchy = new SecurityPricingHierarchyDto(SecurityId, null,
            [new(1, "A", "A", 1), new(2, "B", "B", 1)], instant, "operator");
        var observations = new[]
        {
            new SecurityRawPriceDto("A", 99m, instant, unit) { Quotation = invalid },
            new SecurityRawPriceDto("B", 100m, instant, unit) { Quotation = quote }
        };
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Bond"));
        store.GetHierarchyAsOfAsync(SecurityId, null, instant, Arg.Any<CancellationToken>(), instant).Returns(hierarchy);
        store.GetRawPricesAsync(SecurityId, instant, Arg.Any<CancellationToken>(), instant).Returns(observations);
        foreach (var metadata in new[]
        {
            invalid, quote with { Status = (SecurityQuoteStatus)999 }, quote with { SettlementDate = default },
            quote with { SettlementBasis = " " }, quote with { Basis = SecurityPriceBasis.Unspecified },
            quote with { Convention = SecurityQuotationConvention.CurrencyPerUnit }
        })
        {
            var record = () => service.RecordRawPriceAsync(new(SecurityId, "A", 99m, instant, "operator", unit) { Quotation = metadata });
            await record.Should().ThrowAsync<ArgumentException>();
        }
        await store.DidNotReceiveWithAnyArgs().RecordRawPriceAsync(default!, default);
        var choices = await service.GetObservationSelectionsAsync(SecurityId, null, instant, knownAt: instant);
        choices.Should().ContainSingle().Which.SelectedSource.Should().Be("B");
        var selected = (await service.GetGoldenCopyPriceAsOfAsync(SecurityId, null, instant, knownAt: instant))!;
        selected.SelectedSource.Should().Be("B");
        selected.ComparisonPrices.Should().ContainSingle().Which.PctDiffFromGoldenCopy.Should().BeNull();
        selected.QualityEvidence!.PolicyVersion.Should().Be(2);
        selected.QualityEvidence.Sources.Single(s => s.SourceId == "A").Reason.Should().Be("InvalidQuotation");

        var line = new SecurityClosePriceLineDto(SecurityId, selected, observations, null, 100m, unit) { SecurityCurrency = "USD" };
        SecurityClosePriceEvidence.Assess([line], 5m).Should().ContainSingle().Which.Code.Should().Be("InvalidQuotation");
        var legacy = selected with { QualityEvidence = selected.QualityEvidence with { PolicyVersion = 1 } };
        SecurityClosePriceEvidence.Assess([line with { Selection = legacy }], 5m).Should().BeEmpty();
        SecurityClosePriceEvidence.Assess([line with { Selection = legacy with { QualityEvidence = null } }], 5m).Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidPrioritiesAndAgeLimits_CannotBeWrittenOrSelectedExplicitly()
    {
        var (service, store, query) = BuildSut();
        var instant = DateTimeOffset.UnixEpoch;
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Equity"));
        var primary = new PricingHierarchyEntryDto(1, "A", "Feed", 1);
        var secondary = new PricingHierarchyEntryDto(2, "B", "Other", 1);
        store.GetRawPricesAsync(SecurityId, instant, Arg.Any<CancellationToken>(), instant)
            .Returns(new[] { new SecurityRawPriceDto("A", 99m, instant, SecurityPriceUnit.CurrencyPerUnit) });
        foreach (var invalid in new[]
        {
            secondary with { Priority = 1 }, secondary with { SourceId = " a " }, secondary with { MaxDaysStale = -1 }, null!
        })
        {
            var hierarchy = new SecurityPricingHierarchyDto(SecurityId, null, [primary, invalid], instant, "operator");
            var write = () => service.UpsertPricingHierarchyAsync(hierarchy);
            await write.Should().ThrowAsync<ArgumentException>();
            store.GetHierarchyAsOfAsync(SecurityId, null, instant, Arg.Any<CancellationToken>(), instant).Returns(hierarchy);
            (await service.GetObservationSelectionsAsync(SecurityId, null, instant, knownAt: instant)).Should().BeEmpty();
            (await service.GetGoldenCopyPriceAsOfAsync(SecurityId, null, instant, knownAt: instant)).Should().BeNull();
        }
        await store.DidNotReceiveWithAnyArgs().RetainPriceSelectionAsync(default!, default, default);
    }

    [Fact]
    public void LegacyQuotationSerialization_RemainsUnchangedWhenUnspecified()
    {
        var observation = new SecurityRawPriceDto("legacy", 100m, DateTimeOffset.UnixEpoch, SecurityPriceUnit.PercentOfPar);
        System.Text.Json.JsonSerializer.Serialize(observation).Should().NotContain("Quotation");
    }

    [Theory]
    [InlineData(72, MarkFreshness.Fresh)]
    [InlineData(95, MarkFreshness.Fresh)]
    [InlineData(96, MarkFreshness.Stale)]
    public async Task StaleMarkBoundary_UsesWholeElapsedDaysAndOriginalScope(int hours, MarkFreshness expected)
    {
        var (sut, store, query) = BuildSut();
        var asOf = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var hierarchy = new SecurityPricingHierarchyDto(SecurityId, "A", [new(1, "source", "Source", 3)],
            asOf.AddMonths(-1), "operator");
        var observed = asOf.AddHours(-hours);
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Equity"));
        store.GetHierarchyAsOfAsync(SecurityId, "A", asOf, Arg.Any<CancellationToken>(), asOf).Returns(hierarchy);
        store.GetRawPricesAsync(SecurityId, asOf, Arg.Any<CancellationToken>(), asOf)
            .Returns(new[] { new SecurityRawPriceDto("source", 42m, observed, SecurityPriceUnit.CurrencyPerUnit) });

        var receipt = await sut.GetGoldenCopyPriceAsOfAsync(SecurityId, "A", asOf, knownAt: asOf);
        receipt.Should().NotBeNull();
        var decision = receipt!.Freshness!;
        decision.PolicyId.Should().Be("pricing-hierarchy-stale-mark");
        decision.Version.Should().Be(1);
        decision.Outcome.Should().Be(expected);
        decision.Reason.Should().Be(expected == MarkFreshness.Fresh ? "WithinSourceLimit" : "SourceLimitExceeded");
        decision.AgeDays.Should().Be(hours / 24);
        decision.MaximumDays.Should().Be(3);
        decision.EffectiveFrom.Should().Be(hierarchy.AsOf);
        decision.AccountId.Should().Be("A");
        receipt.IsStaleFallback.Should().Be(expected == MarkFreshness.Stale);

        var scenario = hierarchy with { Entries = [new(1, "source", "Source", 0)] };
        StaleMarkPolicy.Evaluate(SecurityId, "A", scenario, "source", observed, asOf).Outcome.Should().Be(MarkFreshness.Stale);
        StaleMarkPolicy.MatchesReceipt(receipt, "A").Should().BeTrue();
        StaleMarkPolicy.MatchesReceipt(receipt, "B").Should().BeFalse();
        StaleMarkPolicy.MatchesReceipt(receipt with { HierarchySnapshot = scenario }, "A").Should().BeFalse();
        StaleMarkPolicy.MatchesReceipt(receipt with { Freshness = decision with { Version = 2 } }, "A").Should().BeFalse();
        StaleMarkPolicy.MatchesReceipt(receipt with { Freshness = decision with { Reason = "override" } }, "A").Should().BeFalse();
        var preview = await sut.PreviewGoldenCopyPriceAsync(SecurityId, "A", asOf);
        preview!.Freshness.Should().Be(decision);
        preview.SelectionReceiptId.Should().BeNull();
        await store.Received(1).RetainPriceSelectionAsync(receipt, "A", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingOrForeignMarkEvidence_CannotRetainAnySelection()
    {
        var (sut, store, query) = BuildSut();
        var asOf = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var foreign = new SecurityPricingHierarchyDto(SecurityId, "other", [new(1, "source", "Source", 0)], asOf, "operator");
        var local = foreign with { AccountId = "A" };
        StaleMarkPolicy.Evaluate(SecurityId, "A", foreign, "source", asOf, asOf).Reason.Should().Be("HierarchyScopeMismatch");
        StaleMarkPolicy.Evaluate(Guid.NewGuid(), "A", local, "source", asOf, asOf).Outcome.Should().Be(MarkFreshness.Blocked);
        StaleMarkPolicy.Evaluate(SecurityId, "A", local, "unknown", asOf, asOf).Reason.Should().Be("InvalidSourceLimit");
        StaleMarkPolicy.Evaluate(SecurityId, "A", local, "source", default, asOf).Reason.Should().Be("MissingMarkInput");
        StaleMarkPolicy.Evaluate(SecurityId, "A", local, "source", asOf.AddTicks(1), asOf).Reason.Should().Be("NotYetEffective");
        StaleMarkPolicy.Evaluate(SecurityId, "A", null, "source", asOf, asOf).Outcome.Should().Be(MarkFreshness.Blocked);
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Equity"));
        store.GetHierarchyAsOfAsync(SecurityId, "A", asOf, Arg.Any<CancellationToken>(), asOf).Returns(foreign);
        store.GetRawPricesAsync(SecurityId, asOf, Arg.Any<CancellationToken>(), asOf)
            .Returns(new[] { new SecurityRawPriceDto("source", 100m, asOf, SecurityPriceUnit.PercentOfPar) });
        (await sut.GetGoldenCopyPriceAsOfAsync(SecurityId, "A", asOf, knownAt: asOf)).Should().BeNull();
        (await sut.GetObservationSelectionsAsync(SecurityId, "A", asOf, knownAt: asOf)).Should().BeEmpty();
        await store.DidNotReceiveWithAnyArgs().RetainPriceSelectionAsync(default!, default, default);
    }

    [Fact]
    public async Task MalformedSourceRowsAndUndefinedUnits_CannotYieldRawOrGoldenSelections()
    {
        var (sut, store, query) = BuildSut();
        var instant = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var source = new PricingHierarchyEntryDto(1, "feed", "Feed", 1);
        var hierarchy = new SecurityPricingHierarchyDto(SecurityId, null, [source], instant, "operator");
        var mark = new SecurityRawPriceDto("feed", 100m, instant, SecurityPriceUnit.PercentOfPar);
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Equity"));
        store.GetRawPricesAsync(SecurityId, instant, Arg.Any<CancellationToken>(), instant).Returns(new[] { mark });
        foreach (var incomplete in new[]
        {
            hierarchy with { Entries = null! },
            hierarchy with { Entries = [source, null!] },
            hierarchy with { Entries = [source, source with { SourceId = " " }] }
        })
        {
            StaleMarkPolicy.Evaluate(SecurityId, null, incomplete, "feed", instant, instant)
                .Reason.Should().Be("MissingMarkInput");
            await AssertNoSelection(incomplete);
        }

        store.GetRawPricesAsync(SecurityId, instant, Arg.Any<CancellationToken>(), instant)
            .Returns(new[] { mark with { Unit = (SecurityPriceUnit)255 }, mark with { SourceId = null! } });
        await AssertNoSelection(hierarchy);
        await store.DidNotReceiveWithAnyArgs().RetainPriceSelectionAsync(default!, default, default);

        async Task AssertNoSelection(SecurityPricingHierarchyDto input)
        {
            store.GetHierarchyAsOfAsync(SecurityId, null, instant, Arg.Any<CancellationToken>(), instant).Returns(input);
            (await sut.GetGoldenCopyPriceAsOfAsync(SecurityId, null, instant, knownAt: instant)).Should().BeNull();
            (await sut.GetObservationSelectionsAsync(SecurityId, null, instant, knownAt: instant)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task GetGoldenCopyPriceAsync_ReturnsNull_WhenSecurityNotFound()
    {
        var (sut, _, queryService) = BuildSut();
        queryService.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns((SecurityDetailDto?)null);

        var result = await sut.GetGoldenCopyPriceAsync(SecurityId, null);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData("Repo")]
    [InlineData("MoneyMarketFund")]
    [InlineData("CommercialPaper")]
    [InlineData("CertificateOfDeposit")]
    public async Task GetGoldenCopyPriceAsync_DoesNotInventCalculatedPrices(string assetClass)
    {
        var (sut, _, query) = BuildSut();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity(assetClass));
        (await sut.GetGoldenCopyPriceAsync(SecurityId, null)).Should().BeNull();
    }

    [Fact]
    public async Task GetGoldenCopyPriceAsync_SelectsHighestPriorityFreshSource()
    {
        var (sut, store, queryService) = BuildSut();
        queryService.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns(BuildSecurity("Equity"));

        var hierarchy = new SecurityPricingHierarchyDto(
            SecurityId, null,
            [
                new PricingHierarchyEntryDto(1, "refinitiv", "LSEG/Refinitiv", MaxDaysStale: 3),
                new PricingHierarchyEntryDto(2, "bloomberg", "Bloomberg BVAL", MaxDaysStale: 3)
            ],
            DateTimeOffset.UtcNow, "operator");

        store.GetHierarchyAsOfAsync(SecurityId, null, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(hierarchy);

        store.GetRawPricesAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new List<SecurityRawPriceDto>
            {
                new("refinitiv", 150.25m, DateTimeOffset.UtcNow.AddHours(-2), SecurityPriceUnit.CurrencyPerUnit),
                new("bloomberg", 150.20m, DateTimeOffset.UtcNow.AddHours(-4), SecurityPriceUnit.CurrencyPerUnit)
            });

        var result = await sut.GetGoldenCopyPriceAsync(SecurityId, null);

        result.Should().NotBeNull();
        result!.SelectedSource.Should().Be("refinitiv");
        result.GoldenCopyPrice.Should().Be(150.25m);
        result.IsStaleFallback.Should().BeFalse();
        result.ComparisonPrices.Should().HaveCount(1);
        result.ComparisonPrices[0].SourceId.Should().Be("bloomberg");
        result.QualityEvidence.Should().NotBeNull();
        result.QualityEvidence!.MedianPrice.Should().Be(150.225m);
        result.QualityEvidence.ComparableCount.Should().Be(2);
        result.QualityEvidence.Confidence.Should().Be("Moderate");
        var json = System.Text.Json.JsonSerializer.Serialize(result);
        var replay = System.Text.Json.JsonSerializer.Deserialize<SecurityPriceGoldenCopyDto>(json);
        replay!.QualityEvidence.Should().BeEquivalentTo(result.QualityEvidence);
        await store.Received(1).RetainPriceSelectionAsync(result, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetGoldenCopyPriceAsync_FallsBackToStaleSource_WhenAllExceedMaxDaysStale()
    {
        var (sut, store, queryService) = BuildSut();
        queryService.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns(BuildSecurity("Equity"));

        var hierarchy = new SecurityPricingHierarchyDto(
            SecurityId, null,
            [new PricingHierarchyEntryDto(1, "refinitiv", "LSEG/Refinitiv", MaxDaysStale: 1)],
            DateTimeOffset.UtcNow, "operator");

        store.GetHierarchyAsOfAsync(SecurityId, null, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(hierarchy);

        store.GetRawPricesAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new List<SecurityRawPriceDto>
            {
                new("refinitiv", 99.50m, DateTimeOffset.UtcNow.AddDays(-5), SecurityPriceUnit.CurrencyPerUnit)  // 5 days old > MaxDaysStale=1
            });

        var result = await sut.GetGoldenCopyPriceAsync(SecurityId, null);

        result.Should().NotBeNull();
        result!.IsStaleFallback.Should().BeTrue();
        result.DaysStale.Should().BeGreaterThan(1);
        result.QualityEvidence!.Decision.Should().Be("RequiresReview");
        result.QualityEvidence.MedianPrice.Should().BeNull();
        result.QualityEvidence.Sources.Single().Reason.Should().Be("StaleFallback");
    }

    [Fact]
    public async Task GetGoldenCopyPriceAsync_ReturnsNull_WhenNoHierarchyConfigured()
    {
        var (sut, store, queryService) = BuildSut();
        queryService.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns(BuildSecurity("Bond"));

        store.GetHierarchyAsOfAsync(SecurityId, null, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns((SecurityPricingHierarchyDto?)null);

        var result = await sut.GetGoldenCopyPriceAsync(SecurityId, null);

        result.Should().BeNull();
    }

    [Fact]
    public async Task HistoricalSelection_UsesCutoffHierarchyAndLatestEligibleObservation_WithComparableUnitsOnly()
    {
        var asOf = new DateTimeOffset(2026, 6, 30, 23, 59, 0, TimeSpan.Zero);
        var (sut, store, query) = BuildSut();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Repo"));
        store.GetHierarchyAsOfAsync(SecurityId, null, asOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityPricingHierarchyDto(SecurityId, null,
                [new(1, "market", "Market", 3)], asOf.AddDays(-10), "operator"));
        store.GetRawPricesAsync(SecurityId, asOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityRawPriceDto[] {
                new("market", 97m, asOf.AddDays(-2), SecurityPriceUnit.PercentOfPar),
                new("market", 98m, asOf.AddDays(-1), SecurityPriceUnit.PercentOfPar),
                new("market", 105m, asOf.AddDays(1), SecurityPriceUnit.PercentOfPar),
                new("comparison", 99m, asOf.AddDays(-1), SecurityPriceUnit.PercentOfPar),
                new("currency", 980m, asOf.AddDays(-1), SecurityPriceUnit.CurrencyPerUnit),
                new("legacy", 100m, asOf.AddDays(-1), SecurityPriceUnit.Unspecified)
            });
        var preview = await sut.PreviewGoldenCopyPriceAsync(SecurityId, null, asOf);
        preview.Should().NotBeNull();
        preview!.SelectionReceiptId.Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().RetainPriceSelectionAsync(default!, default, default);

        var result = await sut.GetGoldenCopyPriceAsOfAsync(SecurityId, null, asOf, knownAt: asOf);
        preview.Should().BeEquivalentTo(result! with { SelectionReceiptId = null });
        result!.GoldenCopyPrice.Should().Be(98m);
        result.Unit.Should().Be(SecurityPriceUnit.PercentOfPar);
        result.EvaluatedAsOf.Should().Be(asOf);
        result.HierarchyAsOf.Should().Be(asOf.AddDays(-10));
        result.SelectionReceiptId.Should().NotBeNull();
        result.HierarchySnapshot!.Entries.Single().SourceId.Should().Be("market");
        await store.Received(1).RetainPriceSelectionAsync(result, null, Arg.Any<CancellationToken>());
        result.ComparisonPrices.Single(p => p.SourceId == "comparison").PctDiffFromGoldenCopy.Should().Be(1.0204m);
        result.ComparisonPrices.Where(p => p.SourceId != "comparison").Should().OnlyContain(p => p.PctDiffFromGoldenCopy == null);
    }

    [Fact]
    public async Task MissingUnit_CannotSupportGoldenCopyOrNewObservation()
    {
        var (sut, store, query) = BuildSut();
        var asOf = DateTimeOffset.UtcNow;
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Bond"));
        store.GetHierarchyAsOfAsync(SecurityId, null, asOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityPricingHierarchyDto(SecurityId, null, [new(1, "legacy", "Legacy", 3)], asOf, "operator"));
        store.GetRawPricesAsync(SecurityId, asOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityRawPriceDto[] { new("legacy", 100m, asOf, SecurityPriceUnit.Unspecified) });
        (await sut.GetGoldenCopyPriceAsOfAsync(SecurityId, null, asOf)).Should().BeNull();
        await sut.Invoking(s => s.RecordRawPriceAsync(new(SecurityId, "legacy", 100m, asOf, "operator")))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task FutureHierarchy_CannotRewriteHistoricalSelection()
    {
        var (sut, store, query) = BuildSut();
        var asOf = DateTimeOffset.UtcNow;
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(BuildSecurity("Bond"));
        store.GetHierarchyAsOfAsync(SecurityId, null, asOf, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(new SecurityPricingHierarchyDto(SecurityId, null, [new(1, "market", "Market", 3)], asOf.AddDays(1), "operator"));
        (await sut.GetGoldenCopyPriceAsOfAsync(SecurityId, null, asOf)).Should().BeNull();
    }

    [Fact]
    public async Task ReceiptReplay_UsesExactRetainedResult_AndMissingReceiptDoesNotRecalculate()
    {
        var (sut, store, query) = BuildSut();
        var receiptId = Guid.NewGuid();
        var date = DateTimeOffset.UtcNow;
        var retained = new SecurityPriceGoldenCopyDto(SecurityId, 98m, SecurityPriceKind.MarketGoldenCopy,
            "source", date, false, 0, [], SecurityPriceUnit.PercentOfPar, date, date, date,
            receiptId, new(SecurityId, "account-a", [new(1, "source", "Source", 3)], date, "operator"));
        store.GetPriceSelectionAsync(SecurityId, "account-a", receiptId, Arg.Any<CancellationToken>()).Returns(retained);
        (await sut.GetGoldenCopySelectionAsync(SecurityId, "account-a", receiptId)).Should().BeSameAs(retained);
        (await sut.GetGoldenCopySelectionAsync(SecurityId, "account-b", receiptId)).Should().BeNull();
        (await sut.GetGoldenCopySelectionAsync(SecurityId, "account-a", Guid.NewGuid())).Should().BeNull();
        await query.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().GetRawPricesAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(),
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>());
    }

    private static SecurityDetailDto BuildSecurity(string assetClass)
        => new(
            SecurityId, assetClass, SecurityStatusDto.Active, $"Test {assetClass}", "USD",
            System.Text.Json.JsonSerializer.SerializeToElement(new { currency = "USD" }),
            System.Text.Json.JsonSerializer.SerializeToElement(new { }),
            Array.Empty<SecurityIdentifierDto>(),
            Array.Empty<SecurityAliasDto>(),
            Version: 1,
            DateTimeOffset.UtcNow.AddDays(-30),
            null);
}
