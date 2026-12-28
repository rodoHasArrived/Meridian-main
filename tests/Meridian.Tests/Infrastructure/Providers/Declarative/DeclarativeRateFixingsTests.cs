using System.Net;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// A rate publisher Meridian has never seen supplies interest-rate fixings through configuration
/// alone. Expected fractions were worked by hand: 4.7031% is 0.047031, 470.31 basis points is
/// 0.047031, and -0.58% is -0.0058.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeclarativeRateFixingsTests
{
    private static readonly DateOnly Friday = new(2026, 11, 27);
    private static readonly DateOnly Monday = new(2026, 11, 30);

    /// <summary>A central bank that publishes its own overnight rates, one request per series.</summary>
    private const string BankDefinition = """
        {
          "schemaVersion": 1,
          "connectorId": "bank-of-acme-rates",
          "displayName": "Bank of Acme Rates",
          "connectorVersion": "1.0.0",
          "transport": "rest",
          "baseUrl": "https://rates.acme.example",
          "authentication": { "type": "bearer", "secretReference": "bank-key" },
          "rateLimit": { "requests": 1000, "windowSeconds": 60, "maxConcurrentRequests": 4 },
          "rateFixings": {
            "path": "/v1/series/{{series}}",
            "query": { "from": "{{startDate}}", "to": "{{endDate}}" },
            "rowsPath": "$.observations",
            "fields": { "date": "$.date", "value": "$.rate", "series": "$.code" },
            "series": {
              "SONIA": { "code": "IUDSOIA", "unit": "percent", "currency": "GBP", "description": "Sterling Overnight Index Average" },
              "ACMEON": { "unit": "basisPoints", "currency": "GBP", "description": "Acme overnight rate" },
              "ACMEFRAC": { "unit": "fraction", "currency": "EUR", "description": "Acme euro overnight rate" }
            },
            "semantics": {
              "observation": "publishedFixing", "authority": "administrator", "dateMeaning": "effectiveDate",
              "publicationLagBusinessDays": 1, "description": "Published 09:00 London", "maxWindowDays": 93
            }
          }
        }
        """;

    private static string Row(DateOnly date, string rate, string code = "IUDSOIA")
        => $$"""{"date":"{{date:yyyy-MM-dd}}","code":"{{code}}","rate":{{rate}}}""";

    private static string Body(params string[] rows) => $$"""{"observations":[{{string.Join(",", rows)}}]}""";

    private static DeclarativeConnectorInstanceConfig Bank(string id = "acme-rates", string? secret = null, params string[] uses)
        => Instance(id, secret, definitionPath: "rates.json") with { PermittedUses = uses.Length == 0 ? ["valuation"] : uses };

    private static DeclarativeReferenceRateSource Source(
        DeclarativeConnectorRuntime runtime, string definition = BankDefinition, DeclarativeConnectorInstanceConfig? instance = null)
    {
        var report = runtime.Discover([instance ?? Bank()], Definitions(("rates.json", definition)));
        report.Failures.Should().BeEmpty();
        return new DeclarativeReferenceRateSource(report.Instances.Single(), runtime);
    }

    private static string AsDistributor(string definition) => definition.Replace("\"authority\": \"administrator\"", "\"authority\": \"distributor\"");

    [Fact]
    public async Task BankOfCanadaValet_AdmitsTheShippedCorraDefinitionWithoutCredentialsOrAssumedDates()
    {
        var file = new DirectoryInfo(AppContext.BaseDirectory);
        while (file is not null && !File.Exists(Path.Combine(file.FullName, "Meridian.sln")))
            file = file.Parent;
        var definition = await File.ReadAllTextAsync(Path.Combine(file!.FullName, "config", "connectors", "bank-of-canada-corra.json"));
        using var handler = StubHandler.Json("""
            {"observations":[{"d":"2026-11-27","CORRA":{"v":"2.3145"},"OTHER":{"v":"7.0"}},
                             {"d":"2026-11-30","CORRA":{"v":"0.0000"}}]}
            """);
        using var runtime = Runtime(handler);
        using var source = Source(runtime, definition, Bank("cad-overnight"));
        handler.Requests.Should().BeEmpty();
        source.RequiresCredential.Should().BeFalse();
        source.IsPublisherOfRecord.Should().BeTrue();
        var observations = await source.GetRateObservationsAsync("CORRA", Friday, Monday);
        observations.Select(o => (o.ObservationDate, o.Value)).Should().Equal((Friday, 2.3145m), (Monday, 0m));
        observations.Should().OnlyContain(o => o.SeriesId == "CORRA" && o.Unit == SecurityRateUnit.Percent && o.Currency == "CAD"
            && o.Kind == SecurityRateObservationKind.ObservedFixing && o.PublishedAt == null);
        var request = handler.Requests.Single();
        request.Authorization.Should().BeNullOrEmpty();
        request.Uri.ToString().Should().Be(
            "https://www.bankofcanada.ca/valet/observations/CORRA/json?start_date=2026-11-27&end_date=2026-11-30");
    }

    [Fact]
    public async Task UnknownPublisher_ConfiguredOnly_IsARateSource_WithDeclaredUnitCurrencyAndTraceableRevision()
    {
        using var handler = StubHandler.Json(Body(Row(Friday, "4.7031"), Row(Monday, "4.7025")));
        var services = new ServiceCollection();
        services.AddSingleton(Runtime(handler, ("bank-key", "s3cret-value")));
        var config = new AppConfig { Backfill = new BackfillConfig { DeclarativeConnectors = [Bank(), Instance("acme-bars")] } };

        ProviderServiceExtensions.AddDeclarativeReferenceRateSources(services, config,
            readDefinition: Definitions(("rates.json", BankDefinition), ("acme.json", AcmeDefinition))).Should().Equal("acme-rates");
        await using var provider = services.BuildServiceProvider();
        var source = provider.GetServices<ISecurityRateObservationProvider>().Single();
        handler.Requests.Should().BeEmpty("registration contacts nothing");

        var observations = await source.GetRateObservationsAsync("sonia", Friday, Monday);

        observations.Select(static o => (o.ObservationDate, o.Value, o.OriginalValue)).Should().Equal(
            (Friday, 4.7031m, "4.7031"), (Monday, 4.7025m, "4.7025"));
        var revision = provider.GetRequiredService<DeclarativeConnectorRuntime>()
            .Discover([Bank()], Definitions(("rates.json", BankDefinition))).Instances.Single().Provenance.InstanceRevision;
        observations.Should().OnlyContain(o => o.Provider == "acme-rates" && o.SeriesId == "SONIA" && o.Unit == SecurityRateUnit.Percent
            && o.SourceUnits == "Percent" && o.Currency == "GBP" && o.Kind == SecurityRateObservationKind.ObservedFixing
            && o.PublishedAt == null && o.Transformation == $"none (publisher value as published); acme-rates@{revision}");
        var request = handler.Requests.Single();
        request.Uri.ToString().Should().Be("https://rates.acme.example/v1/series/IUDSOIA?from=2026-11-27&to=2026-11-30");
        request.Authorization.Should().Be("Bearer s3cret-value");
        observations.Should().OnlyContain(o => !o.Transformation.Contains("s3cret-value"));

        var descriptor = (IReferenceRateSourceDescriptor)source;
        descriptor.Series.Should().BeEquivalentTo(new[]
        {
            new ReferenceRateSeriesDto("ACMEFRAC", "Acme euro overnight rate", "Fraction", "EUR"),
            new ReferenceRateSeriesDto("ACMEON", "Acme overnight rate", "Basis points", "GBP"),
            new ReferenceRateSeriesDto("SONIA", "Sterling Overnight Index Average", "Percent", "GBP")
        }, static options => options.WithStrictOrdering());
        descriptor.Notes.Should().Contain("publisher of record").And.Contain("one business day after");
    }

    [Theory]
    [InlineData("SONIA", "IUDSOIA", "4.7031", "0.047031")]
    [InlineData("ACMEON", "ACMEON", "470.31", "0.047031")]
    [InlineData("ACMEFRAC", "ACMEFRAC", "0.047031", "0.047031")]
    [InlineData("SONIA", "IUDSOIA", "-0.58", "-0.0058")]
    [InlineData("SONIA", "IUDSOIA", "0", "0")]
    public async Task DeclaredUnit_DecidesTheRate_AndIsNeverGuessedFromItsSize(string series, string code, string published, string fraction)
    {
        using var handler = StubHandler.Json(Body(Row(Monday, published, code)));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var observation = (await source.GetRateObservationsAsync(series, Friday, Monday)).Single();

        Meridian.Contracts.SecurityMaster.RateUnitNormalizer.ToFractionOrNull(observation.Value, observation.Unit)
            .Should().Be(decimal.Parse(fraction, System.Globalization.CultureInfo.InvariantCulture));
        observation.OriginalValue.Should().Be(published, "the publisher's own text is retained");
    }

    [Fact]
    public async Task DateThePublisherDidNotFix_IsAbsent_NeverZero_AndNeverCarriedForward()
    {
        var saturday = Friday.AddDays(1);
        using var handler = StubHandler.Json(Body(Row(Friday, "4.7031"), Row(saturday, "null"), Row(Monday, "\"4.7025\"")));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);
        using var direct = runtime.Activate(runtime.Discover([Bank()], Definitions(("rates.json", BankDefinition))).Instances.Single(), out _)!;

        var observations = await source.GetRateObservationsAsync("SONIA", Friday, Monday);
        var batch = await direct.GetRateFixingsAsync("SONIA", Friday, Monday);

        observations.Select(static o => o.ObservationDate).Should().Equal(Friday, Monday);
        batch.UnfixedDates.Should().Be(1, "an explicit null is counted as a date without a fixing");
        batch.ResponseSha256.Should().HaveLength(64);
    }

    [Theory]
    [InlineData("\"n/a\"", "IUDSOIA", "is not a number")]
    [InlineData("\"4,70\"", "IUDSOIA", "is not a number")]
    [InlineData("{}", "IUDSOIA", "is not a number")]
    [InlineData("true", "IUDSOIA", "is not a number")]
    [InlineData("4.70", "OTHER", "is not IUDSOIA, the series requested")]
    public async Task UntrustworthyRow_RefusesTheWholeResponse(string rate, string code, string reason)
    {
        using var handler = StubHandler.Json(Body(Row(Friday, "4.7031"), Row(Monday, rate, code)));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var read = () => source.GetRateObservationsAsync("SONIA", Friday, Monday);

        (await read.Should().ThrowAsync<InvalidDataException>()).WithMessage($"*{reason}*Nothing was accepted*");
    }

    [Theory]
    [InlineData("""{"observations":[{"code":"IUDSOIA","rate":4.7}]}""", "no date")]
    [InlineData("""{"observations":[{"date":"30/11/2026","code":"IUDSOIA","rate":4.7}]}""", "no date")]
    [InlineData("""{"observations":[{"date":"2026-11-30","code":"IUDSOIA"}]}""", "no rate")]
    [InlineData("""{"data":[]}""", "no array")]
    [InlineData("<html>maintenance</html>", "not valid JSON")]
    public async Task ChangedResponseShape_IsRefused_NotReadAsNoFixings(string body, string reason)
    {
        using var handler = StubHandler.Json(body);
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var read = () => source.GetRateObservationsAsync("SONIA", Friday, Monday);

        (await read.Should().ThrowAsync<InvalidDataException>()).WithMessage($"*{reason}*");
    }

    [Fact]
    public async Task RepeatedRow_Collapses_ButTwoRatesOrARateAndANullForOneDateAreRefused()
    {
        using var same = StubHandler.Json(Body(Row(Monday, "4.70"), Row(Monday, "4.7000")));
        using var sameRuntime = Runtime(same, ("bank-key", "k"));
        using var sameSource = Source(sameRuntime);
        (await sameSource.GetRateObservationsAsync("SONIA", Friday, Monday)).Should().ContainSingle();

        foreach (var (second, reason) in new[] { ("4.71", "*two SONIA rates*"), ("null", "*both as a rate and as not fixed*") })
        {
            using var conflicting = StubHandler.Json(Body(Row(Monday, "4.70"), Row(Monday, second)));
            using var conflictingRuntime = Runtime(conflicting, ("bank-key", "k"));
            using var conflictingSource = Source(conflictingRuntime);
            var read = () => conflictingSource.GetRateObservationsAsync("SONIA", Friday, Monday);
            await read.Should().ThrowAsync<InvalidDataException>().WithMessage(reason);
        }
    }

    [Fact]
    public async Task RowsOutsideTheWindowAreIgnored_AndAFutureDatedRateIsRefused()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        using var handler = StubHandler.Json(Body(Row(Friday.AddDays(-7), "4.60"), Row(Monday, "4.70"), Row(Monday.AddDays(3), "4.80")));
        using var runtime = new DeclarativeConnectorRuntime(
            new DictionarySecretResolver(new Dictionary<string, string> { ["bank-key"] = "k" }), _ => handler, timeProvider: clock, enableResilience: false);
        using var source = Source(runtime);

        (await source.GetRateObservationsAsync("SONIA", Friday, Monday)).Should().ContainSingle().Which.Value.Should().Be(4.70m);
        var read = () => source.GetRateObservationsAsync("SONIA", Friday, Monday.AddDays(5));
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*in the future*");
    }

    [Fact]
    public async Task UndeclaredSeriesOrOversizedWindow_IsRefusedBeforeAnythingIsSent()
    {
        using var handler = StubHandler.Json(Body());
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);

        var unknown = () => source.GetRateObservationsAsync("LIBOR", Friday, Monday);
        (await unknown.Should().ThrowAsync<ArgumentException>()).WithMessage("*declares no series named 'LIBOR'*ACMEFRAC, ACMEON, SONIA*");
        var wide = () => source.GetRateObservationsAsync("SONIA", Monday.AddDays(-94), Monday);
        (await wide.Should().ThrowAsync<ArgumentException>()).WithMessage("*at most 93 days*");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData]
    [InlineData("research", "display")]
    public async Task InstanceNotEntitledForValuation_SendsNothing(params string[] uses)
    {
        using var handler = StubHandler.Json(Body(Row(Monday, "4.70")));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime, instance: Bank() with { PermittedUses = uses.Length == 0 ? null : uses });

        var read = () => source.GetRateObservationsAsync("SONIA", Friday, Monday);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not entitled for valuation*");
        handler.Requests.Should().BeEmpty();
        source.Notes.Should().Contain("Not usable yet");
    }

    [Fact]
    public async Task FailingInstance_DoesNotAffectAnother_AndFailuresStayDistinct()
    {
        using var handler = new StubHandler(r => r.Headers.Authorization?.Parameter == "revoked"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : StubHandler.Ok(Body(Row(Monday, "4.70"))));
        using var runtime = Runtime(handler, ("bank-key", "good"), ("old-key", "revoked"));
        using var working = Source(runtime);
        using var revoked = Source(runtime, instance: Bank("acme-rates-old", "old-key") with { Environment = "sandbox" });
        revoked.DisplayName.Should().Be("Bank of Acme Rates (acme-rates-old, sandbox)");
        using var missing = Source(runtime, instance: Bank("acme-rates-new", "absent-key"));

        var refused = () => revoked.GetRateObservationsAsync("SONIA", Friday, Monday);
        (await refused.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*refused the instance's credential*old-key*");
        var inactive = () => missing.GetRateObservationsAsync("SONIA", Friday, Monday);
        (await inactive.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not active*absent-key*");
        (await working.GetRateObservationsAsync("SONIA", Friday, Monday)).Should().ContainSingle().Which.Provider.Should().Be("acme-rates");
    }

    [Fact]
    public async Task TransportFailuresAreExplicit_AndCallerCancellationPropagates()
    {
        using var down = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        using var downRuntime = Runtime(down, ("bank-key", "k"));
        using var downSource = Source(downRuntime);
        var read = () => downSource.GetRateObservationsAsync("SONIA", Friday, Monday);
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
        var pending = hungSource.GetRateObservationsAsync("SONIA", Friday, Monday, cts.Token);
        await started.Task;
        await cts.CancelAsync();
        var cancelled = () => pending;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task RevisionIsRetainedBeforeFixingsAreReturned_AndAnUnretainableOneReturnsNothing()
    {
        var root = Directory.CreateTempSubdirectory("meridian-rate-fixings-");
        try
        {
            using var handler = StubHandler.Json(Body(Row(Monday, "4.7025")));
            using var runtime = RuntimeWith(handler, new FileDeclarativeConnectorEvidenceStore(root.FullName));
            using var source = Source(runtime);

            var observation = (await source.GetRateObservationsAsync("SONIA", Friday, Monday)).Single();

            var record = (await new FileDeclarativeConnectorEvidenceStore(root.FullName).GetRevisionsAsync("acme-rates")).Single();
            observation.Transformation.Should().EndWith($"acme-rates@{record.InstanceRevision}");
            DeclarativeConnectorEvidence.IsIntact(record).Should().BeTrue();
            record.Definition.Should().Contain("administrator");
        }
        finally
        {
            root.Delete(recursive: true);
        }

        var failing = Substitute.For<IDeclarativeConnectorEvidenceStore>();
        failing.RetainRevisionAsync(Arg.Any<DeclarativeConnectorRevisionRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("disk full")));
        using var failingHandler = StubHandler.Json(Body(Row(Monday, "4.7025")));
        using var failingRuntime = RuntimeWith(failingHandler, failing);
        using var failingSource = Source(failingRuntime);
        var read = () => failingSource.GetRateObservationsAsync("SONIA", Friday, Monday);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not retain*nothing was returned*");
    }

    [Fact]
    public async Task PublisherOfRecord_RecordsALoanIndexFixing_ThroughTheExistingReview_InTheDeclaredUnit()
    {
        using var handler = StubHandler.Json(Body(Row(Friday, "4.7031"), Row(Monday, "4.7025")));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime);
        var loans = new InMemoryDirectLendingService();

        var review = await PublishedIndexFixingReview.BuildAsync(loans, source, "SONIA", null, Friday, Monday);
        review.NotRecordedCount.Should().Be(2);
        (await loans.GetIndexFixingsAsync("SONIA", Friday, Monday)).Should().BeEmpty("reading the review records nothing");

        var result = await PublishedIndexFixingReview.RecordAsync(loans, source,
            new RecordPublishedIndexFixingsRequest("SONIA", "acme-rates", null, [Friday, Monday.AddDays(-1)]), "operator");

        result.Outcomes.Select(static o => o.Outcome).Should().Equal(
            RecordPublishedIndexFixingOutcome.Recorded, RecordPublishedIndexFixingOutcome.NotPublished);
        var fixing = (await loans.GetIndexFixingsAsync("SONIA", Friday, Monday)).Single();
        fixing.DeclaredRate.Should().Be(DeclaredRate.Percent(4.7031m));
        fixing.RateFraction.Should().Be(0.047031m);
        fixing.SourceRef.Should().StartWith("acme-rates:SONIA:2026-11-27 = 4.7031 Percent");
    }

    [Fact]
    public async Task DeclaredDistributor_CanBeComparedButNotRecordedAsContractual_AndNothingIsWritten()
    {
        using var handler = StubHandler.Json(Body(Row(Friday, "4.7031")));
        using var runtime = Runtime(handler, ("bank-key", "k"));
        using var source = Source(runtime, AsDistributor(BankDefinition));
        var loans = new InMemoryDirectLendingService();

        source.IsPublisherOfRecord.Should().BeFalse();
        source.Notes.Should().Contain("distributor");
        (await PublishedIndexFixingReview.BuildAsync(loans, source, "SONIA", null, Friday, Monday)).NotRecordedCount.Should().Be(1);
        var requestsAfterReview = handler.Requests.Count;

        var record = () => PublishedIndexFixingReview.RecordAsync(loans, source,
            new RecordPublishedIndexFixingsRequest("SONIA", "acme-rates", null, [Friday]), "operator");

        (await record.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*distributor*cannot be recorded as contractual*");
        (await loans.GetIndexFixingsAsync("SONIA", Friday, Monday)).Should().BeEmpty();
        handler.Requests.Should().HaveCount(requestsAfterReview, "a refused recording reads nothing");
        RateFixingAuthority.RecordingRefusal(Substitute.For<ISecurityRateObservationProvider>())
            .Should().BeNull("a source that declares nothing is left to the consumer's existing rules");
    }

    [Fact]
    public void HostProviderComposition_RegistersThePublisher_DisablingItRemovesIt_AndABuiltInNameIsRefused()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, BankDefinition);
            // Counted from the registrations: resolving every rate source would also build the
            // compiled ones, which need configuration this test does not supply.
            (int Hosted, IReadOnlyList<string> Published) Publishers(string id, bool enabled)
            {
                var config = new AppConfig { Backfill = new BackfillConfig { DeclarativeConnectors = [Bank(id) with { DefinitionPath = file, Enabled = enabled }] } };
                var services = new ServiceCollection();
                services.AddProviderServices(config, _ => config);
                return (services.Count(static d => d.ServiceType == typeof(ISecurityRateObservationProvider)),
                    ProviderServiceExtensions.AddDeclarativeReferenceRateSources(new ServiceCollection(), config));
            }

            var disabled = Publishers("acme-rates", enabled: false);
            disabled.Published.Should().BeEmpty();
            var enabled = Publishers("acme-rates", enabled: true);
            enabled.Published.Should().Equal("acme-rates");
            enabled.Hosted.Should().Be(disabled.Hosted + 1, "the host composition publishes the configured source");
            // Discovery refuses an instance that takes a built-in provider's name, so none is published under it.
            var reserved = Publishers("nyfed", enabled: true);
            reserved.Published.Should().BeEmpty();
            reserved.Hosted.Should().Be(disabled.Hosted);
            DeclarativeConnectorRuntime.Shared.Discover([Bank("nyfed") with { DefinitionPath = file }]).Failures
                .Should().ContainSingle().Which.Diagnostics.Should().Contain(d => d.Code == "reserved-identifier");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void HundredPublishers_RegisterWithoutReadingSecretsOrConnecting()
    {
        var instances = Enumerable.Range(0, 100).Select(i => Bank($"rates-{i:000}")).ToArray();
        var services = new ServiceCollection();
        var secrets = Substitute.For<IDeclarativeConnectorSecretResolver>();
        using var handler = new StubHandler(_ => throw new InvalidOperationException("No publisher is contacted."));
        using var runtime = new DeclarativeConnectorRuntime(secrets, _ => handler);
        services.AddSingleton(runtime);

        ProviderServiceExtensions.AddDeclarativeReferenceRateSources(services,
            new AppConfig { Backfill = new BackfillConfig { DeclarativeConnectors = instances } },
            readDefinition: Definitions(("rates.json", BankDefinition)));
        using var provider = services.BuildServiceProvider();

        provider.GetServices<ISecurityRateObservationProvider>().Select(s => s.Name).Distinct().Should().HaveCount(100);
        secrets.DidNotReceive().Resolve(Arg.Any<string>());
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"authority\": \"administrator\", ", "", "undeclared-authority")]
    [InlineData("\"authority\": \"administrator\"", "\"authority\": \"official\"", "undeclared-authority")]
    [InlineData("\"publishedFixing\"", "\"forecast\"", "unsupported-value")]
    [InlineData("\"effectiveDate\"", "\"publicationDate\"", "unsupported-value")]
    [InlineData("\"unit\": \"percent\", ", "", "undeclared-unit")]
    [InlineData("\"unit\": \"percent\"", "\"unit\": \"indexLevel\"", "undeclared-unit")]
    [InlineData("\"currency\": \"EUR\"", "\"currency\": \"EURO\"", "required")]
    [InlineData("\"currency\": \"EUR\"", "\"currency\": \"ZAr\"", "unsupported-minor-unit")]
    [InlineData("\"currency\": \"EUR\"", "\"currency\": \"GBp\"", "unsupported-minor-unit")]
    [InlineData("\"to\": \"{{endDate}}\"", "\"window\": \"1m\"", "unbounded-request")]
    [InlineData("/v1/series/{{series}}", "/v1/series/all", "ambiguous-request")]
    [InlineData("/v1/series/{{series}}", "/v1/series/{{symbol}}", "unknown-placeholder")]
    [InlineData("\"path\": \"/v1/series/{{series}}\"", "\"method\": \"POST\", \"path\": \"/v1/series/{{series}}\"", "unsupported-value")]
    [InlineData("\"path\": \"/v1/series/{{series}}\"", "\"recordFixing\": true, \"path\": \"/v1/series/{{series}}\"", "malformed-document")]
    [InlineData("\"code\": \"IUDSOIA\"", "\"code\": \"../admin\"", "invalid-name")]
    [InlineData("\"code\": \"IUDSOIA\"", "\"code\": \"..\"", "invalid-name")]
    [InlineData("\"code\": \"IUDSOIA\"", "\"code\": \"a..b\"", "invalid-name")]
    [InlineData("\"code\": \"IUDSOIA\"", "\"code\": \" IUDSOIA\"", "invalid-name")]
    [InlineData("\"ACMEON\":", "\"..\":", "invalid-name")]
    [InlineData("\"maxWindowDays\": 93", "\"maxWindowDays\": 400", "out-of-range")]
    [InlineData("\"publicationLagBusinessDays\": 1", "\"publicationLagBusinessDays\": 9", "out-of-range")]
    [InlineData("\"ACMEON\":", "\"sonia\":", "duplicate-series")]
    public void DefinitionThatLeavesMeaningOrBoundsOpen_IsRefused(string find, string replace, string code)
    {
        BankDefinition.Should().Contain(find);

        var result = DeclarativeConnectorDocument.Parse(BankDefinition.Replace(find, replace));

        result.IsValid.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == code);
    }

    [Fact]
    public void RatesOnlyDefinition_IsValid_DeclaresOneCapability_AndLeavesABarDefinitionsRevisionAlone()
    {
        var rates = DeclarativeConnectorDocument.Parse(BankDefinition);
        rates.IsValid.Should().BeTrue();
        rates.Spec!.Capabilities.Should().Equal("rateFixings");
        rates.Spec.RateFixings!.Series["sonia"].Code.Should().Be("IUDSOIA", "series names ignore case and keep the provider's code");
        rates.Spec.RateFixings.Series["ACMEON"].Code.Should().Be("ACMEON", "the code defaults to the series name");

        var bars = DeclarativeConnectorDocument.Parse(AcmeDefinition);
        DeclarativeConnectorDocument.Export(bars.Definition!).Should().NotContain("rateFixings", "receipts cite the digest of this export");
    }

    [Fact]
    public async Task RatesOnlyInstance_NeverBecomesAPriceSource()
    {
        using var handler = StubHandler.Json(Body(Row(Monday, "4.70")));
        using var runtime = Runtime(handler, ("bank-key", "k"));

        var (providers, report) = runtime.CreateProviders([Bank()], readDefinition: Definitions(("rates.json", BankDefinition)));

        providers.Should().BeEmpty();
        report.Instances.Should().ContainSingle();
        runtime.DescribeCandidates(report).Single().StateDetail.Should().Contain("no historical-bar capability");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Preview_ShowsWhatSampleResponsesWouldAdmit_WithoutRegisteringOrRevealingTheCredential()
    {
        var admitted = await DeclarativeConnectorPreview.RunAsync(
            new(BankDefinition, null, Friday, Monday, [Body(Row(Friday, "4.7031"), Row(Monday, "null"))], RateSeries: "SONIA"));
        admitted.Outcome.Should().Be("complete");
        admitted.Currency.Should().Be("GBP");
        admitted.RateFixings!.Observations.Should().ContainSingle().Which.Value.Should().Be(4.7031m);
        admitted.RateFixings.UnfixedDates.Should().Be(1);
        admitted.Requests!.Single().CredentialAttached.Should().BeTrue();
        admitted.Requests!.Single().Url.Should().NotContain("preview-placeholder");

        var refused = await DeclarativeConnectorPreview.RunAsync(
            new(BankDefinition, null, Friday, Monday, [Body(Row(Monday, "\"n/a\""))], RateSeries: "SONIA"));
        refused.Outcome.Should().Be("rejected");
        refused.Error.Should().Contain("is not a number");

        var wrongCapability = await DeclarativeConnectorPreview.RunAsync(
            new(AcmeDefinition, null, Friday, Monday, [GoodPage], RateSeries: "SONIA"));
        wrongCapability.Valid.Should().BeFalse();
        wrongCapability.Diagnostics.Should().ContainSingle(d => d.Code == "capability-not-declared");
    }

    private static DeclarativeConnectorRuntime RuntimeWith(StubHandler handler, IDeclarativeConnectorEvidenceStore store)
        => new(new DictionarySecretResolver(new Dictionary<string, string> { ["bank-key"] = "k" }), _ => handler, enableResilience: false, evidence: store);
}
