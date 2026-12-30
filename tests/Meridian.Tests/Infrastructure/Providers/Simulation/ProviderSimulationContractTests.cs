using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.Infrastructure.Adapters.Edgar;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Meridian.Testing.SyntheticFinance;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;
using Meridian.Tests.Infrastructure.Providers.Declarative;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class ProviderSimulationContractTests
{
    private const string Secret = "synthetic-oss01-not-a-credential";
    private const ulong WorldSeed = 421UL;
    private static readonly DateOnly First = new(2026, 3, 2);
    private static SyntheticScenario World() => SyntheticScenarioGenerator.Generate(
        new("oss01", WorldSeed, First, SessionCount: 2, InstrumentCount: 1, TradeCount: 0,
            IncludeSplit: false, IncludeDividend: false));

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static long Epoch(DateOnly date) => new DateTimeOffset(date.ToDateTime(new TimeOnly(5, 0), DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    private static SimulationStep Get(string path, string body, string? query = null, string? value = null, int status = 200)
        => new("GET", path, status, body, query, value);

    [Fact]
    public async Task Alpaca_PaginatedRawBars_UseIndependentSyntheticOracle()
    {
        var world = World();
        var symbol = world.Instruments[0].Symbol;
        var expected = world.ReferenceBars[symbol];
        var path = $"/v2/stocks/{symbol}/bars";
        string PageBody(SyntheticBar bar, string? cursor) => JsonSerializer.Serialize(new
        {
            symbol,
            bars = new[] { new { t = Date(bar.Session) + "T05:00:00Z", o = bar.Open, h = bar.High, l = bar.Low, c = bar.Close, v = bar.Volume } },
            next_page_token = cursor
        });
        using var sim = new ProviderSimulation(new("alpaca-daily", 1, "data.alpaca.markets",
            [Get(path, PageBody(expected[0], "page-2"), "adjustment", "raw"),
             Get(path, PageBody(expected[1], null), "page_token", "page-2")], Seed: WorldSeed, ClockUtc: new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero)));
        using var client = sim.CreateClient();
        using var provider = new AlpacaHistoricalDataProvider(Secret, Secret, adjustment: "raw", httpClient: client);
        var bars = await provider.GetDailyBarsAsync(symbol, expected[0].Session, expected[1].Session);
        OfflineProviderCertification.Check("alpaca-daily", sim,
            bars.Select(b => (b.Symbol, b.SessionDate, b.Close, b.Volume))
                .SequenceEqual(expected.Select(b => (b.Symbol, b.Session, b.Close, b.Volume)))
            && bars.All(b => b.PriceBasis == HistoricalPriceBasis.Raw)).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Fact]
    public async Task Polygon_SplitAdjustedBars_DoNotAcquireRawAuthority()
    {
        var world = World();
        var symbol = world.Instruments[0].Symbol;
        var expected = world.ReferenceBars[symbol];
        var path = $"/v2/aggs/ticker/{symbol}/range/1/day/{Date(expected[0].Session)}/{Date(expected[1].Session)}";
        var body = JsonSerializer.Serialize(new
        {
            ticker = symbol,
            queryCount = 2,
            resultsCount = 2,
            adjusted = true,
            status = "OK",
            request_id = "synthetic-1",
            results = expected.Select(b => new { t = Epoch(b.Session), o = b.Open, h = b.High, l = b.Low, c = b.Close, v = b.Volume, n = 1 })
        });
        using var sim = new ProviderSimulation(new("polygon-daily", 1, "api.polygon.io", [Get(path, body, "adjusted", "true")], Seed: WorldSeed, ClockUtc: new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero)));
        using var client = sim.CreateClient();
        using var provider = new PolygonHistoricalDataProvider(Secret, client);
        var bars = await provider.GetDailyBarsAsync(symbol, expected[0].Session, expected[1].Session);
        OfflineProviderCertification.Check("polygon-daily", sim, bars.Count == expected.Count
            && bars.Select(b => b.Close).SequenceEqual(expected.Select(b => b.Close))
            && bars.All(b => b.PriceBasis == HistoricalPriceBasis.SplitAdjusted)).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Fact]
    public async Task Fred_ContractualRate_SeparatesMissingValueAndVintage()
    {
        using var sim = new ProviderSimulation(new("fred-rate", 1, "api.stlouisfed.org",
            [Get("/fred/series", FredFixedIncomeFixture.Metadata("2024-01-04"), "series_id", "SOFR"),
             Get("/fred/series/observations", FredFixedIncomeFixture.Page("2024-01-04", "2024-01-02", "2024-01-03",
                 FredFixedIncomeFixture.Row("2024-01-02", "5.12345", "2024-01-03"), FredFixedIncomeFixture.Row("2024-01-03", ".", "2024-01-04")), "units", "lin")]));
        using var client = sim.CreateClient();
        using var provider = new FredHistoricalDataProvider(Secret, client) { RateClock = FredFixedIncomeFixture.OnDay("2024-01-04") };
        var rows = await provider.GetRateObservationsAsync("SOFR", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3));
        OfflineProviderCertification.Check("fred-rate", sim, rows.Count == 1 && rows[0].Value == 5.12345m
            && rows[0].Unit == SecurityRateUnit.Percent && rows[0].VintageDate == new DateOnly(2024, 1, 3)
            && rows[0].PublishedAt is null).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Fact]
    public async Task Edgar_ReferenceDiscovery_RequiresAllThreeSyntheticEndpointResponses()
    {
        using var sim = new ProviderSimulation(new("edgar-tickers", 1, "www.sec.gov",
            [Get("/files/company_tickers.json", """{"0":{"cik_str":900000001,"ticker":"ZZSYN1","title":"SYNTHETIC ONE"}}"""),
             Get("/files/company_tickers_exchange.json", """{"fields":["cik","name","ticker","exchange"],"data":[[900000002,"SYNTHETIC TWO","ZZSYN2","Nasdaq"]]}"""),
             Get("/files/company_tickers_mf.json", """{"fields":["cik","seriesId","classId","ticker"],"data":[[900000003,"S000001","C000001","ZZSYN3"]]}""")]));
        using var web = sim.CreateClient();
        using var data = sim.CreateClient();
        using var archive = sim.CreateClient();
        using var provider = new EdgarReferenceDataProvider(NullLogger<EdgarReferenceDataProvider>.Instance,
            webClient: web, dataClient: data, archiveClient: archive);
        var rows = await provider.FetchTickerAssociationsAsync();
        OfflineProviderCertification.Check("edgar-tickers", sim,
            rows.Select(x => x.Ticker).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(["ZZSYN1", "ZZSYN2", "ZZSYN3"]))
            .Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Declarative_RealRuntime_SealedReceipt_AndWireTranscript(bool malformed)
    {
        var symbol = World().Instruments[0].Symbol;
        const string name = "declarative-receipt";
        var payload = malformed ? "{\"data\":[" : Page(null,
            Row("2026-03-02", 100m, 102m, 99m, 101m, 1000, symbol),
            Row("2026-03-03", 101m, 103m, 100m, 102m, 1200, symbol));
        var step = Get($"/v1/prices/{symbol}", payload, "interval", "1d") with
        { HeaderName = "Authorization", HeaderValue = "Bearer " + Secret };
        using var sim = new ProviderSimulation(new(name + (malformed ? "-malformed" : "-complete"), 1, "api.acme.example", [step], Seed: WorldSeed, ClockUtc: new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero)));
        var root = Path.Combine(Path.GetTempPath(), "meridian-oss01", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new FileDeclarativeConnectorEvidenceStore(root);
            using var runtime = new DeclarativeConnectorRuntime(
                new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = Secret }),
                _ => sim.CreateHandler(), timeProvider: new FakeTimeProvider(new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero)),
                enableResilience: false, evidence: store);
            var report = runtime.Discover([Instance("oss01-sandbox", "acme-api-key", environment: "sandbox")],
                Definitions(("acme.json", AcmeDefinition)));
            report.Failures.Should().BeEmpty();
            using var provider = runtime.Activate(report.Instances.Single(), out var failure);
            failure.Should().BeNull();
            if (malformed)
                await FluentActions.Awaiting(() => provider!.GetDailyBarsAsync(symbol, First, First.AddDays(1)))
                    .Should().ThrowAsync<DeclarativeResponseRejectedException>();
            else
                (await provider!.GetDailyBarsAsync(symbol, First, First.AddDays(1))).Should().HaveCount(2);
            var page = await store.GetReceiptsAsync("oss01-sandbox");
            page.UnverifiableEntries.Should().Be(0);
            var receipt = page.Receipts.Should().ContainSingle().Subject;
            var revision = (await store.GetRevisionsAsync("oss01-sandbox")).Should().ContainSingle().Subject;
            DeclarativeConnectorEvidence.IsIntact(receipt).Should().BeTrue();
            DeclarativeConnectorEvidence.IsIntact(revision).Should().BeTrue();
            var artifacts = new List<CertificationArtifactReference>();
            var output = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_DIR");
            if (!string.IsNullOrWhiteSpace(output))
            {
                var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt,
                    DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeAcquisitionReceipt);
                var revisionBytes = JsonSerializer.SerializeToUtf8Bytes(revision,
                    DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeConnectorRevisionRecord);
                System.Text.Encoding.UTF8.GetString(receiptBytes).Should().NotContain(Secret);
                System.Text.Encoding.UTF8.GetString(revisionBytes).Should().NotContain(Secret);
                artifacts.Add(CertificationReportStore.WriteArtifact(output, "acquisition-receipt", receiptBytes));
                artifacts.Add(CertificationReportStore.WriteArtifact(output, "connector-revision", revisionBytes));
                var retainedReceipt = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(output, artifacts[0].RelativePath)),
                    DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeAcquisitionReceipt)!;
                var retainedRevision = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(output, artifacts[1].RelativePath)),
                    DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeConnectorRevisionRecord)!;
                DeclarativeConnectorEvidence.IsIntact(retainedReceipt).Should().BeTrue();
                DeclarativeConnectorEvidence.IsIntact(retainedRevision).Should().BeTrue();
                retainedReceipt.ReceiptId.Should().Be(receipt.ReceiptId);
                retainedReceipt.InstanceRevision.Should().Be(retainedRevision.InstanceRevision);
            }
            OfflineProviderCertification.Check(name, sim, DeclarativeConnectorEvidence.IsIntact(receipt)
                && DeclarativeConnectorEvidence.IsIntact(revision)
                && receipt.InstanceRevision == revision.InstanceRevision
                && receipt.Environment == "sandbox"
                && receipt.Outcome == (malformed ? "rejected" : "complete")
                && receipt.RowsAdmitted == (malformed ? 0 : 2), receipt.ReceiptId, revision.InstanceRevision, artifacts).Outcome.Should().Be(CertificationOutcome.Passed);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                (await File.ReadAllTextAsync(file)).Should().NotContain(Secret);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task StatefulBrokerageReplay_PartialFillCancellationAndAccountActivity()
    {
        const string host = "broker.example";
        using var sim = new ProviderSimulation(new("broker-order-lifecycle", 1, host,
            [new("POST", "/orders", 201, """{"id":"synthetic-1","status":"new","qty":"10"}"""),
             Get("/orders/synthetic-1", """{"id":"synthetic-1","status":"partially_filled","filled_qty":"4"}"""),
             new("DELETE", "/orders/synthetic-1", 204, ""),
             Get("/orders/synthetic-1", """{"id":"synthetic-1","status":"canceled","filled_qty":"4"}"""),
             Get("/account/activities", """[{"id":"synthetic-fill-1","qty":"4","price":"100"},{"id":"synthetic-dividend-1","amount":"2"}]"""),
             Get("/account", """{"cash":"9602","equity":"10002","currency":"USD"}""")]));
        using var client = sim.CreateClient();
        var origin = "https://" + host;
        using var submitted = await client.PostAsync(origin + "/orders", new StringContent("{}"));
        submitted.StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.GetStringAsync(origin + "/orders/synthetic-1")).Should().Contain("partially_filled");
        using var canceled = await client.DeleteAsync(origin + "/orders/synthetic-1");
        canceled.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetStringAsync(origin + "/orders/synthetic-1")).Should().Contain("canceled");
        (await client.GetStringAsync(origin + "/account/activities")).Should().Contain("synthetic-dividend-1");
        (await client.GetStringAsync(origin + "/account")).Should().Contain("9602");
        sim.Complete.Should().BeTrue();
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task FaultResponses_AndInterruptedPagination_AreExplicit(int status)
    {
        using var sim = new ProviderSimulation(new("interrupted-page-" + status, 1, "provider.example",
            [Get("/prices", """{"data":[1],"next":"two"}"""),
             Get("/prices", """{"error":"synthetic"}""", "cursor", "two", status) with { RetryAfter = status == 429 ? "20" : null }]));
        using var client = sim.CreateClient();
        (await client.GetStringAsync("https://provider.example/prices")).Should().Contain("two");
        using var result = await client.GetAsync("https://provider.example/prices?cursor=two");
        ((int)result.StatusCode).Should().Be(status);
        if (status == 429)
            result.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(20));
        sim.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task DelayedResponse_ObservesCallerCancellation()
    {
        using var sim = new ProviderSimulation(new("delay", 1, "provider.example",
            [Get("/prices", "{}") with { DelayMilliseconds = 1000 }]));
        using var client = sim.CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await FluentActions.Awaiting(() => client.GetAsync("https://provider.example/prices", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        sim.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task WrongOrigin_IsBlockedEvenIfProviderTriesToFollowForeignPage()
    {
        using var sim = new ProviderSimulation(new("origin", 1, "provider.example", [Get("/prices", "{}")]));
        using var client = sim.CreateClient();
        await FluentActions.Awaiting(() => client.GetAsync("https://other.example/prices")).Should().ThrowAsync<HttpRequestException>();
        sim.Attempts.Should().Be(0);
        sim.Complete.Should().BeFalse();
    }

    [Theory]
    [InlineData("correct", true)]
    [InlineData("drop-page", false)]
    [InlineData("fabricate-close", false)]
    [InlineData("ignore-token", false)]
    public async Task Certification_RejectsDeliberatelyDefectiveConsumers(string defect, bool expected)
    {
        const string name = "two-page";
        async Task<CertificationEvidence> Probe(CancellationToken ct)
        {
            using var sim = new ProviderSimulation(new(name, 1, "provider.example",
                [Get("/prices", """{"close":101,"next":"two"}"""), Get("/prices", """{"close":102,"next":null}""", "cursor", "two")]));
            using var client = sim.CreateClient();
            using var first = JsonDocument.Parse(await client.GetStringAsync("https://provider.example/prices", ct));
            var closes = new List<int> { first.RootElement.GetProperty("close").GetInt32() };
            if (defect != "drop-page")
            {
                using var response = await client.GetAsync("https://provider.example/prices?cursor=" + (defect == "ignore-token" ? "wrong" : "two"), ct);
                if (response.IsSuccessStatusCode)
                {
                    using var second = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    closes.Add(defect == "fabricate-close" ? 0 : second.RootElement.GetProperty("close").GetInt32());
                }
            }
            return OfflineProviderCertification.Check(name, sim, closes.SequenceEqual([101, 102]));
        }
        var result = await OfflineProviderCertification.RunAsync("daily-bars", [name],
            new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>> { [name] = Probe });
        result.Outcome.Should().Be(expected ? CertificationOutcome.Passed : CertificationOutcome.Failed);
    }

    [Fact]
    public async Task MissingAndUnsupportedProbes_CannotCertifyCapability()
    {
        var missing = await OfflineProviderCertification.RunAsync("bars", ["required"], new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>());
        missing.Outcome.Should().Be(CertificationOutcome.Incomplete);
        var unsupported = await OfflineProviderCertification.RunAsync("fix", ["native-fix"], new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>
        {
            ["native-fix"] = _ => Task.FromResult(new CertificationEvidence("native-fix", CertificationOutcome.Unsupported, "non-http-transport"))
        });
        unsupported.Outcome.Should().Be(CertificationOutcome.Unsupported);
    }

    [Fact]
    public void SameScenario_HasSameDigest_ChangedResponseChangesDigest()
    {
        var a = new ProviderScenario("replay", 1, "provider.example", [Get("/prices", "{}")]);
        var b = new ProviderScenario("replay", 1, "provider.example", [Get("/prices", "{}")]);
        a.Digest.Should().Be(b.Digest);
        (a with { Steps = [Get("/prices", """{"value":0}""")] }).Digest.Should().NotBe(a.Digest);
        World().Manifest.ScenarioDigest.Should().Be(World().Manifest.ScenarioDigest);
    }
}
