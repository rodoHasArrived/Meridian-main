using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Durable provenance for configuration-only providers: the configuration revision behind every
/// acquisition and a sealed receipt of what was admitted or refused, retained across restarts,
/// configuration changes and removal, and usable to check that replayed bars are the observations
/// originally admitted.
/// </summary>
public sealed class DeclarativeConnectorEvidenceTests : IDisposable
{
    private const string Secret = "synthetic-secret-value-7f3a";
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-declarative-evidence", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 10, 22, 0, 0, TimeSpan.Zero));

    public DeclarativeConnectorEvidenceTests() => Directory.CreateDirectory(_root);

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

    [Fact]
    public async Task Acquisition_RetainsRevisionAndSealedReceipt_ThatSurviveRestartAndRemoval()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using (var runtime = CreateRuntime(StubHandler.Json(GoodPage), store))
        using (var provider = Activate(runtime, Instance("acme-us", "acme-api-key")))
        {
            provider.RetainsEvidence.Should().BeTrue();
            var bars = await provider.GetDailyBarsAsync("AAPL", From, To);
            bars.Should().HaveCount(2);
        }

        // Restart: a new store over the same data root, and the instance removed from configuration.
        var restarted = new FileDeclarativeConnectorEvidenceStore(_root);
        var revision = (await restarted.GetRevisionsAsync("acme-us")).Should().ContainSingle().Subject;
        DeclarativeConnectorEvidence.IsIntact(revision).Should().BeTrue();
        revision.ConnectorId.Should().Be("acme-prices");
        revision.SecretReference.Should().Be("acme-api-key");
        revision.Definition.Should().Contain("\"acme-prices\"").And.NotContain(Secret);
        revision.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);

        var page = await restarted.GetReceiptsAsync("acme-us");
        page.UnverifiableEntries.Should().Be(0);
        var receipt = page.Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("complete");
        receipt.InstanceRevision.Should().Be(revision.InstanceRevision);
        receipt.DefinitionRevision.Should().Be(revision.DefinitionRevision);
        receipt.RowsReceived.Should().Be(2);
        receipt.RowsAdmitted.Should().Be(2);
        receipt.FirstSessionDate.Should().Be(new DateOnly(2026, 1, 5));
        receipt.LastSessionDate.Should().Be(new DateOnly(2026, 1, 6));
        receipt.Currency.Should().Be("USD");
        receipt.ResponseDigest.Should().StartWith("sha256:");
        DeclarativeConnectorEvidence.IsIntact(receipt).Should().BeTrue();

        var catalog = new DeclarativeConnectorCatalogService(CreateRuntime(StubHandler.Json(GoodPage), restarted), restarted, Definitions(("acme.json", AcmeDefinition)));
        var view = await catalog.GetCatalogAsync([]);
        view.RetainedOnlyInstanceIds.Should().Equal("acme-us");
        (await catalog.GetRevisionsAsync("acme-us", [])).Should().Match<DeclarativeConnectorRevisionsResponse>(r => !r.Configured && r.Revisions.Count == 1);

        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            (await File.ReadAllTextAsync(file)).Should().NotContain(Secret, "evidence never holds a credential ({0})", file);
    }

    [Fact]
    public async Task ReplayedBars_AreVerifiedAgainstTheObservationsTheReceiptAdmitted()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(StubHandler.Json(GoodPage), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));
        var admitted = await provider.GetDailyBarsAsync("AAPL", From, To);
        var receipt = (await store.GetReceiptsAsync("acme-us")).Receipts.Single();

        // Storage may change decimal scale and source labels; the observations are the same.
        var roundTripped = admitted
            .Select(b => new HistoricalBar(b.Symbol.ToLowerInvariant(), b.SessionDate, b.Open * 1.000m, b.High, b.Low, b.Close * 1.00m,
                b.Volume, Source: "storage", PriceBasis: b.PriceBasis))
            .Reverse();
        DeclarativeConnectorEvidence.Verify(receipt, roundTripped).Should().Be(DeclarativeReproducibilityStatus.Reproduced);

        var corrected = admitted.Select(b => b.SessionDate == new DateOnly(2026, 1, 6)
            ? new HistoricalBar(b.Symbol, b.SessionDate, b.Open, b.High, b.Low, 102.01m, b.Volume, Source: b.Source, PriceBasis: b.PriceBasis)
            : b);
        DeclarativeConnectorEvidence.Verify(receipt, corrected).Should().Be(DeclarativeReproducibilityStatus.Diverged);
        DeclarativeConnectorEvidence.Verify(receipt, admitted.Take(1)).Should().Be(DeclarativeReproducibilityStatus.Diverged);

        var otherBasis = admitted.Select(b => new HistoricalBar(b.Symbol, b.SessionDate, b.Open, b.High, b.Low, b.Close, b.Volume,
            Source: b.Source, PriceBasis: HistoricalPriceBasis.FullyAdjusted));
        DeclarativeConnectorEvidence.Verify(receipt, otherBasis).Should().Be(DeclarativeReproducibilityStatus.Diverged,
            "the same numbers on another price basis are not the same observation");
    }

    [Fact]
    public async Task RefusedResponse_IsRetainedWithReasonCodes_AndNoAdmittedObservations()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var page = Page(null,
            Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000, ticker: "MSFT"),
            Row("2026-01-06", "abc", 102m, 99m, 101m, 1_000));
        using var runtime = CreateRuntime(StubHandler.Json(page), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To);
        await act.Should().ThrowAsync<DeclarativeResponseRejectedException>();

        var receipt = (await store.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("rejected");
        receipt.RowsAdmitted.Should().Be(0);
        receipt.RowsRejected.Should().Be(2);
        receipt.RejectionsByCode.Should().BeEquivalentTo(new Dictionary<string, int> { ["instrument-mismatch"] = 1, ["non-numeric"] = 1 });
        receipt.RejectionSamples.Select(s => s.Code).Should().Equal("instrument-mismatch", "non-numeric");
        receipt.FirstSessionDate.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"data\":[],\"next\":true}", "invalid-cursor", 1)]
    [InlineData("{\"data\":[],\"next\":\"opaque\"}", "repeated-cursor", 2)]
    public async Task BrokenContinuation_RetainsRefusalWithoutAdmittingAnEmptyDataset(
        string body, string reason, int pages)
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(StubHandler.Json(body), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To))
            .Should().ThrowAsync<DeclarativeResponseRejectedException>();

        var receipt = (await store.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("rejected");
        provider.LastAcquisition!.Outcome.Should().Be(receipt.Outcome);
        receipt.Pages.Should().Be(pages);
        receipt.RowsAdmitted.Should().Be(0);
        receipt.RejectionsByCode.Keys.Should().Equal(reason);
        receipt.ResponseDigest.Should().NotBeNull();
    }

    [Fact]
    public async Task InvalidUtf8InMappedField_RetainsMalformedResponseReceipt()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(GoodPage);
        bytes[Array.IndexOf(bytes, (byte)'A')] = 0xff;
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(new StubHandler(_ => new System.Net.Http.HttpResponseMessage(
            System.Net.HttpStatusCode.OK)
        { Content = new ByteArrayContent(bytes) }), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To))
            .Should().ThrowAsync<DeclarativeResponseRejectedException>();

        var receipt = (await store.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("rejected");
        receipt.RejectionsByCode.Keys.Should().Equal("malformed-response");
        receipt.ResponseDigest.Should().NotBeNull();
    }

    [Fact]
    public async Task MalformedResponse_IsRetainedAsEvidence()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(StubHandler.Json("{\"data\": [ {\"date\": "), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<DeclarativeResponseRejectedException>();

        var receipt = (await store.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("rejected");
        receipt.RejectionsByCode.Keys.Should().Equal("malformed-response");
        receipt.ResponseDigest.Should().NotBeNull("the refused body is identified by digest without being retained");
    }

    [Fact]
    public async Task ProviderCorrection_AndConfigurationChange_AreDistinguished_AndBothObservationsRetained()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var close = 102m;
        var handler = new StubHandler(_ => StubHandler.Ok(Page(null,
            Row("2026-01-05", 100.0m, 102.5m, 99.5m, 101.25m, 1_000_000),
            Row("2026-01-06", 101.25m, 103m, 100m, close, 1_200_000))));
        using var runtime = CreateRuntime(handler, store);

        using (var provider = Activate(runtime, Instance("acme-us", "acme-api-key")))
        {
            await provider.GetDailyBarsAsync("AAPL", From, To);
            _clock.Advance(TimeSpan.FromHours(1));
            close = 102.4m; // the vendor corrects its close
            await provider.GetDailyBarsAsync("AAPL", From, To);
        }

        _clock.Advance(TimeSpan.FromHours(1));
        using (var reconfigured = Activate(runtime, Instance("acme-us", "acme-api-key", priority: 10)))
        {
            close = 102.6m;
            await reconfigured.GetDailyBarsAsync("AAPL", From, To);
        }

        var receipts = (await store.GetReceiptsAsync("acme-us", "AAPL")).Receipts;
        receipts.Should().HaveCount(3);
        receipts.Select(r => r.AdmittedBarsDigest).Should().OnlyHaveUniqueItems("every observation set is retained, none overwritten");
        DeclarativeConnectorEvidence.FindObservationRevisions(receipts).Select(r => r.Cause)
            .Should().Equal("provider-revised", "configuration-changed");

        var revisions = await store.GetRevisionsAsync("acme-us");
        revisions.Select(r => r.Priority).Should().Equal(60, 10);
        revisions.Select(r => r.DefinitionRevision).Distinct().Should().ContainSingle("only instance settings changed");
        receipts[^1].InstanceRevision.Should().Be(revisions[^1].InstanceRevision);
    }

    [Fact]
    public async Task OutageBetweenAcquisitions_IsNotReportedAsADataRevision()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var fail = false;
        using var runtime = CreateRuntime(new StubHandler(_ => fail
            ? StubHandler.Ok(Page(null, Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000, ticker: "MSFT")))
            : StubHandler.Ok(GoodPage)), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        await provider.GetDailyBarsAsync("AAPL", From, To);
        fail = true;
        _clock.Advance(TimeSpan.FromMinutes(5));
        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<DeclarativeResponseRejectedException>();
        fail = false;
        _clock.Advance(TimeSpan.FromMinutes(5));
        await provider.GetDailyBarsAsync("AAPL", From, To);

        var receipts = (await store.GetReceiptsAsync("acme-us")).Receipts;
        receipts.Select(r => r.Outcome).Should().Equal("complete", "rejected", "complete");
        DeclarativeConnectorEvidence.FindObservationRevisions(receipts).Should().BeEmpty();
    }

    [Fact]
    public async Task TamperedEvidence_IsReportedAndNeverReturned()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using (var runtime = CreateRuntime(StubHandler.Json(GoodPage), store))
        using (var provider = Activate(runtime, Instance("acme-us", "acme-api-key")))
        {
            await provider.GetDailyBarsAsync("AAPL", From, To);
            _clock.Advance(TimeSpan.FromMinutes(1));
            await provider.GetDailyBarsAsync("AAPL", From, To);
        }

        var receiptFile = Directory.EnumerateFiles(Path.Combine(_root, "_providers", "declarative", "receipts", "acme-us"), "*.jsonl").Single();
        var lines = await File.ReadAllLinesAsync(receiptFile);
        lines[0] = lines[0].Replace("\"rowsAdmitted\":2", "\"rowsAdmitted\":3", StringComparison.Ordinal);
        await File.WriteAllLinesAsync(receiptFile, lines);

        var revisionFile = Directory.EnumerateFiles(Path.Combine(_root, "_providers", "declarative", "revisions")).Single();
        var revisionJson = await File.ReadAllTextAsync(revisionFile);
        await File.WriteAllTextAsync(revisionFile, revisionJson.Replace("\"priority\":60", "\"priority\":1", StringComparison.Ordinal));

        var page = await store.GetReceiptsAsync("acme-us");
        page.Receipts.Should().ContainSingle();
        page.UnverifiableEntries.Should().Be(1);
        (await store.GetRevisionsAsync("acme-us")).Should().BeEmpty("a record that no longer matches its digest is not evidence");
    }

    [Fact]
    public async Task Store_RefusesUnsealedOrInconsistentEvidence_AndPathEscapingIdentities()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var receipt = DeclarativeEvidenceRecorder.ToReceipt(new DeclarativeBarAcquisition(
            new DeclarativeConnectorProvenance("acme-us", "acme-prices", "1.0.0", "sha256:" + new string('a', 64), "sha256:" + new string('b', 64),
                "production", "api.acme.example", HistoricalPriceBasis.Raw, "USD"),
            "AAPL", "AAPL", From, To, 1, 0, 0, _clock.GetUtcNow(), [], []), null);

        await FluentActions.Awaiting(() => store.AppendReceiptAsync(receipt with { RowsAdmitted = 5 })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.AppendReceiptAsync(DeclarativeConnectorEvidence.Seal(receipt with { InstanceId = "../escape" })))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.GetReceiptsAsync("..")).Should().ThrowAsync<ArgumentException>();

        var revision = new DeclarativeConnectorRevisionRecord("sha256:" + new string('b', 64), "acme-us", "acme-prices", "1.0.0",
            "sha256:" + new string('a', 64), "{}", "https://api.acme.example/", "production", null, 60, false, HistoricalPriceBasis.Raw, "USD", _clock.GetUtcNow());
        await FluentActions.Awaiting(() => store.RetainRevisionAsync(revision)).Should().ThrowAsync<ArgumentException>();
        Directory.Exists(Path.Combine(_root, "escape")).Should().BeFalse();
    }

    [Fact]
    public async Task EvidenceStoreFailure_IsCountedWithoutFailingTheAcquisition()
    {
        using var runtime = CreateRuntime(StubHandler.Json(GoodPage), new FailingStore());
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        var bars = await provider.GetDailyBarsAsync("AAPL", From, To);

        bars.Should().HaveCount(2).And.OnlyContain(b => b.Source == "acme-us");
        provider.EvidenceRetentionFailures.Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentAcquisitionsAcrossInstances_AllRetainIntactReceipts()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(StubHandler.Json(GoodPage), store);
        using var us = Activate(runtime, Instance("acme-us", "acme-api-key"));
        using var sandbox = Activate(runtime, Instance("acme-sandbox", "acme-api-key", environment: "sandbox"));

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => (i % 2 == 0 ? us : sandbox).GetDailyBarsAsync("AAPL", From, To)));

        var usPage = await store.GetReceiptsAsync("acme-us", limit: 1000);
        var sandboxPage = await store.GetReceiptsAsync("acme-sandbox", limit: 1000);
        usPage.Receipts.Should().HaveCount(20);
        sandboxPage.Receipts.Should().HaveCount(20);
        (usPage.UnverifiableEntries + sandboxPage.UnverifiableEntries).Should().Be(0);
        sandboxPage.Receipts.Should().OnlyContain(r => r.Environment == "sandbox");
        (await store.GetRevisionsAsync()).Select(r => r.InstanceId).Should().BeEquivalentTo(["acme-us", "acme-sandbox"]);
        (await store.GetInstanceIdsAsync()).Should().Equal("acme-sandbox", "acme-us");
    }

    [Fact]
    public async Task Catalog_DescribesRegisteredDisabledAndRejectedInstances_WithoutSecretValues()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(StubHandler.Json(GoodPage), store);
        var catalog = new DeclarativeConnectorCatalogService(runtime, store, Definitions(("acme.json", AcmeDefinition)));
        DeclarativeConnectorInstanceConfig[] configured =
        [
            Instance("acme-us", "acme-api-key"),
            Instance("acme-paused", enabled: false),
            Instance("yahoo"),
        ];

        var view = await catalog.GetCatalogAsync(configured);

        var instance = view.Instances.Should().ContainSingle().Subject;
        instance.InstanceId.Should().Be("acme-us");
        instance.SecretReference.Should().Be("acme-api-key");
        instance.SecretSource.Should().Be("TEST_SECRET[acme-api-key]");
        instance.RevisionRetained.Should().BeFalse("nothing was acquired yet");
        view.DisabledInstanceIds.Should().Equal("acme-paused");
        view.Failures.Should().ContainSingle(f => f.InstanceId == "yahoo" && f.Diagnostics.Any(d => d.Code == "reserved-identifier"));
        view.EvidenceRetained.Should().BeTrue();

        using (var provider = Activate(runtime, configured[0]))
            await provider.GetDailyBarsAsync("AAPL", From, To);
        (await catalog.GetCatalogAsync(configured)).Instances.Single().RevisionRetained.Should().BeTrue();
    }

    [Fact]
    public void Validation_ReturnsRevisionAndCredentialFreeExport_OrDiagnostics()
    {
        var valid = DeclarativeConnectorCatalogService.Validate(AcmeDefinition);
        valid.Valid.Should().BeTrue();
        valid.Revision.Should().StartWith("sha256:");
        valid.PriceBasis.Should().Be("Raw");
        valid.CanonicalDefinition.Should().Contain("acme-api-key");

        var privateTarget = DeclarativeConnectorCatalogService.Validate(AcmeDefinition.Replace("https://api.acme.example", "https://127.0.0.1", StringComparison.Ordinal));
        privateTarget.Valid.Should().BeFalse("a shared definition can never grant itself private-network access");

        var unknownBasis = DeclarativeConnectorCatalogService.Validate(AcmeDefinition.Replace("\"priceBasis\": \"raw\"", "\"priceBasis\": \"unknown\"", StringComparison.Ordinal));
        unknownBasis.Valid.Should().BeFalse();
        unknownBasis.Diagnostics.Should().NotBeEmpty();

        DeclarativeConnectorCatalogService.Validate("").Diagnostics.Single().Code.Should().Be("required");
        DeclarativeConnectorCatalogService.Validate(new string(' ', 10) + new string('x', DeclarativeConnectorCatalogService.MaxDefinitionBytes))
            .Diagnostics.Single().Code.Should().Be("too-large");
    }

    private DeclarativeConnectorRuntime CreateRuntime(StubHandler handler, IDeclarativeConnectorEvidenceStore store)
        => new(new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = Secret }), _ => handler,
            timeProvider: _clock, enableResilience: false, evidence: store);

    private static DeclarativeHistoricalDataProvider Activate(DeclarativeConnectorRuntime runtime, DeclarativeConnectorInstanceConfig instance)
    {
        var report = runtime.Discover([instance], Definitions(("acme.json", AcmeDefinition)));
        report.Failures.Should().BeEmpty();
        var provider = runtime.Activate(report.Instances.Single(), out var failure);
        failure.Should().BeNull();
        return provider!;
    }

    private sealed class FailingStore : IDeclarativeConnectorEvidenceStore
    {
        public Task RetainRevisionAsync(DeclarativeConnectorRevisionRecord record, CancellationToken ct = default) => throw new IOException("disk full");
        public Task AppendReceiptAsync(DeclarativeAcquisitionReceipt receipt, CancellationToken ct = default) => throw new IOException("disk full");
        public Task<IReadOnlyList<DeclarativeConnectorRevisionRecord>> GetRevisionsAsync(string? instanceId = null, CancellationToken ct = default) => throw new IOException();
        public Task<DeclarativeAcquisitionReceiptPage> GetReceiptsAsync(string instanceId, string? symbol = null, int limit = 100, CancellationToken ct = default) => throw new IOException();
        public Task<IReadOnlyList<string>> GetInstanceIdsAsync(CancellationToken ct = default) => throw new IOException();
    }
}
