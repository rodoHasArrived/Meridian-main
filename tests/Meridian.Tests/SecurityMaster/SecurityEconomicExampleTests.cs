using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Curves;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit.Abstractions;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityEconomicExampleTests(SecurityMasterDatabaseFixture fixture, ITestOutputHelper output)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private static readonly DateTimeOffset Issue = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string ExtendedMaturity = "2028-01-01";

    [SecurityMasterDatabaseFact]
    public Task FixedRateCertificateOfDeposit() => CheckExtensionAsync(SecurityAssetClassNames.CertificateOfDeposit);

    [SecurityMasterDatabaseFact]
    public Task FloatingRateBond() => CheckExtensionAsync(SecurityAssetClassNames.Bond);

    [SecurityMasterDatabaseFact]
    public Task DirectLoan() => CheckExtensionAsync(SecurityAssetClassNames.DirectLoan);

    [SecurityMasterDatabaseFact]
    public Task TwoLegSwap() => CheckExtensionAsync(SecurityAssetClassNames.Swap);

    private async Task CheckExtensionAsync(string assetClass)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        void Stage(string name) => output.WriteLine($"{assetClass} +{timer.ElapsedMilliseconds} ms entering {name}");

        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "security-master", "economic-examples.json");
        using var corpus = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var example = corpus.RootElement.GetProperty(assetClass);
        var terms = example.GetProperty("terms");
        var maturity = assetClass == SecurityAssetClassNames.Swap ? "maturityDate" : "maturity";
        var id = Guid.NewGuid();
        var events = new PostgresSecurityMasterEventStore(fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(fixture.Options);
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        var revisions = new InMemorySecurityMasterRevisionStore();
        using var service = new SecurityMasterService(events, snapshots, store, rebuilder, fixture.Options,
            NullLogger<SecurityMasterService>.Instance, revisionStore: revisions);

        Stage("create");
        var created = await service.CreateAsync(new CreateSecurityRequest(id, assetClass,
            JsonSerializer.SerializeToElement(new { displayName = $"Synthetic {assetClass}", currency = "USD", countryOfRisk = "US" }),
            terms, [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, id.ToString("N"), true, Issue)],
            Issue, "test", "maker", null, "Synthetic example"));
        created.Version.Should().Be(1);
        created.AssetClass.Should().Be(assetClass);

        Stage("canonical serialization");
        var canonical = created.AssetSpecificTerms;
        canonical.GetProperty(SecurityTermsEnvelope.FormatKey).GetString().Should().Be(SecurityTermsFormats.Flat);
        canonical.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32()
            .Should().Be(example.GetProperty("expectedStamp").GetInt32());
        AssertSuppliedTerms(terms, canonical);

        var reader = new RegistryProjectionReadService(fixture.Options, store);
        Stage("storage");
        var stored = await store.GetProjectionAsync(id);
        JsonElement.DeepEquals(stored!.AssetSpecificTerms, canonical).Should().BeTrue();
        var original = await reader.GetAsync(assetClass, id);
        original!.Columns["maturity_date"].GetString().Should().Be(terms.GetProperty(maturity).GetString());

        Stage("governed edit");
        await ExtendAsync(created, $"assetSpecificTerms.{maturity}", revisions, store, service);
        var amended = await reader.GetAsync(assetClass, id);
        amended!.Columns["maturity_date"].GetString().Should().Be(ExtendedMaturity);

        Stage("recorded time");
        var history = await events.LoadAsync(id);
        history.Should().HaveCount(2);
        var query = new SecurityMasterQueryService(events, store, rebuilder);
        var before = await query.GetRecordedByIdAsOfAsync(id, history[0].EventTimestamp);
        var after = await query.GetRecordedByIdAsOfAsync(id, history[1].EventTimestamp);
        before!.Version.Should().Be(1);
        after!.Version.Should().Be(2);
        JsonElement.DeepEquals(before.AssetSpecificTerms, canonical).Should().BeTrue();
        var extended = JsonNode.Parse(canonical.GetRawText())!;
        extended[maturity] = ExtendedMaturity;
        JsonElement.DeepEquals(after.AssetSpecificTerms, JsonSerializer.SerializeToElement(extended)).Should().BeTrue();

        Stage("calculation");
        var result = await CalculateAsync(after);
        if (assetClass == SecurityAssetClassNames.DirectLoan)
        {
            result.IsNormalizedPer100.Should().BeTrue();
            result.BlockedReason.Should().Contain("normalized per 100");
        }
        else
        {
            result.BlockedReason.Should().BeNull();
        }
        result.Schedule.Should().NotBeEmpty();
        result.Schedule[0].InterestAmount.Should().Be(example.GetProperty("firstInterest").GetDecimal());
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(example.GetProperty("totalPrincipal").GetDecimal());
        result.Schedule[^1].PeriodDate.Should().Be(Issue.AddYears(2));

        Stage("refusal");
        var unsupported = JsonNode.Parse(after.AssetSpecificTerms.GetRawText())!.AsObject();
        if (assetClass == SecurityAssetClassNames.Swap)
            unsupported["legs"]![1]!["currency"] = "EUR";
        else if (assetClass != SecurityAssetClassNames.Bond)
            unsupported.Remove("rateUnit").Should().BeTrue();

        var refused = await CalculateAsync(after with { AssetSpecificTerms = JsonSerializer.SerializeToElement(unsupported) },
            provideCurve: assetClass != SecurityAssetClassNames.Bond);
        refused.Schedule.Should().BeEmpty();
        if (assetClass == SecurityAssetClassNames.Swap)
        {
            refused.Blocker!.Code.Should().Be(SecurityLegCurrencySupport.MixedCurrencyLegs);
            // The two legs now agree with one another, but neither is denominated in USD.
            unsupported["legs"]![0]!["currency"] = "EUR";
            var mismatch = await CalculateAsync(after with { AssetSpecificTerms = JsonSerializer.SerializeToElement(unsupported) });
            mismatch.Blocker!.Code.Should().Be(SecurityLegCurrencySupport.MixedCurrencyLegs);
            mismatch.BlockedReason.Should().Contain("USD").And.Contain("EUR");
            mismatch.Schedule.Should().BeEmpty();
            mismatch.LegSchedules.Should().BeNullOrEmpty();
        }
        else
            refused.BlockedReason.Should().Contain(assetClass == SecurityAssetClassNames.Bond ? "index fixing" : "no declared unit");
        output.WriteLine($"{assetClass} completed in {timer.ElapsedMilliseconds} ms");
    }

    // The generated writer may supply additional defaults, including on each leg.
    private static void AssertSuppliedTerms(JsonElement input, JsonElement canonical)
    {
        if (input.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in input.EnumerateObject())
                AssertSuppliedTerms(field.Value, canonical.GetProperty(field.Name));
        }
        else if (input.ValueKind == JsonValueKind.Array)
        {
            canonical.GetArrayLength().Should().Be(input.GetArrayLength());
            for (var i = 0; i < input.GetArrayLength(); i++)
                AssertSuppliedTerms(input[i], canonical[i]);
        }
        else
        {
            JsonElement.DeepEquals(input, canonical).Should().BeTrue("the writer should retain {0}, got {1}", input, canonical);
        }
    }

    private static async Task ExtendAsync(SecurityDetailDto created, string field, InMemorySecurityMasterRevisionStore revisions,
        ISecurityMasterStore store, IGovernedPublicationAmender service)
    {
        var id = created.SecurityId;
        var snapshot = SecurityAssetTermsFieldSnapshot.Capture(created.AssetClass, created.AssetSpecificTerms, field);
        snapshot.Should().NotBeNull();
        var draft = await revisions.CreateDraftAsync(id, "maker", field, Issue, "Extend maturity by one year",
            fundProfileId: null, fieldValue: new SecurityMasterRevisionFieldValue(ExtendedMaturity),
            fieldBase: new SecurityMasterRevisionFieldBase(created.Version, snapshot!));
        await revisions.TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft,
            SecurityMasterRevisionStateDto.Submitted, "maker");
        await revisions.TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Submitted,
            SecurityMasterRevisionStateDto.Approved, "reviewer");
        var handler = new ApprovedFieldEditCanonicalMergeHandler(revisions,
            NullLogger<ApprovedFieldEditCanonicalMergeHandler>.Instance, store, service);
        await handler.HandleAsync(new SecurityMasterRevisionPublishedEvent(id, draft.RevisionId, 1, Issue, [field],
            new(null, false, SecurityMasterImpactSeverity.None, "Synthetic", "", "", "", "", 0, 0, 0, 0, 0, []),
            [], "reviewer", null));
    }

    private static async Task<StructuredCashFlowProjectionDto> CalculateAsync(SecurityDetailDto security, bool provideCurve = true)
    {
        var asOf = Issue.AddDays(-1);
        var sources = Substitute.For<ISecurityMasterCashFlowStore>();
        sources.GetSourceAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowSourceDto(security.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, asOf, false, null, null));
        var query = Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
        query.GetByIdAsync(security.SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        var curves = new InMemorySecurityForwardCurveProvider();
        if (provideCurve)
            curves.Publish(new SecurityForwardCurve("SOFR", DateOnly.FromDateTime(asOf.UtcDateTime),
                [new(new(2026, 1, 1), 0.03m), new(new(2028, 1, 1), 0.03m)]));
        var calculator = new SecurityMasterCashFlowService(sources, [], query,
            NullLogger<SecurityMasterCashFlowService>.Instance, forwardCurves: curves);
        return (await calculator.GetProjectionAsOfAsync(security.SecurityId, StructuredCashFlowScenario.Base, asOf))!;
    }
}
