using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class DailyValuationPositionServiceTests
{
    private static readonly Guid SecurityId = Guid.Parse("84f0e04b-354b-4448-a7d7-ef88025280ae");
    private static readonly Guid BookId = Guid.Parse("58a459dc-1eb8-4116-bf40-bf8e3846835d");
    private static readonly Guid PeriodId = Guid.Parse("092fbb21-e03f-4f9a-9cb1-dcbd10d3ee53");
    private static readonly DateTimeOffset ValuationAsOf = DateTimeOffset.Parse("2026-07-15T23:00:00Z");
    private static readonly JsonElement EmptyTerms = JsonDocument.Parse("{}").RootElement.Clone();

    [Fact]
    public async Task ResolveConfiguredAsync_FreshOwnedSnapshot_ResolvesSecurityAndEvidence()
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        store.GetSnapshotHistoryAsync(
                "run-a",
                "account-a",
                Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(),
                ValuationAsOf,
                Arg.Any<CancellationToken>())
            .Returns(_ => History(Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15))));
        var service = CreateService(store);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] },
            ValuationAsOf);

        result.IsReady.Should().BeTrue();
        result.Positions.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new MarkToMarketPosition("AAPL", 10m, 150m, "account-a", "Equity", SecurityId));
        result.EvidenceLinks.Should().ContainSingle(link =>
            link.Route!.Contains("run-a/account-a", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolveConfiguredAsync_NoteSnapshot_PreservesFaceAndRawAverageEntryQuote()
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var snapshot = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with
        {
            Positions = [new PositionRecord("AAPL", 1000m, 98m, 0m, 0m)]
        };
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
            Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(snapshot));
        var service = CreateService(store, assetClass: "StructuredNote");

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);

        result.IsReady.Should().BeTrue();
        var position = result.Positions.Should().ContainSingle().Which;
        position.Quantity.Should().Be(1000m);
        position.CostPrice.Should().Be(98m, "retained CostBasis is an average entry quote, not a total");
        var projection = DailyPortfolioPricingProjector.Project(new DailyPortfolioPricingInput(
            new DailyPortfolioPricingPolicy("fund-a", "note-fvtpl", "Note close", "retained-close",
                "controller", ValuationAsOf.AddDays(-1)), "2026-07", ValuationAsOf, "USD",
            [new DailyPortfolioPriceMark(position.Symbol, position.Quantity, position.CostPrice, 101m,
                "retained-close", "evidence://note/close", FinancialAccountId: position.FinancialAccountId,
                InstrumentType: position.InstrumentType, SecurityId: position.SecurityId,
                PriceObservedOn: DateOnly.FromDateTime(ValuationAsOf.UtcDateTime))], "entity-a"));
        projection.TotalCostBasis.Should().Be(980m);
        projection.TotalMarketValue.Should().Be(1010m);
        var draft = DailyPortfolioPricingDraftBuilder.BuildDrafts(projection).Should().ContainSingle().Which;
        draft.Metadata.Tags!["accounting.template"].Should().Be(StructuredNoteAccountingTemplate.TemplateId);
        draft.TotalDebits.Should().Be(30m);
    }

    [Theory]
    [InlineData("{\"contractSize\":1}", 1)]
    [InlineData("{\"contractSize\":1000}", 1000)]
    [InlineData("{}", null)]
    public async Task ResolveConfiguredAsync_CommoditySize_ComesFromTheSecurityMaster(string terms, int? expected)
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
            Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15))));
        var service = CreateService(store, assetClass: "Commodity", terms: JsonDocument.Parse(terms).RootElement.Clone());

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);

        result.Positions.Should().ContainSingle().Which.ContractMultiplier.Should().Be(expected);
    }

    [Theory]
    [InlineData(-3, "stale")]
    [InlineData(1, "at or before")]
    public async Task ResolveConfiguredAsync_StaleOrFutureSnapshot_FailsClosed(
        int offsetDays,
        string expectedBlocker)
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        store.GetSnapshotHistoryAsync(
                "run-a",
                "account-a",
                Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(),
                ValuationAsOf,
                Arg.Any<CancellationToken>())
            .Returns(_ => History(Snapshot("run-a", "account-a", ValuationAsOf.AddDays(offsetDays))));
        var service = CreateService(store);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with
            {
                PositionSnapshotScopes = [new("run-a", "account-a")],
                MaximumPositionAgeDays = 1
            },
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle(message =>
            message.Contains(expectedBlocker, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ResolveConfiguredAsync_NewerPostCutoffSnapshot_DoesNotHideValidAsOfHistory()
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var validAsOf = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15));
        var afterCutoff = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(5)) with
        {
            Positions = [new PositionRecord("AAPL", 99m, 999m, 0m, 0m)]
        };
        store.GetSnapshotHistoryAsync(
                "run-a",
                "account-a",
                Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(),
                ValuationAsOf,
                Arg.Any<CancellationToken>())
            .Returns(_ => History(validAsOf, afterCutoff));
        var service = CreateService(store);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] },
            ValuationAsOf);

        result.IsReady.Should().BeTrue();
        result.Positions.Should().ContainSingle().Which.Quantity.Should().Be(10m);
        result.EvidenceLinks.Should().ContainSingle().Which.CapturedAtUtc.Should().Be(validAsOf.AsOf);
    }

    [Fact]
    public async Task ResolveConfiguredAsync_CompleteFlatSnapshot_IsReadyWithoutPositions()
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var flat = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with { Positions = [] };
        store.GetSnapshotHistoryAsync(
                "run-a",
                "account-a",
                Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(),
                ValuationAsOf,
                Arg.Any<CancellationToken>())
            .Returns(_ => History(flat));
        var service = CreateService(store);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] },
            ValuationAsOf);

        result.IsReady.Should().BeTrue();
        result.Positions.Should().BeEmpty();
        result.Blockers.Should().BeEmpty();
        result.EvidenceLinks.Should().ContainSingle();
    }

    [Fact]
    public async Task ResolveConfiguredAsync_SnapshotStoreReturnsDifferentOwner_FailsClosed()
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        store.GetSnapshotHistoryAsync(
                "run-a",
                "account-a",
                Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(),
                ValuationAsOf,
                Arg.Any<CancellationToken>())
            .Returns(_ => History(Snapshot("run-a", "account-a", ValuationAsOf) with { TenantId = "tenant-other" }));
        var service = CreateService(store);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] },
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle(message => message.Contains("immutable tenant/company/fund/book/entity", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolveConfiguredAsync_ScheduleMissingSnapshotOwner_FailsClosedBeforeLookup()
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var service = CreateService(store);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with
            {
                EntityId = null,
                PositionSnapshotScopes = [new("run-a", "account-a")]
            },
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle(message => message.Contains("tenant, company, fund profile, ledger book, and entity", StringComparison.Ordinal));
        store.DidNotReceiveWithAnyArgs().GetSnapshotHistoryAsync(
            default!,
            default!,
            default!,
            default,
            default,
            default);
    }

    [Fact]
    public async Task ResolveConfiguredAsync_StaticOverrideHashMismatch_FailsClosed()
    {
        var positions = new[] { new MarkToMarketPosition("AAPL", 10m, 150m, "account-a") };
        var service = CreateService();

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with
            {
                Positions = positions,
                UseStaticPositionOverride = true,
                StaticPositionsAsOfUtc = ValuationAsOf,
                StaticPositionHash = "tampered"
            },
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle(message => message.Contains("hash does not match", StringComparison.Ordinal));
        DailyValuationPositionService.ComputeStaticPositionHash(positions)
            .Should().Be(DailyValuationPositionService.ComputeStaticPositionHash(positions.Reverse().ToArray()));
    }

    [Fact]
    public async Task ResolveConfiguredAsync_StaticOverrideWithZeroQuantity_FailsClosed()
    {
        var positions = new[] { new MarkToMarketPosition("AAPL", 0m, 0m, "account-a") };

        var result = await CreateService().ResolveConfiguredAsync(
            WorkItem() with
            {
                Positions = positions,
                UseStaticPositionOverride = true,
                StaticPositionsAsOfUtc = ValuationAsOf,
                StaticPositionHash = DailyValuationPositionService.ComputeStaticPositionHash(positions)
            },
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Positions.Should().BeEmpty();
        result.Blockers.Should().ContainSingle(message => message.Contains("'AAPL' with a quantity of zero", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "USD", "Inactive")]
    [InlineData(true, "EUR", "not valuation base currency")]
    public async Task ResolveAdHocAsync_InactiveOrWrongCurrencySecurity_FailsClosed(
        bool isActive,
        string securityCurrency,
        string expectedBlocker)
    {
        var service = CreateService(
            securityStatus: isActive ? SecurityStatusDto.Active : SecurityStatusDto.Inactive,
            securityCurrency: securityCurrency);

        var result = await service.ResolveAdHocAsync(
            [new MarkToMarketPosition("AAPL", 10m, 150m, "account-a")],
            "USD",
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle(message =>
            message.Contains(expectedBlocker, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ResolveAdHocAsync_DuplicateSecurityAccountScope_FailsClosed()
    {
        var service = CreateService();

        var result = await service.ResolveAdHocAsync(
            [
                new MarkToMarketPosition("AAPL", 10m, 150m, "account-a"),
                new MarkToMarketPosition("AAPL", 5m, 151m, "account-a")
            ],
            "USD",
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle(message => message.Contains("duplicate security/account", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolveAdHocAsync_MissingHistoricalSecurityState_DoesNotFallBackToCurrentRecord()
    {
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.GetDefinition("AAPL").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "AAPL",
            DisplayName = "Apple Inc.",
            SecurityId = SecurityId,
            AssetClass = "Equity",
            Exchange = "NASDAQ",
            Currency = "USD",
            Aliases = ["AAPL"]
        });
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetRecordedByIdAsOfAsync(SecurityId, ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns((SecurityDetailDto?)null);
        securityMaster.GetByIdAsOfAsync(SecurityId, ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Active, "USD"));
        securityMaster.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Active, "USD"));
        var service = new DailyValuationPositionService(null, registry, securityMaster);

        var result = await service.ResolveAdHocAsync(
            [new MarkToMarketPosition("AAPL", 10m, 150m, "account-a")],
            "USD",
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle(message => message.Contains("no authoritative as-of record", StringComparison.OrdinalIgnoreCase));
        await securityMaster.DidNotReceive().GetByIdAsync(SecurityId, Arg.Any<CancellationToken>());
        await securityMaster.DidNotReceive().GetByIdAsOfAsync(SecurityId, ValuationAsOf, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAdHocAsync_PostCutoffSecurityAlias_CannotAuthorizeValuation()
    {
        const string postCutoffAlias = "POSTCUT";
        var historical = HistoricalProjection(SecurityId);
        var current = historical with
        {
            Version = 2,
            Aliases =
            [
                new SecurityAliasDto(
                    Guid.NewGuid(),
                    SecurityId,
                    "Ticker",
                    postCutoffAlias,
                    Provider: null,
                    SecurityAliasScope.Operations,
                    Reason: "Added after valuation cutoff",
                    CreatedBy: "test",
                    CreatedAt: ValuationAsOf.AddMinutes(1),
                    ValidFrom: ValuationAsOf.AddMinutes(1),
                    ValidTo: null,
                    IsEnabled: true)
            ]
        };
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new SecurityMasterEventEnvelope(
                GlobalSequence: 1,
                SecurityId,
                StreamVersion: 1,
                EventType: "SecCreated",
                EventTimestamp: ValuationAsOf.AddDays(-1),
                Actor: "test",
                CorrelationId: null,
                CausationId: null,
                Payload: JsonSerializer.SerializeToElement(
                    historical,
                    Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                Metadata: JsonSerializer.SerializeToElement(new { }))
        });
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetProjectionAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(current);
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var securityMaster = new Meridian.Application.SecurityMaster.SecurityMasterQueryService(
            eventStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore));
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.GetDefinition(postCutoffAlias).Returns(new CanonicalSymbolDefinition
        {
            Canonical = postCutoffAlias,
            DisplayName = "Post-cutoff alias",
            SecurityId = SecurityId,
            AssetClass = "Equity",
            Exchange = "NASDAQ",
            Currency = "USD",
            Aliases = [postCutoffAlias]
        });
        var service = new DailyValuationPositionService(null, registry, securityMaster);

        var result = await service.ResolveAdHocAsync(
            [new MarkToMarketPosition(postCutoffAlias, 10m, 150m, "account-a")],
            "USD",
            ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Positions.Should().BeEmpty();
        result.Blockers.Should().ContainSingle(message =>
            message.Contains("does not match authoritative Security Master record", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveConfiguredAsync_RetiredSecurityRequiresTheHeldIdentity(bool retainedId)
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var snapshot = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with
        {
            Positions = [new PositionRecord("AAPL", 10m, 150m, 0m, 0m) { SecurityId = retainedId ? SecurityId : null }]
        };
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(snapshot));
        var service = CreateService(store, SecurityStatusDto.Inactive);
        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);

        result.IsReady.Should().Be(retainedId);
        if (retainedId)
            result.Positions.Should().ContainSingle().Which.SecurityId.Should().Be(SecurityId);
        else
            result.Blockers.Should().ContainSingle(message => message.Contains("Inactive"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task RetiredHoldingWithoutRegistryMappingRequiresExclusiveDatedClaim(int count, bool ready)
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var snapshot = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with
        {
            Positions = [new PositionRecord("AAPL", 10m, 150m, 0m, 0m) { SecurityId = SecurityId }]
        };
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(snapshot));
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetRecordedByIdAsOfAsync(SecurityId, ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Inactive, "USD"));
        var owners = new SecurityIdentityClaim[] { new(SecurityId, false), new(Guid.NewGuid(), true) };
        master.FindTickerOwnersAsync("AAPL", ValuationAsOf, ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(owners.Take(count).ToArray());
        var service = new DailyValuationPositionService(store, registry, master);
        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);
        result.IsReady.Should().Be(ready);
        if (ready)
            result.Positions.Should().ContainSingle().Which.SecurityId.Should().Be(SecurityId);
    }

    [Theory]
    [InlineData("USD", "Equity", true)]
    [InlineData("EUR", "Equity", false)]
    [InlineData("USD", "Future", false)]
    public async Task ResolveConfiguredAsync_MergeUsesVerifiedPricingTickerButPreservesHeldId(
        string currency, string assetClass, bool permitted)
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var snapshot = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with
        {
            Positions = [new PositionRecord("AAPL", 10m, 150m, 0m, 0m) { SecurityId = SecurityId }]
        };
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(snapshot));
        var survivor = Guid.NewGuid();
        var redirects = new InMemorySecurityMasterRedirectStore();
        await redirects.AddAsync(new(SecurityId, survivor, ValuationAsOf.AddMinutes(-5), "operator", "duplicate"));
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.GetDefinition("NEXT").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "NEXT",
            DisplayName = "Survivor",
            SecurityId = survivor,
            AssetClass = assetClass,
            Currency = currency,
            Exchange = "NASDAQ",
            Aliases = []
        });
        var securityMaster = Substitute.For<ISecurityMasterQueryService, ISecurityMasterRedirectReader>();
        ((ISecurityMasterRedirectReader)securityMaster).GetAsync(SecurityId, Arg.Any<CancellationToken>())
            .Returns(await redirects.GetAsync(SecurityId));
        securityMaster.GetRecordedByIdAsOfAsync(SecurityId, ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Inactive, "USD"));
        securityMaster.GetRecordedByIdAsOfAsync(survivor, ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Active, currency, assetClass) with
            {
                SecurityId = survivor,
                Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "NEXT", true, ValuationAsOf.AddMonths(-1))]
            });
        var service = new DailyValuationPositionService(store, registry, securityMaster);
        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);
        result.IsReady.Should().Be(permitted);
        if (permitted)
        {
            var priced = result.Positions.Should().ContainSingle().Subject;
            priced.Symbol.Should().Be("NEXT");
            priced.SecurityId.Should().Be(SecurityId);
        }
        else
            result.Positions.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveConfiguredAsync_RenamedSinceTheSnapshot_PricesTheHoldingByItsCurrentTicker()
    {
        // Captured as FB; renamed FB -> META the day before valuation. The snapshot carries the
        // SecurityId, so valuation asks the provider for the ticker in force on the valuation date.
        var renamedAt = ValuationAsOf.AddDays(-1);
        var store = Substitute.For<IPositionSnapshotStore>();
        var snapshot = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with
        {
            Positions = [new PositionRecord("FB", 10m, 150m, 0m, 0m) { SecurityId = SecurityId }]
        };
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(snapshot));
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.GetDefinition("META").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "META",
            DisplayName = "Meta Platforms",
            SecurityId = SecurityId,
            AssetClass = "Equity",
            Exchange = "NASDAQ",
            Currency = "USD",
            Aliases = ["META"]
        });
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetRecordedByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Active, "USD") with
            {
                DisplayName = "Meta Platforms",
                Identifiers =
                [
                    new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "FB", true, ValuationAsOf.AddYears(-1), renamedAt),
                    new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "META", true, renamedAt)
                ]
            });
        var service = new DailyValuationPositionService(store, registry, securityMaster);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);

        result.Blockers.Should().BeEmpty();
        var position = result.Positions.Should().ContainSingle().Subject;
        position.Symbol.Should().Be("META");
        position.SecurityId.Should().Be(SecurityId);

        var quotes = Substitute.For<IMarkPriceSource>();
        quotes.GetMarkPriceAsync("META", DateOnly.FromDateTime(ValuationAsOf.UtcDateTime), Arg.Any<CancellationToken>())
            .Returns(new MarkPriceQuote(160m, "official-close", "price://meta/2026-07-15",
                PriceAsOf: DateOnly.FromDateTime(ValuationAsOf.UtcDateTime)));
        var carrying = Substitute.For<IMarkToMarketCarryingValueSource>();
        carrying.GetCarryingValuesAsync(Arg.Any<MarkToMarketCarryingValueRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<MarkToMarketCarryingValueRequest>().Positions.ToDictionary(
                MarkToMarketCarryingValueKey.FromPosition,
                _ => new MarkToMarketCarryingValue(1_500m, "durable-ledger-trial-balance", ValuationAsOf, "ledger://test")));
        var policy = new DailyPortfolioPricingPolicy("fund-a", "policy-a", "Daily close", "market-close",
            "controller", ValuationAsOf.AddDays(-1));

        var marked = await new DailyMarkToMarketService(quotes, carrying).PrepareAsync(new DailyMarkToMarketRequest(
            policy, "2026-07", ValuationAsOf, "USD", result.Positions, "preparer", "Daily close",
            LedgerBookId: BookId, EntityId: "entity-a"));

        var line = marked.Projection!.Lines.Should().ContainSingle().Subject;
        line.MarkAdjustment.Should().Be(100m, "10 shares marked at 160 against a 1,500 carrying value");
        await quotes.DidNotReceive().GetMarkPriceAsync("FB", Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveConfiguredAsync_SecurityWithNoTickerInForce_FailsClosed()
    {
        var store = Substitute.For<IPositionSnapshotStore>();
        var snapshot = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with
        {
            Positions = [new PositionRecord("FB", 10m, 150m, 0m, 0m) { SecurityId = SecurityId }]
        };
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(snapshot));
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetRecordedByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Active, "USD") with
            {
                Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "FB", true, ValuationAsOf.AddYears(-1), ValuationAsOf.AddDays(-1))]
            });
        var service = new DailyValuationPositionService(store, Substitute.For<ICanonicalSymbolRegistry>(), securityMaster);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);

        result.IsReady.Should().BeFalse();
        result.Blockers.Should().ContainSingle().Which.Should().Contain("no ticker in force");
    }

    [Fact]
    public async Task ResolveConfiguredAsync_SecurityWithoutAnyTicker_KeepsItsCapturedCanonicalSymbol()
    {
        // An ISIN-only security never has a ticker; its SecurityId must not block valuation.
        const string isin = "US0378331005";
        var store = Substitute.For<IPositionSnapshotStore>();
        var snapshot = Snapshot("run-a", "account-a", ValuationAsOf.AddMinutes(-15)) with
        {
            Positions = [new PositionRecord(isin, 10m, 150m, 0m, 0m) { SecurityId = SecurityId }]
        };
        store.GetSnapshotHistoryAsync("run-a", "account-a", Arg.Any<PositionSnapshotOwnerScope>(),
                Arg.Any<DateTimeOffset>(), ValuationAsOf, Arg.Any<CancellationToken>())
            .Returns(_ => History(snapshot));
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.GetDefinition(isin).Returns(new CanonicalSymbolDefinition
        {
            Canonical = isin,
            DisplayName = "Apple Inc.",
            SecurityId = SecurityId,
            AssetClass = "Equity",
            Currency = "USD",
            Aliases = [isin]
        });
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetRecordedByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(SecurityDetail(SecurityStatusDto.Active, "USD") with
            {
                Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Isin, isin, true, ValuationAsOf.AddYears(-1))]
            });
        var service = new DailyValuationPositionService(store, registry, securityMaster);

        var result = await service.ResolveConfiguredAsync(
            WorkItem() with { PositionSnapshotScopes = [new("run-a", "account-a")] }, ValuationAsOf);

        result.Blockers.Should().BeEmpty();
        result.Positions.Should().ContainSingle().Which.Symbol.Should().Be(isin);
    }

    private static DailyValuationPositionService CreateService(
        IPositionSnapshotStore? store = null,
        SecurityStatusDto securityStatus = SecurityStatusDto.Active,
        string securityCurrency = "USD",
        string assetClass = "Equity",
        JsonElement? terms = null)
    {
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.GetDefinition("AAPL").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "AAPL",
            DisplayName = "Apple Inc.",
            SecurityId = SecurityId,
            AssetClass = assetClass,
            Exchange = "NASDAQ",
            Currency = securityCurrency,
            Aliases = ["AAPL"]
        });
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        var detail = SecurityDetail(securityStatus, securityCurrency, assetClass) with { AssetSpecificTerms = terms ?? EmptyTerms };
        securityMaster.GetRecordedByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(detail);
        securityMaster.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(detail);
        return new DailyValuationPositionService(store, registry, securityMaster);
    }

    private static AccountSnapshotRecord Snapshot(string runId, string accountId, DateTimeOffset asOf)
        => new(
            runId,
            accountId,
            accountId,
            "Brokerage",
            Cash: 0m,
            MarginBalance: 0m,
            UnrealisedPnl: 0m,
            RealisedPnl: 0m,
            Positions: [new PositionRecord("AAPL", 10m, 150m, 0m, 0m)],
            AsOf: asOf,
            TenantId: "tenant-a",
            CompanyId: "company-a",
            FundProfileId: "fund-a",
            LedgerBookId: BookId,
            EntityId: "entity-a");

    private static async IAsyncEnumerable<AccountSnapshotRecord> History(
        params AccountSnapshotRecord[] snapshots)
    {
        await Task.Yield();
        foreach (var snapshot in snapshots)
        {
            yield return snapshot;
        }
    }

    internal static SecurityDetailDto SecurityDetail(SecurityStatusDto status, string currency, string assetClass = "Equity")
        => new(
            SecurityId,
            assetClass,
            status,
            "Apple Inc.",
            currency,
            EmptyTerms,
            EmptyTerms,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "AAPL", true, ValuationAsOf.AddYears(-1))],
            [],
            Version: 1,
            EffectiveFrom: ValuationAsOf.AddYears(-1),
            EffectiveTo: null);

    private static SecurityProjectionRecord HistoricalProjection(Guid securityId)
        => new(
            securityId,
            AssetClass: "Equity",
            SecurityStatusDto.Active,
            DisplayName: "Historical Security",
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: "HIST",
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                displayName = "Historical Security",
                currency = "USD",
                exchange = "XNYS"
            }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                shareClass = "Common",
                classification = "Common"
            }),
            Provenance: JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "test",
                updatedBy = "codex",
                asOf = ValuationAsOf.AddDays(-1)
            }),
            Version: 1,
            EffectiveFrom: ValuationAsOf.AddYears(-1),
            EffectiveTo: null,
            Identifiers:
            [
                new SecurityIdentifierDto(
                    SecurityIdentifierKind.Ticker,
                    "HIST",
                    IsPrimary: true,
                    ValidFrom: ValuationAsOf.AddYears(-1))
            ],
            Aliases: []);

    internal static DailyValuationScheduleWorkItem WorkItem()
        => new(
            "daily-a",
            "fund-a",
            "USD",
            "preparer-a",
            BookId,
            PeriodId,
            ValuationAsOf,
            [],
            "policy-a",
            "Listed equity close",
            "Provider close",
            "controller-a",
            ValuationAsOf.AddDays(-1),
            "Daily close",
            EntityId: "entity-a",
            TenantId: "tenant-a",
            CompanyId: "company-a");
}
