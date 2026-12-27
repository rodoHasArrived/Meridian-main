using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Canonical instrument identity for declarative provider instances: effective-dated identifier
/// windows, explicit unresolved outcomes, and attribution of every admitted bar to the canonical
/// symbol across an identifier change.
/// </summary>
public sealed class DeclarativeInstrumentIdentityTests : IDisposable
{
    private static readonly DateOnly RenameDate = new(2026, 1, 7);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-declarative-identity", Guid.NewGuid().ToString("N"));

    public DeclarativeInstrumentIdentityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static DeclarativeInstrumentMappingConfig[] RenameWindows =>
    [
        new("META", "FB", null, "2026-01-06"),
        new("META", "META", "2026-01-07", null),
    ];

    [Fact]
    public void Resolve_SplitsARequestAcrossAnIdentifierChange_AndReportsUncoveredSessions()
    {
        var diagnostics = new List<DeclarativeConnectorDiagnostic>();
        var map = DeclarativeInstrumentMap.Create(
        [
            new("META", "FB", new DateOnly(2012, 5, 18), new DateOnly(2026, 1, 6)),
            new("META", "META", RenameDate, null),
        ], DeclarativeUnmappedInstrumentPolicy.PassThrough, diagnostics)!;

        diagnostics.Should().BeEmpty();
        var across = map.Resolve("meta", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
        across.Status.Should().Be("mapped");
        across.Segments.Should().Equal(
            new DeclarativeInstrumentSegment("FB", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 6)),
            new DeclarativeInstrumentSegment("META", RenameDate, new DateOnly(2026, 1, 9)));

        var beforeListing = map.Resolve("META", new DateOnly(2012, 1, 1), new DateOnly(2012, 6, 1));
        beforeListing.Status.Should().Be("partially-mapped");
        beforeListing.Unresolved.Should().Equal(new DeclarativeUnresolvedRange(new DateOnly(2012, 1, 1), new DateOnly(2012, 5, 17)));
        beforeListing.Segments.Should().ContainSingle(s => s.ProviderSymbol == "FB" && s.From == new DateOnly(2012, 5, 18));

        map.Resolve("META", null, new DateOnly(2000, 1, 1)).Status.Should().Be("unresolved",
            "a symbol with windows is authoritative: sessions outside them are never presented under the canonical symbol");
        map.Resolve("AAPL", null, null).Status.Should().Be("pass-through");
    }

