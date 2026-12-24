using System.Net;
using FluentAssertions;
using Meridian.Application.ReferenceRates;
using Meridian.Contracts.ReferenceRates;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// A publisher Meridian has never seen supplies reference exchange rates through configuration
/// alone. Expected derived rates were computed separately with 40-digit decimal arithmetic and
/// banker's rounding to ten places, from 1 USD = 4.0512 PLN and 100 JPY = 2.6315 PLN.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeclarativeFxFixingsTests
{
    private static readonly DateOnly Friday = new(2026, 11, 27);
    private static readonly DateOnly Monday = new(2026, 11, 30);

    /// <summary>A central bank that counts home currency per foreign unit, small currencies per hundred.</summary>
    private const string BankDefinition = """
        {
          "schemaVersion": 1,
          "connectorId": "bank-of-acme",
          "displayName": "Bank of Acme",
          "connectorVersion": "2.0.0",
          "transport": "rest",
          "baseUrl": "https://rates.acme.example",
          "authentication": { "type": "bearer", "secretReference": "bank-key" },
          "rateLimit": { "requests": 1000, "windowSeconds": 60, "maxConcurrentRequests": 4 },
          "fxFixings": {
            "path": "/v1/fixings",
            "query": { "from": "{{startDate}}", "to": "{{endDate}}", "codes": "{{currencies}}" },
            "rowsPath": "$.fixings",
            "fields": { "date": "$.date", "currency": "$.code", "rate": "$.mid", "units": "$.per" },
            "semantics": {
              "baseCurrency": "PLN", "quotation": "basePerCurrency", "observation": "publishedFixing",
              "description": "Daily average, noon local time", "maxWindowDays": 93
            }
          }
        }
        """;

    /// <summary>A publisher with one column per currency, counting foreign currency per base unit.</summary>
    private const string WideDefinition = """
        {
          "schemaVersion": 1, "connectorId": "wide-bank", "displayName": "Wide Bank", "connectorVersion": "1.0.0",
          "transport": "rest", "baseUrl": "https://wide.example",
          "fxFixings": {
            "path": "/daily", "query": { "from": "{{startDate}}", "to": "{{endDate}}" },
            "rowsPath": "$.observations",
            "fields": { "date": "$.d", "rates": { "USD": "$.FXEURUSD.v", "GBP": "$.FXEURGBP.v" } },
            "semantics": { "baseCurrency": "EUR", "quotation": "currencyPerBase", "observation": "publishedFixing", "description": "Noon fixing" }
          }
        }
        """;

    private static string Row(DateOnly date, string code, string rate, string per = "1")
        => $$"""{"date":"{{date:yyyy-MM-dd}}","code":"{{code}}","mid":{{rate}},"per":{{per}}}""";

    private static string Body(params string[] rows) => $$"""{"fixings":[{{string.Join(",", rows)}}]}""";

    private static string GoodBody => Body(
        Row(Friday, "USD", "4.0600"), Row(Friday, "JPY", "2.6400", "100"),
        Row(Monday, "USD", "4.0512"), Row(Monday, "JPY", "2.6315", "100"));

    private static DeclarativeConnectorInstanceConfig Bank(string id = "acme-bank", string? secret = null, params string[] uses)
        => Instance(id, secret, definitionPath: "bank.json") with { PermittedUses = uses.Length == 0 ? ["valuation"] : uses };

    private static DeclarativeReferenceFxSource Source(
        DeclarativeConnectorRuntime runtime, string definition = BankDefinition, DeclarativeConnectorInstanceConfig? instance = null)
    {
        var report = runtime.Discover([instance ?? Bank()], Definitions(("bank.json", definition)));
        report.Failures.Should().BeEmpty();
        return new DeclarativeReferenceFxSource(report.Instances.Single(), runtime);
    }

    [Fact]
    public async Task UnknownPublisher_ConfiguredOnly_ServesTheExistingRateWorkflow_WithTraceableEvidence()
    {
        using var handler = StubHandler.Json(Body(Row(Friday, "USD", "4.0600"), Row(Monday, "USD", "4.0512")));
        var services = new ServiceCollection();
        services.AddSingleton(Runtime(handler, ("bank-key", "s3cret-value")));
        var config = new AppConfig { Backfill = new BackfillConfig { DeclarativeConnectors = [Bank(), Instance("acme-bars")] } };

        ProviderServiceExtensions.AddDeclarativeReferenceFxSources(services, config,
            readDefinition: Definitions(("bank.json", BankDefinition), ("acme.json", AcmeDefinition))).Should().Equal("acme-bank");
        await using var provider = services.BuildServiceProvider();
        var source = provider.GetServices<IReferenceFxFixingSource>().Single();
        handler.Requests.Should().BeEmpty("registration contacts nothing");

        var result = await ReferenceFxPairResolver.ResolveAsync(source, "USD", "PLN", Monday);

        result.Status.Should().Be(ReferenceFxResolutionStatus.Resolved);
        result.Method.Should().Be(ReferenceFxResolutionMethod.Direct);
        result.RateText.Should().Be("4.0512");
        var revision = provider.GetRequiredService<DeclarativeConnectorRuntime>()
            .Discover([Bank()], Definitions(("bank.json", BankDefinition))).Instances.Single().Provenance.InstanceRevision;
        result.Evidence.Should().Contain("ACME-BANK reference rate of 2026-11-30: 1 USD = 4.0512 PLN")
            .And.Contain(revision).And.Contain(result.ResponseSha256).And.NotContain("s3cret-value");
        var request = handler.Requests.Single();
        request.Uri.ToString().Should().Be("https://rates.acme.example/v1/fixings?from=2026-11-20&to=2026-11-30&codes=USD");
        request.Authorization.Should().Be("Bearer s3cret-value");
    }

    [Theory]
    [InlineData("PLN", "USD", ReferenceFxResolutionMethod.Inverse, "0.2468404423")]
    [InlineData("JPY", "PLN", ReferenceFxResolutionMethod.Direct, "0.026315")]
    [InlineData("JPY", "USD", ReferenceFxResolutionMethod.Cross, "0.0064956062")]
    [InlineData("USD", "JPY", ReferenceFxResolutionMethod.Cross, "153.9502185066")]
    public async Task HomeCurrencyPerForeignUnit_IsNeverReadTheWrongWayRound(string from, string to, ReferenceFxResolutionMethod method, string rate)
    {
        using var handler = StubHandler.Json(BodyFor(from, to));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var result = await ReferenceFxPairResolver.ResolveAsync(source, from, to, Monday);

        result.Method.Should().Be(method);
        result.RateText.Should().Be(rate);
        if (from == "JPY" || to == "JPY")
            result.Evidence.Should().Contain("100 JPY = 2.6315 PLN", "the evidence quotes the publisher's own number and units");

        static string BodyFor(params string[] codes) => Body(new[] { ("USD", "4.0512", "1"), ("JPY", "2.6315", "100") }
            .Where(r => codes.Contains(r.Item1)).Select(r => Row(Monday, r.Item1, r.Item2, r.Item3)).ToArray());
    }

    [Fact]
    public async Task ColumnPerCurrencyLayout_ReadsOnlyTheRequestedColumns_AndCountsAnExplicitNull()
    {
        using var handler = StubHandler.Json("""
            {"observations":[
              {"d":"2026-11-27","FXEURUSD":{"v":"1.0957"},"FXEURGBP":{"v":"0.83504"}},
              {"d":"2026-11-30","FXEURUSD":{"v":"1.0894"},"FXEURGBP":{"v":null}}]}
            """);
        using var runtime = Runtime(handler);
        using var source = Source(runtime, WideDefinition);

        var batch = await source.GetFixingsAsync(["GBP", "USD"], Friday, Monday);

        batch.Fixings.Select(f => (f.FixingDate, f.QuoteCurrency, f.OriginalValue)).Should().Equal(
            (Friday, "GBP", "0.83504"), (Friday, "USD", "1.0957"), (Monday, "USD", "1.0894"));
        batch.ExcludedRowCount.Should().Be(1);
        source.Series.Select(s => s.Unit).Should().Equal("GBP per EUR", "USD per EUR");
        var resolution = ReferenceFxPairResolver.Resolve(batch, "GBP", "USD", Monday);
        resolution.Status.Should().Be(ReferenceFxResolutionStatus.NoFixingOnDate, "a null is not zero and Friday's rate is not carried forward");
        resolution.NearestEarlierFixingDate.Should().Be(Friday);

        var unmapped = () => source.GetFixingsAsync(["CHF"], Friday, Monday);
        await unmapped.Should().ThrowAsync<ArgumentException>().WithMessage("*maps no rate for CHF*");
        handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task ColumnThatDisappears_IsAChangedResponse_NotACurrencyWithoutFixings()
    {
        using var handler = StubHandler.Json("""{"observations":[{"d":"2026-11-30","FXEURUSD":{"v":"1.0894"}}]}""");
        using var runtime = Runtime(handler);
        using var source = Source(runtime, WideDefinition);

        var read = () => source.GetFixingsAsync(["GBP", "USD"], Friday, Monday);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*no row has the mapped GBP column*");
    }

    [Fact]
    public async Task OneRequestPerCurrency_AttributesRowsToTheCurrencyAsked()
    {
        var definition = BankDefinition
            .Replace("\"/v1/fixings\"", "\"/v1/fixings/{{currency}}\"")
            .Replace(", \"codes\": \"{{currencies}}\"", string.Empty)
            .Replace("\"currency\": \"$.code\", ", string.Empty);
        using var handler = new StubHandler(r => StubHandler.Ok(r.RequestUri!.AbsolutePath.EndsWith("/USD", StringComparison.Ordinal)
            ? Body(Row(Monday, "ignored", "4.0512"))
            : Body(Row(Monday, "ignored", "2.6315", "100"))));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime, definition);

        var batch = await source.GetFixingsAsync(["USD", "JPY"], Friday, Monday);

        handler.Requests.Select(r => r.Uri.AbsolutePath).Should().Equal("/v1/fixings/JPY", "/v1/fixings/USD");
        batch.Fixings.Select(f => (f.BaseCurrency, f.QuoteCurrency, f.Rate)).Should().Equal(("JPY", "PLN", 0.026315m), ("USD", "PLN", 4.0512m));
        batch.ResponseSha256.Should().HaveLength(64);
    }

    [Theory]
    [InlineData("0", "1", "USD", "not a positive number")]
    [InlineData("-4.05", "1", "USD", "not a positive number")]
    [InlineData("\"n/a\"", "1", "USD", "not a positive number")]
    [InlineData("\"4,05\"", "1", "USD", "not a positive number")]
    [InlineData("{}", "1", "USD", "not a positive number")]
    [InlineData("4.05", "3", "USD", "how many units")]
    [InlineData("4.05", "null", "USD", "how many units")]
    [InlineData("4.05", "1", "CHF", "was not requested")]
    public async Task UntrustworthyRow_RefusesTheWholeResponse(string rate, string per, string code, string reason)
    {
        using var handler = StubHandler.Json(Body(Row(Friday, "USD", "4.06"), Row(Monday, code, rate, per)));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var read = () => source.GetFixingsAsync(["USD"], Friday, Monday);

        (await read.Should().ThrowAsync<InvalidDataException>()).WithMessage($"*{reason}*Nothing was accepted*");
    }

    [Theory]
    [InlineData("""{"fixings":[{"code":"USD","mid":4.05,"per":1}]}""", "no date")]
    [InlineData("""{"fixings":[{"date":"30/11/2026","code":"USD","mid":4.05,"per":1}]}""", "no date")]
    [InlineData("""{"fixings":[{"date":"2026-11-30","code":"USD","per":1}]}""", "no rate")]
    [InlineData("""{"fixings":[{"date":"2026-11-30","mid":4.05,"per":1}]}""", "does not name its currency")]
    [InlineData("""{"data":[]}""", "no array")]
    [InlineData("<html>maintenance</html>", "not valid JSON")]
    public async Task ChangedResponseShape_IsRefused_NotReadAsNoFixings(string body, string reason)
    {
        using var handler = StubHandler.Json(body);
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var read = () => source.GetFixingsAsync(["USD"], Friday, Monday);

        (await read.Should().ThrowAsync<InvalidDataException>()).WithMessage($"*{reason}*");
    }

    [Fact]
    public async Task ARateForPence_IsNotTheRateForPounds()
    {
        // The publisher's table quotes pence beside dollars. Folding the case read it as a pound rate.
        using var handler = StubHandler.Json(Body(Row(Monday, "USD", "4.05"), Row(Monday, "GBp", "0.05")));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var read = () => source.GetFixingsAsync(["USD", "GBP"], Friday, Monday);

        (await read.Should().ThrowAsync<InvalidDataException>()).WithMessage("*GBX, which was not requested*");
    }

    [Fact]
    public async Task RepeatedRow_Collapses_ButTwoRatesForOneDateAreRefused()
    {
        using var same = StubHandler.Json(Body(Row(Monday, "USD", "4.05"), Row(Monday, "USD", "4.0500")));
        using var sameRuntime = Runtime(same, ("bank-key", "k"));
        using var sameSource = Source(sameRuntime);
        (await sameSource.GetFixingsAsync(["USD"], Friday, Monday)).Fixings.Should().ContainSingle();

        using var conflicting = StubHandler.Json(Body(Row(Monday, "USD", "4.05"), Row(Monday, "USD", "4.06")));
        using var conflictingRuntime = Runtime(conflicting, ("bank-key", "k"));
        using var conflictingSource = Source(conflictingRuntime);
        var read = () => conflictingSource.GetFixingsAsync(["USD"], Friday, Monday);
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*two USD rates*");
    }

    [Theory]
    [InlineData]
    [InlineData("research", "display")]
    public async Task InstanceNotEntitledForValuation_SendsNothing(params string[] uses)
    {
        using var handler = StubHandler.Json(GoodBody);
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime, instance: Bank() with { PermittedUses = uses.Length == 0 ? null : uses });

        var read = () => source.GetFixingsAsync(["USD"], Friday, Monday);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not entitled for valuation*");
        handler.Requests.Should().BeEmpty();
        source.Notes.Should().Contain("Not usable yet");
    }

    [Fact]
    public async Task FailingInstance_DoesNotAffectAnother_AndFailuresStayDistinct()
    {
        using var handler = new StubHandler(r => r.Headers.Authorization?.Parameter == "revoked"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : StubHandler.Ok(Body(Row(Monday, "USD", "4.0512"))));
        using var runtime = Runtime(handler, ("bank-key", "good"), ("old-key", "revoked"));
        using var working = Source(runtime);
        using var revoked = Source(runtime, instance: Bank("acme-bank-old", "old-key") with { Environment = "sandbox" });
        working.DisplayName.Should().Be("Bank of Acme (acme-bank)");
        revoked.DisplayName.Should().Be("Bank of Acme (acme-bank-old, sandbox)");
        using var missing = Source(runtime, instance: Bank("acme-bank-new", "absent-key"));

        var refused = () => revoked.GetFixingsAsync(["USD"], Friday, Monday);
        (await refused.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*refused the instance's credential*old-key*");
        var inactive = () => missing.GetFixingsAsync(["USD"], Friday, Monday);
        (await inactive.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not active*absent-key*");
        (await working.GetFixingsAsync(["USD"], Friday, Monday)).Fixings.Should().ContainSingle().Which.Publisher.Should().Be("acme-bank");
        handler.Requests.Select(r => r.Authorization).Should().Equal("Bearer revoked", "Bearer good");
    }

    [Fact]
    public async Task TransportFailuresAreExplicit_AndCallerCancellationPropagates()
    {
        using var down = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        using var downRuntime = Runtime(down, ("bank-key", "k"));
        using var downSource = Source(downRuntime);
        var read = () => downSource.GetFixingsAsync(["USD"], Friday, Monday);
        (await read.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.BadGateway);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hung = new StubHandler(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return StubHandler.Ok("{}");
        });
        using var hungRuntime = Runtime(hung, ("bank-key", "k"));
        using var hungSource = Source(hungRuntime);
        using var cts = new CancellationTokenSource();
        var pending = hungSource.GetFixingsAsync(["USD"], Friday, Monday, cts.Token);
        await started.Task;
        await cts.CancelAsync();
        var cancelled = () => pending;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task RevisionIsRetainedBeforeFixingsAreReturned_AndSurvivesRemovalOfTheInstance()
    {
        var root = Directory.CreateTempSubdirectory("meridian-fx-fixings-");
        try
        {
            using var handler = StubHandler.Json(Body(Row(Monday, "USD", "4.0512")));
            using var runtime = RuntimeWith(handler, new FileDeclarativeConnectorEvidenceStore(root.FullName));
            using var source = Source(runtime);

            var fixing = (await source.GetFixingsAsync(["USD"], Friday, Monday)).Fixings.Single();

            var reopened = new FileDeclarativeConnectorEvidenceStore(root.FullName);
            var record = (await reopened.GetRevisionsAsync("acme-bank")).Single();
            fixing.SeriesKey.Should().Be($"acme-bank@{record.InstanceRevision} USD/PLN");
            DeclarativeConnectorEvidence.IsIntact(record).Should().BeTrue();
            record.Definition.Should().Contain("basePerCurrency");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnretainableRevision_ReturnsNoFixings()
    {
        var store = Substitute.For<IDeclarativeConnectorEvidenceStore>();
        store.RetainRevisionAsync(Arg.Any<DeclarativeConnectorRevisionRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("disk full")));
        using var handler = StubHandler.Json(Body(Row(Monday, "USD", "4.0512")));
        using var runtime = RuntimeWith(handler, store);
        using var source = Source(runtime);

        var read = () => source.GetFixingsAsync(["USD"], Friday, Monday);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not retain*nothing was returned*");
    }

    [Fact]
    public async Task FixingsOnlyInstance_NeverBecomesAPriceSource()
    {
        using var handler = StubHandler.Json(GoodBody);
        using var runtime = Runtime(handler, ("bank-key", "k"), ("acme-api-key", "k"));

        var (providers, report) = runtime.CreateProviders([Bank(), Instance("acme-bars")],
            readDefinition: Definitions(("bank.json", BankDefinition), ("acme.json", AcmeDefinition)));

        providers.Select(p => p.Name).Should().Equal("acme-bars");
        report.Failures.Should().BeEmpty();
        var decision = HistoricalSourceResolver.Resolve(new HistoricalSourceRequirement("AAPL", Friday, Monday, null, null, HistoricalDataUse.Research), runtime.DescribeCandidates(report));
        decision.EligibleInOrder.Should().Equal("acme-bars");
        decision.Evaluations.Single(e => e.SourceId == "acme-bank").Findings.Should().Contain(f => f.Detail.Contains("no historical-bar capability"));
        using var instance = runtime.Activate(report.Instances.Single(d => d.Provenance.InstanceId == "acme-bank"), out _);
        var bars = () => instance!.GetDailyBarsAsync("AAPL", Friday, Monday);
        await bars.Should().ThrowAsync<NotSupportedException>();
        handler.Requests.Should().BeEmpty();
        foreach (var provider in providers)
            provider.Dispose();
    }

    [Fact]
    public async Task BarsAndFixingsOfOneInstance_ShareItsRequestBudget()
    {
        var fixings = System.Text.Json.Nodes.JsonNode.Parse(BankDefinition)!["fxFixings"]!.ToJsonString();
        var both = AcmeDefinition
            .Replace("\"requests\": 1000, \"windowSeconds\": 60", "\"requests\": 1, \"windowSeconds\": 3600, \"scope\": \"instance\"")
            .Replace("\"historicalBars\": {", $"\"fxFixings\": {fixings}, \"historicalBars\": {{");
        using var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        using var source = Source(runtime, both);
        using var bars = runtime.CreateProviders([Bank()], readDefinition: Definitions(("bank.json", both))).Providers.Single();

        (await bars.GetDailyBarsAsync("AAPL", new(2026, 1, 5), new(2026, 1, 6))).Should().HaveCount(2);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var throttled = () => source.GetFixingsAsync(["USD"], Friday, Monday, cts.Token);

        await throttled.Should().ThrowAsync<OperationCanceledException>("the vendor grants one allowance per instance");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public void HostProviderComposition_RegistersThePublisher_AndDisablingItRemovesIt()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, BankDefinition);
            string[] Publishers(bool enabled)
            {
                var config = new AppConfig { Backfill = new BackfillConfig { DeclarativeConnectors = [Bank() with { DefinitionPath = file, Enabled = enabled }] } };
                var services = new ServiceCollection();
                services.AddProviderServices(config, _ => config);
                using var provider = services.BuildServiceProvider();
                return provider.GetServices<IReferenceFxFixingSource>().Select(s => s.Name).ToArray();
            }

            Publishers(enabled: true).Should().Equal("acme-bank");
            Publishers(enabled: false).Should().BeEmpty();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void HundredPublishers_RegisterWithoutReadingSecretsOrConnecting()
    {
        var instances = Enumerable.Range(0, 100).Select(i => Bank($"bank-{i:000}")).ToArray();
        var services = new ServiceCollection();
        var secrets = Substitute.For<IDeclarativeConnectorSecretResolver>();
        using var handler = new StubHandler(_ => throw new InvalidOperationException("No publisher is contacted."));
        using var runtime = new DeclarativeConnectorRuntime(secrets, _ => handler);
        services.AddSingleton(runtime);

        ProviderServiceExtensions.AddDeclarativeReferenceFxSources(services,
            new AppConfig { Backfill = new BackfillConfig { DeclarativeConnectors = instances } },
            readDefinition: Definitions(("bank.json", BankDefinition)));
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IReferenceFxFixingSource>().Select(s => s.Name).Distinct().Should().HaveCount(100);
        secrets.DidNotReceive().Resolve(Arg.Any<string>());
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"quotation\": \"basePerCurrency\", ", "", "undeclared-quotation")]
    [InlineData("\"publishedFixing\"", "\"midQuote\"", "unsupported-value")]
    [InlineData("\"baseCurrency\": \"PLN\"", "\"baseCurrency\": \"ZLOTY\"", "required")]
    [InlineData("\"baseCurrency\": \"PLN\"", "\"baseCurrency\": \"ZAr\"", "unsupported-minor-unit")]
    [InlineData("\"to\": \"{{endDate}}\", ", "", "unbounded-request")]
    [InlineData("\"codes\": \"{{currencies}}\"", "\"codes\": \"{{symbol}}\"", "unknown-placeholder")]
    [InlineData("\"codes\": \"{{currencies}}\"", "\"codes\": \"{{currencies}}\", \"one\": \"{{currency}}\"", "ambiguous-placeholder")]
    [InlineData("\"rate\": \"$.mid\"", "\"rate\": \"$.mid\", \"rates\": { \"USD\": \"$.usd\" }", "ambiguous-layout")]
    [InlineData("\"currency\": \"$.code\", ", "", "required")]
    [InlineData("basePerCurrency", "currencyPerBase", "not-applicable")]
    [InlineData("\"path\": \"/v1/fixings\"", "\"path\": \"//evil.example/fixings\"", "invalid-path")]
    [InlineData("\"path\": \"/v1/fixings\"", "\"method\": \"POST\", \"path\": \"/v1/fixings\"", "unsupported-value")]
    [InlineData("\"path\": \"/v1/fixings\"", "\"transferFunds\": true, \"path\": \"/v1/fixings\"", "malformed-document")]
    [InlineData("\"connectorId\": \"bank-of-acme\"", "\"connectorId\": \"ecb\"", "reserved-identifier")]
    [InlineData("\"maxWindowDays\": 93", "\"maxWindowDays\": 5", "out-of-range")]
    public void DefinitionThatLeavesMeaningOrBoundsOpen_IsRefused(string find, string replace, string code)
    {
        BankDefinition.Should().Contain(find);

        var result = DeclarativeConnectorDocument.Parse(BankDefinition.Replace(find, replace));

        result.IsValid.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == code);
    }

    [Fact]
    public void ExistingBarDefinition_KeepsItsRevision_AndADefinitionWithNoCapabilityIsRefused()
    {
        var bars = DeclarativeConnectorDocument.Parse(AcmeDefinition);
        DeclarativeConnectorDocument.Export(bars.Definition!).Should().NotContain("fxFixings", "receipts cite the digest of this export");
        bars.Spec!.Capabilities.Should().Equal("historicalBars");

        var none = DeclarativeConnectorDocument.Validate(bars.Definition! with { HistoricalBars = null });
        none.Diagnostics.Should().ContainSingle().Which.Message.Should().Contain("at least one of");
    }

    [Fact]
    public async Task Preview_ShowsWhatSampleResponsesWouldAdmit_WithoutRegisteringOrRevealingTheCredential()
    {
        var admitted = await DeclarativeConnectorPreview.RunAsync(new(BankDefinition, null, Friday, Monday, [GoodBody], ["USD", "JPY"]));
        admitted.Outcome.Should().Be("complete");
        admitted.FxFixings!.Fixings.Should().HaveCount(4);
        admitted.Requests!.Single().CredentialAttached.Should().BeTrue();

        var refused = await DeclarativeConnectorPreview.RunAsync(new(BankDefinition, null, Friday, Monday, [Body(Row(Monday, "USD", "0"))], ["USD"]));
        refused.Outcome.Should().Be("rejected");
        refused.Error.Should().Contain("not a positive number");

        var wrongCapability = await DeclarativeConnectorPreview.RunAsync(new(BankDefinition, "AAPL", Friday, Monday, [GoodBody]));
        wrongCapability.Valid.Should().BeFalse();
        wrongCapability.Diagnostics.Should().ContainSingle(d => d.Code == "capability-not-declared");
    }

    private static DeclarativeConnectorRuntime RuntimeWith(StubHandler handler, IDeclarativeConnectorEvidenceStore store)
        => new(new DictionarySecretResolver(new Dictionary<string, string> { ["bank-key"] = "k" }), _ => handler, enableResilience: false, evidence: store);
}
