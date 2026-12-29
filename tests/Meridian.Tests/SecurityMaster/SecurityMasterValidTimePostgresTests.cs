using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// ADR-034 / review E1: a back-dated correction used to become the whole-life value. Terms are now
/// readable as valid at a date and as known at a recording time.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterValidTimePostgresTests : IClassFixture<SecurityMasterDatabaseFixture>
{
    private readonly SecurityMasterDatabaseFixture _fixture;

    public SecurityMasterValidTimePostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SecurityMasterDatabaseFact]
    public async Task BackDatedCorrection_AppliesFromItsValidFrom_AndIsInvisibleBeforeItWasRecorded()
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var service = new SecurityMasterService(eventStore, snapshotStore, store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore), _fixture.Options, NullLogger<SecurityMasterService>.Instance);
        var securityId = Guid.NewGuid();
        var ticker = $"VT{securityId.ToString("N")[..6].ToUpperInvariant()}";
        var created = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var correctedFrom = new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await service.CreateAsync(new CreateSecurityRequest(
            securityId, "Equity", Common("US"), JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, created)],
            created, "test", "feed", null, "create"));
        var beforeCorrection = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        await service.AmendTermsAsync(new AmendSecurityTermsRequest(
            securityId, 1, Common("GB"), null, [], [], correctedFrom, "test", "ops", null, "Back-dated country correction"));

        var query = new SecurityMasterValidTimeQuery(eventStore);
        var at2021 = await query.GetAsync(securityId, new DateTimeOffset(2021, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var at2024 = await query.GetAsync(securityId, new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var at2024KnownBefore = await query.GetAsync(securityId, new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero), beforeCorrection);

        Country(at2021!).Should().Be("US", "the correction applies only from its valid-from");
        Country(at2024!).Should().Be("GB");
        at2024!.AssertedValidFrom.Should().Be(correctedFrom);
        Country(at2024KnownBefore!).Should().Be("US", "as known before the correction was recorded");
    }

    [SecurityMasterDatabaseFact]
    public async Task QuotedSinkingBond_ReplaysEarlierCloseAfterScheduledPrincipalCorrection()
    {
        var events = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        using var writer = new SecurityMasterService(events, snapshots, store, rebuilder, _fixture.Options, NullLogger<SecurityMasterService>.Instance);
        var query = new SecurityMasterQueryService(events, store, rebuilder);
        var pricing = new SecurityMasterPricingService(new PostgresSecurityMasterPricingStore(_fixture.Options),
            query, NullLogger<SecurityMasterPricingService>.Instance);
        var valuation = new SecurityValuationService(query, [new QuotedPriceValuationModel(pricing)],
            NullLogger<SecurityValuationService>.Instance, new SecurityMasterValidTimeQuery(events));

        var id = Guid.NewGuid();
        var issue = ValuationTestSecurities.AsOf;
        var closeDate = issue.AddMonths(2);
        var revisedFrom = issue.AddMonths(1);
        const string account = "synthetic-close";
        await writer.CreateAsync(new CreateSecurityRequest(id, "Bond", Common("US"), SinkingTerms(10_000m),
            [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, $"SINK-{id:N}", true, issue)],
            issue, "test", "steward", null, "create sinking bond"));
        await pricing.UpsertPricingHierarchyAsync(new(id, account, [new(1, "desk", "Synthetic desk", 2)], closeDate, "steward"));
        await pricing.RecordRawPriceAsync(new(id, "desk", 98m, closeDate, "steward", SecurityPriceUnit.PercentOfPar));
        await writer.AmendTermsAsync(new(id, 1, null, SinkingTerms(20_000m), [], [], revisedFrom,
            "test", "steward", null, "revised principal instalment"));
        var announced = (await events.LoadAsync(id)).Single(e => e.StreamVersion == 2);
        var request = new SecurityValuationRequest(id, closeDate, announced.EventTimestamp, account, 100_000m,
            Model: SecurityValuationModelKind.QuotedPrice);
        var before = await valuation.ValueAsync(request);
        before!.Blockers.Should().BeEmpty();
        before.MarketValue.Should().Be(78_400m, "98 per 100 of the 80,000 remaining after the February instalment");
        var originalReceipt = before.Inputs.Single(input => input.Kind == "PriceSelectionReceipt").Id!.Value;

        await writer.AmendTermsAsync(new(id, 2, null, SinkingTerms(25_000m), [], [], revisedFrom,
            "test", "steward", null, "correct February instalment"));
        var corrected = (await events.LoadAsync(id)).Single(e => e.StreamVersion == 3);
        var after = await valuation.ValueAsync(request with { KnownAt = corrected.EventTimestamp });
        after!.Blockers.Should().BeEmpty();
        after.MarketValue.Should().Be(73_500m, "98 per 100 of the corrected 75,000 remaining");
        after.Inputs.Should().ContainSingle(input => input.Kind == "SecurityTerms" && input.Version == 3
            && input.RecordedAt == corrected.EventTimestamp && input.AsOf == revisedFrom);

        var replay = await valuation.ValueAsync(request);
        replay!.MarketValue.Should().Be(78_400m);
        replay.Inputs.Should().ContainSingle(input => input.Kind == "SecurityTerms" && input.Version == 2
            && input.RecordedAt == announced.EventTimestamp && input.AsOf == revisedFrom);
        var receipt = await pricing.GetGoldenCopySelectionAsync(id, account, originalReceipt);
        receipt!.GoldenCopyPrice.Should().Be(98m);
        receipt.KnowledgeAsOf.Should().Be(announced.EventTimestamp);
        receipt.Unit.Should().Be(SecurityPriceUnit.PercentOfPar);
    }

    private static JsonElement SinkingTerms(decimal instalment) => JsonSerializer.SerializeToElement(new
    {
        issueDate = "2026-01-01",
        maturity = "2028-01-01",
        issuerName = "Valid Time Co",
        subclass = "SinkingFund",
        par = 100_000m,
        couponRate = 5m,
        paymentFrequency = "Annual",
        dayCount = "30/360",
        assetClassTermsVersion = 2,
        scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent" },
        principalSchedule = new[] { new { paymentDate = "2026-02-01", amount = instalment } }
    });

    private static string? Country(SecurityTermsAsOf terms)
        => SecurityTermReader.ReadString(terms.Definition.CommonTerms, "countryOfRisk") ?? terms.Definition.RiskCountry;

    private static JsonElement Common(string countryOfRisk)
        => JsonSerializer.SerializeToElement(new
        {
            displayName = "Valid Time Co",
            currency = "USD",
            countryOfRisk,
            issuerName = "Valid Time Co",
            exchange = "XNAS",
            lotSize = 1,
            tickSize = 0.01m
        });
}
