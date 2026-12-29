using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Alpaca;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class ProviderScenarioValidationTests
{
    [Fact]
    public async Task ConfigurationAuthoredScenario_ActualAlpacaAdapter_PreservesBothIndependentPrices()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "provider-simulation", "alpaca-daily.v1.json");
        var scenario = ProviderScenario.Parse(await File.ReadAllTextAsync(path));
        using var simulation = new ProviderSimulation(scenario);
        using var client = simulation.CreateClient();
        using var provider = new AlpacaHistoricalDataProvider("synthetic-config-key", "synthetic-config-secret", adjustment: "raw", httpClient: client);
        var bars = await provider.GetDailyBarsAsync("ZZSYN-CONFIG", new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3));
        bars.Select(b => b.Close).Should().Equal(101m, 102m);
        bars.Select(b => b.Volume).Should().Equal(1000L, 1200L);
        bars.Should().OnlyContain(b => b.PriceBasis == HistoricalPriceBasis.Raw);
        OfflineProviderCertification.Check(scenario.Id, simulation, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    private static ProviderScenario Fixture() => new("schema-contract", 1, "provider.example",
        [new("GET", "/bars", 200, "{}", Query: new Dictionary<string, string>
        { ["start"] = "2026-03-02", ["end"] = "2026-03-03", ["feed"] = "iex" },
        Headers: new Dictionary<string, string> { ["X-Synthetic-Key"] = "synthetic-only" })], Seed: 421);

    [Fact]
    public void ScenarioJson_RoundTrips_AndCanonicalizesDictionaryOrder()
    {
        var scenario = Fixture();
        ProviderScenario.Parse(scenario.Serialize()).Digest.Should().Be(scenario.Digest);
        var reversed = scenario with
        {
            Steps = [scenario.Steps[0] with
        { Query = scenario.Steps[0].Query!.Reverse().ToDictionary(p => p.Key, p => p.Value) }]
        };
        reversed.Digest.Should().Be(scenario.Digest);
        (scenario with { Seed = 422 }).Digest.Should().NotBe(scenario.Digest);
        (scenario with { ClockUtc = scenario.EffectiveClock.AddTicks(1) }).Digest.Should().NotBe(scenario.Digest);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("bad-fault")]
    [InlineData("null-steps")]
    public void ScenarioJson_InvalidConfiguration_IsRefusedBeforeHosting(string defect)
    {
        var json = Fixture().Serialize();
        json = defect switch
        {
            "unknown" => json.Insert(1, "\"ArbitraryCode\":\"execute\","),
            "duplicate" => json.Insert(1, "\"Id\":\"spoofed\","),
            "bad-fault" => json.Replace("\"None\"", "\"ExecuteShell\"", StringComparison.Ordinal),
            _ => "{\"Id\":\"null\",\"Version\":1,\"Host\":\"provider.example\",\"Steps\":null}"
        };
        var parse = () => ProviderScenario.Parse(json);
        parse.Should().Throw<Exception>().Where(e => e is JsonException || e is InvalidDataException || e is ArgumentException);
    }

    [Fact]
    public async Task ScenarioSnapshot_MutatingCallerInputs_DoesNotChangeExecutedContract()
    {
        var query = new Dictionary<string, string> { ["feed"] = "iex" };
        var steps = new List<SimulationStep> { new("GET", "/bars", 200, "{}", Query: query) };
        using var simulation = new ProviderSimulation(new("frozen", 1, "provider.example", steps));
        var digest = simulation.ScenarioDigest;
        query["feed"] = "sip";
        steps.Clear();
        using var client = simulation.CreateClient();
        await client.GetStringAsync("https://provider.example/bars?feed=iex");
        simulation.Complete.Should().BeTrue();
        simulation.ScenarioDigest.Should().Be(digest);
    }

    [Theory]
    [InlineData("start=2026-03-02&end=2026-03-03&feed=iex", true, true)]
    [InlineData("start=2026-03-01&end=2026-03-03&feed=iex", true, false)]
    [InlineData("start=2026-03-02&end=2026-03-03&feed=sip", true, false)]
    [InlineData("start=2026-03-02&end=2026-03-03&feed=iex", false, false)]
    public async Task FullRequestContract_WrongDateFeedOrAuthentication_CannotCertify(string query, bool authenticate, bool pass)
    {
        using var simulation = new ProviderSimulation(Fixture());
        using var client = simulation.CreateClient();
        if (authenticate)
            client.DefaultRequestHeaders.Add("X-Synthetic-Key", "synthetic-only");
        using var response = await client.GetAsync("https://provider.example/bars?" + query);
        response.IsSuccessStatusCode.Should().Be(pass);
        simulation.Complete.Should().Be(pass);
    }

    [Theory]
    [InlineData("http://provider.example/bars")]
    [InlineData("https://provider.example:444/bars")]
    [InlineData("https://name@provider.example/bars")]
    [InlineData("https://other.example/bars")]
    [InlineData("https://127.0.0.1/bars")]
    [InlineData("https://provider.example/__admin/mappings")]
    public async Task UnapprovedDestination_IsBlockedBeforeAnyRequest(string destination)
    {
        using var simulation = new ProviderSimulation(Fixture());
        using var client = simulation.CreateClient();
        await FluentActions.Awaiting(() => client.GetAsync(destination)).Should().ThrowAsync<HttpRequestException>();
        simulation.Attempts.Should().Be(0);
        simulation.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task RepeatedAuthenticationHeader_CannotCertify()
    {
        using var simulation = new ProviderSimulation(Fixture());
        using var client = simulation.CreateClient();
        client.DefaultRequestHeaders.Add("X-Synthetic-Key", new[] { "synthetic-only", "conflicting-key" });
        await FluentActions.Awaiting(() => client.GetAsync("https://provider.example/bars?start=2026-03-02&end=2026-03-03&feed=iex"))
            .Should().ThrowAsync<HttpRequestException>();
        simulation.Matched.Should().Be(0);
        simulation.Complete.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaseInsensitiveDuplicateHeaderDefinition_IsRefused(bool response)
    {
        var duplicate = new Dictionary<string, string> { ["X-Synthetic-Key"] = "one", ["x-synthetic-key"] = "two" };
        var step = Fixture().Steps[0];
        var scenario = Fixture() with { Steps = [response ? step with { ResponseHeaders = duplicate } : step with { Headers = duplicate }] };
        var validate = () => scenario.Validate();
        validate.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task UnexpectedRedirect_IsObservedWithoutFollowingLocation()
    {
        using var simulation = new ProviderSimulation(new("redirect", 1, "provider.example",
            [new("GET", "/prices", 302, "", ResponseHeaders: new Dictionary<string, string> { ["Location"] = "https://unapproved.example/capture" })]));
        using var client = simulation.CreateClient();
        using var response = await client.GetAsync("https://provider.example/prices");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        simulation.Attempts.Should().Be(1);
        simulation.Complete.Should().BeTrue("the scenario expects the response, not its acceptance as financial data");
    }

    [Fact]
    public async Task LostAcknowledgment_AdvancesServerState_RecoveryUsesOriginalIdentity()
    {
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        using var simulation = new ProviderSimulation(new("lost-acknowledgment", 1, "broker.example",
            [new("POST", "/orders", 201, "{\"id\":\"synthetic-order\"}",
                Fault: SimulationTransportFault.TimeoutAfterResponse, AdvanceClockTicks: TimeSpan.FromSeconds(1).Ticks),
             new("GET", "/orders/by-client", 200, "{\"id\":\"synthetic-order\",\"status\":\"accepted\"}", "client_id", "synthetic-client")], ClockUtc: start));
        using var client = simulation.CreateClient();
        using var content = new StringContent("{}");
        var failure = await FluentActions.Awaiting(() => client.PostAsync("https://broker.example/orders", content))
            .Should().ThrowAsync<TaskCanceledException>();
        failure.WithInnerException<TimeoutException>();
        (await client.GetStringAsync("https://broker.example/orders/by-client?client_id=synthetic-client")).Should().Contain("synthetic-order");
        simulation.Clock.GetUtcNow().Should().Be(start.AddSeconds(1));
        simulation.Matched.Should().Be(2);
        simulation.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task ReusedFirstPageAfterCompletion_IsRejectedByRequestBudget()
    {
        using var simulation = new ProviderSimulation(new("exhausted", 1, "provider.example", [new("GET", "/one", 200, "{}")]));
        using var client = simulation.CreateClient();
        await client.GetStringAsync("https://provider.example/one");
        await FluentActions.Awaiting(() => client.GetStringAsync("https://provider.example/one")).Should().ThrowAsync<HttpRequestException>();
        simulation.Complete.Should().BeFalse();
    }
}