    [Theory]
    [InlineData("META", "FB", "2020-01-01", "2022-06-30", "META", "META", "2022-06-01", null, "ambiguous-instrument-mapping")]
    [InlineData("GOOGL", "GOOG", null, null, "GOOG", "GOOG", null, null, "ambiguous-provider-identifier")]
    [InlineData("META", "FB", "2022-06-30", "2020-01-01", "AAPL", "AAPL", null, null, "invalid-window")]
    [InlineData("META", "F/B", null, null, "AAPL", "AAPL", null, null, "invalid-symbol")]
    public void AmbiguousOrInvalidWindows_AreRejectedWithActionableDiagnostics(
        string canonicalA, string providerA, string? fromA, string? toA,
        string canonicalB, string providerB, string? fromB, string? toB, string expectedCode)
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));
        var instance = Instance("acme-us") with
        {
            InstrumentMap = [new(canonicalA, providerA, fromA, toA), new(canonicalB, providerB, fromB, toB)]
        };

        var report = runtime.Discover([instance], Definitions(("acme.json", AcmeDefinition)));

        report.Instances.Should().BeEmpty();
        report.Failures.Should().ContainSingle().Which.Diagnostics.Should().Contain(d => d.Code == expectedCode);
    }

    [Fact]
    public void InvalidPolicyUseOrDate_AreRejected()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));

        var report = runtime.Discover(
        [
            Instance("acme-a") with { UnmappedInstruments = "guess" },
            Instance("acme-b") with { PermittedUses = ["research", "trading"] },
            Instance("acme-c") with { InstrumentMap = [new("META", "FB", "06/09/2022")] },
            Instance("acme-d") with { PermittedUses = ["1"] },
        ], Definitions(("acme.json", AcmeDefinition)));

        report.Instances.Should().BeEmpty();
        report.Failures.SelectMany(f => f.Diagnostics).Select(d => d.Code)
            .Should().BeEquivalentTo(["invalid-policy", "invalid-use", "invalid-date", "invalid-use"]);
    }

    [Fact]
    public async Task RequestAcrossARename_PresentsEachIdentifierForItsSessions_AndAttributesBarsToTheCanonicalSymbol()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path.EndsWith("/FB", StringComparison.Ordinal)
                ? StubHandler.Ok(Page(null,
                    Row("2026-01-05", 100m, 101m, 99m, 100.5m, 1000, ticker: "FB"),
                    Row("2026-01-06", 100.5m, 102m, 100m, 101m, 1100, ticker: "FB"),
                    // The old identifier's feed keeps going after the rename: never admitted under META.
                    Row("2026-01-07", 1m, 1m, 1m, 1m, 1, ticker: "FB")))
                : StubHandler.Ok(Page(null,
                    Row("2026-01-06", 9m, 9m, 9m, 9m, 9, ticker: "META"),
                    Row("2026-01-07", 101m, 103m, 100m, 102m, 1200, ticker: "META"),
                    Row("2026-01-08", 102m, 104m, 101m, 103m, 1300, ticker: "META")));
        });
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var report = runtime.Discover([Instance("acme-us") with { InstrumentMap = RenameWindows }],
            Definitions(("acme.json", AcmeDefinition)));
        using var provider = runtime.Activate(report.Instances.Single(), out _)!;

        var acquisition = await provider.AcquireAsync("META", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 8));

        handler.Requests.Select(r => r.Uri.AbsolutePath).Should().Equal("/v1/prices/FB", "/v1/prices/META");
        handler.Requests.First().Uri.Query.Should().Contain("start=2026-01-05").And.Contain("end=2026-01-06");
        handler.Requests.Last().Uri.Query.Should().Contain("start=2026-01-07").And.Contain("end=2026-01-08");
        acquisition.Bars.Select(b => (b.Symbol, b.SessionDate, b.Close)).Should().Equal(
            ("META", new DateOnly(2026, 1, 5), 100.5m),
            ("META", new DateOnly(2026, 1, 6), 101m),
            ("META", new DateOnly(2026, 1, 7), 102m),
            ("META", new DateOnly(2026, 1, 8), 103m));
        acquisition.Outcome.Should().Be("complete");
        acquisition.ProviderSymbol.Should().Be("FB@2026-01-05..2026-01-06;META@2026-01-07..2026-01-08");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task RenameWindows_SharePageBudgetAndHaveIndependentCursorSequences(int budget)
    {
        var handler = new StubHandler(request => StubHandler.Ok(Page(
            request.RequestUri!.Query.Contains("cursor=", StringComparison.Ordinal) ? null : "second")));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var definition = AcmeDefinition.Replace("\"maxPages\": 5", $"\"maxPages\": {budget}", StringComparison.Ordinal);
        var report = runtime.Discover([Instance("acme-us") with { InstrumentMap = RenameWindows }],
            Definitions(("acme.json", definition)));
        using var provider = runtime.Activate(report.Instances.Single(), out _)!;

        var acquire = () => provider.AcquireAsync("META", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 8));
        if (budget == 3)
        {
            await FluentActions.Awaiting(acquire).Should().ThrowAsync<DeclarativeResponseRejectedException>();
            provider.LastAcquisition!.Rejections.Should().ContainSingle(r => r.Code == "page-limit");
        }
        else
        {
            (await acquire()).Outcome.Should().Be("empty");
        }
        handler.Requests.Should().HaveCount(budget);
    }

    [Fact]
    public async Task RowForTheOtherIdentifier_IsRejectedAsInstrumentMismatch()
    {
        var handler = StubHandler.Json(Page(null,
            Row("2026-01-07", 101m, 103m, 100m, 102m, 1200, ticker: "FB"),
            Row("2026-01-08", 102m, 104m, 101m, 103m, 1300, ticker: "META")));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var report = runtime.Discover([Instance("acme-us") with { InstrumentMap = RenameWindows }],
            Definitions(("acme.json", AcmeDefinition)));
        using var provider = runtime.Activate(report.Instances.Single(), out _)!;

        var acquisition = await provider.AcquireAsync("META", new DateOnly(2026, 1, 7), new DateOnly(2026, 1, 8));

        acquisition.Bars.Should().ContainSingle(b => b.SessionDate == new DateOnly(2026, 1, 8));
        acquisition.Rejections.Should().ContainSingle(r => r.Code == "instrument-mismatch");
    }

    [Fact]
    public async Task UnmappedSymbolUnderRefusePolicy_IsAnExplicitUnresolvedOutcome_RetainedAsEvidence_AndNothingIsRequested()
    {
        var handler = StubHandler.Json(GoodPage);
        var evidence = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = new DeclarativeConnectorRuntime(
            new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = "k" }), _ => handler,
            enableResilience: false, evidence: evidence);
        var report = runtime.Discover(
            [Instance("acme-us") with { InstrumentMap = RenameWindows, UnmappedInstruments = "refuse" }],
            Definitions(("acme.json", AcmeDefinition)));
        using var provider = runtime.Activate(report.Instances.Single(), out _)!;

        var act = () => provider.GetDailyBarsAsync("AAPL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        var thrown = await act.Should().ThrowAsync<DeclarativeInstrumentUnresolvedException>();
        thrown.Which.Acquisition!.Outcome.Should().Be("unresolved");
        handler.Requests.Should().BeEmpty("an unresolved instrument is never guessed at the provider");
        var receipt = (await evidence.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("unresolved");
        receipt.Pages.Should().Be(0);
        receipt.RejectionsByCode.Should().ContainKey("unresolved-instrument");
        DeclarativeConnectorEvidence.FindObservationRevisions([receipt]).Should().BeEmpty();
    }

    [Fact]
    public async Task PartiallyMappedRequest_AdmitsMappedSessions_AndRecordsTheUnresolvedRange()
    {
        var handler = StubHandler.Json(Page(null,
            Row("2026-01-07", 101m, 103m, 100m, 102m, 1200, ticker: "META")));
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var report = runtime.Discover([Instance("acme-us") with { InstrumentMap = [new("META", "META", "2026-01-07")] }],
            Definitions(("acme.json", AcmeDefinition)));
        using var provider = runtime.Activate(report.Instances.Single(), out _)!;

        var acquisition = await provider.AcquireAsync("META", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 7));

        acquisition.Bars.Should().ContainSingle(b => b.SessionDate == new DateOnly(2026, 1, 7) && b.Symbol == "META");
        acquisition.Outcome.Should().Be("partial");
        acquisition.Rejections.Should().ContainSingle(r => r.Code == "unresolved-instrument" && r.SessionDate == new DateOnly(2026, 1, 5));
        handler.Requests.Should().ContainSingle().Which.Uri.Query.Should().Contain("start=2026-01-07");
    }

    [Fact]
    public void InstanceRevision_IsUnchangedForDefaults_AndChangesWithMappingOrEntitlements_AndRecordsStayVerifiable()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));
        var definitions = Definitions(("acme.json", AcmeDefinition));
        DeclarativeConnectorInstanceDescriptor Discover(DeclarativeConnectorInstanceConfig config)
            => runtime.Discover([config], definitions).Instances.Single();

        var plain = Discover(Instance("acme-us"));
        var explicitDefaults = Discover(Instance("acme-us") with { InstrumentMap = [], UnmappedInstruments = "passThrough" });
        var mapped = Discover(Instance("acme-us") with { InstrumentMap = RenameWindows });
        var remapped = Discover(Instance("acme-us") with { InstrumentMap = [new("META", "FB", null, "2026-01-05"), new("META", "META", "2026-01-06")] });
        var entitled = Discover(Instance("acme-us") with { PermittedUses = ["research", "redistribution"] });

        plain.InstanceSettings.Should().BeNull();
        explicitDefaults.Provenance.InstanceRevision.Should().Be(plain.Provenance.InstanceRevision,
            "instances that keep the defaults keep the revisions their earlier receipts cite");
        plain.Provenance.InstanceRevision.Should().Be(DeclarativeConnectorEvidence.ComputeInstanceRevision(
            plain.Provenance.DefinitionRevision, "acme-us", plain.Spec.BaseUri.AbsoluteUri, "production", "acme-api-key", 60, false));
        new[] { plain, mapped, remapped, entitled }.Select(d => d.Provenance.InstanceRevision).Should().OnlyHaveUniqueItems();

        foreach (var descriptor in new[] { plain, mapped, entitled })
        {
            var record = descriptor.ToRevisionRecord(DateTimeOffset.UnixEpoch);
            DeclarativeConnectorEvidence.IsIntact(record).Should().BeTrue();
            DeclarativeConnectorEvidence.IsIntact(record with { InstanceSettings = remapped.InstanceSettings })
                .Should().BeFalse("a revision record cannot be edited to claim another mapping");
        }

        mapped.InstanceSettings.Should().Contain("META|FB|*|2026-01-06|configuration").And.NotContain("k\n");
    }

    [Fact]
    public void SecurityMasterProviderSymbols_BecomeWindowsForTheMatchingInstanceOnly()
    {
        var identifiers = new[]
        {
            new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "META", true, DateTimeOffset.UnixEpoch),
            new SecurityIdentifierDto(SecurityIdentifierKind.ProviderSymbol, "FB", false,
                new DateTimeOffset(2012, 5, 18, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 1, 7, 0, 0, 0, TimeSpan.Zero), Provider: "acme-prices"),
            new SecurityIdentifierDto(SecurityIdentifierKind.ProviderSymbol, "META", false,
                new DateTimeOffset(2026, 1, 7, 0, 0, 0, TimeSpan.Zero), Provider: "ACME-PRICES"),
            new SecurityIdentifierDto(SecurityIdentifierKind.ProviderSymbol, "META.O", false, DateTimeOffset.UnixEpoch, Provider: "other-vendor"),
        };

        var windows = DeclarativeInstrumentMap.FromSecurityMasterIdentifiers("META", identifiers, ["acme-us", "acme-prices"]);

        windows.Should().Equal(
            new DeclarativeInstrumentWindow("META", "FB", new DateOnly(2012, 5, 18), new DateOnly(2026, 1, 6), DeclarativeInstrumentMap.SecurityMasterOrigin),
            new DeclarativeInstrumentWindow("META", "META", RenameDate, null, DeclarativeInstrumentMap.SecurityMasterOrigin));
        var diagnostics = new List<DeclarativeConnectorDiagnostic>();
        var map = DeclarativeInstrumentMap.Create(windows, DeclarativeUnmappedInstrumentPolicy.Refuse, diagnostics);
        diagnostics.Should().BeEmpty("Security Master validity ends are exclusive, so adjacent identifiers do not overlap");
        map!.Resolve("META", new DateOnly(2026, 1, 6), new DateOnly(2026, 1, 7)).Segments.Select(s => s.ProviderSymbol).Should().Equal("FB", "META");
    }
}
