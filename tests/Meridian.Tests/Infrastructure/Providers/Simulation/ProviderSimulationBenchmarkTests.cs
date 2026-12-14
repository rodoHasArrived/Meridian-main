using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Tests.Infrastructure.Providers.Conformance;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>Matched scenarios against the same real adapter. Timing is observational, not a gate;
/// contract outcome and request counts must agree. No vendor connections or credentials.</summary>
[Trait("Category", "Unit")]
public sealed class ProviderSimulationBenchmarkTests
{
    private const string Symbol = "ZZSYN1";
    private const string Path = "/v2/stocks/ZZSYN1/bars";
    private static readonly DateOnly Session = new(2026, 11, 5);
    private const string First = """{"symbol":"ZZSYN1","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":10,"v":100}],"next_page_token":"next"}""";
    private const string Identical = """{"symbol":"ZZSYN1","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":10,"v":100}],"next_page_token":null}""";
    private const string Conflict = """{"symbol":"ZZSYN1","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":11,"v":100}],"next_page_token":null}""";
    private const string Drift = """{"symbol":"ZZSYN1","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"close":10,"v":100}],"next_page_token":null}""";

    private sealed record Result(string Outcome, int Bars, int Requests);
    private sealed record Sample(string Case, string Transport, int Repeat, double Milliseconds, Result Observed, string ScenarioDigest);

    private static async Task<(string Outcome, int Bars)> Observe(HttpClient client)
    {
        using var provider = new AlpacaHistoricalDataProvider("synthetic-key", "synthetic-secret",
            adjustment: "raw", httpClient: client);
        try
        {
            var bars = await provider.GetAdjustedDailyBarsAsync(Symbol, Session, Session);
            return ("admitted", bars.Count);
        }
        catch (AlpacaHistoricalAdmissionException ex) { return (ex.Rejection.ToString(), 0); }
    }

    // AUTHORING_BASELINE_START
    private static async Task<Result> Scripted(ProviderScenario scenario)
    {
        using var transport = new ScriptedProviderTransport();
        var index = 0;
        transport.Script((request, _) =>
        {
            if (index >= scenario.Steps.Count)
                throw new InvalidOperationException("Unexpected request.");
            var step = scenario.Steps[index++];
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.AbsolutePath.Should().Be(step.Path);
            if (step.QueryName != null)
                HttpUtility.ParseQueryString(request.RequestUri.Query)[step.QueryName].Should().Be(step.QueryValue);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)step.Status)
            { Content = new StringContent(step.Body, Encoding.UTF8, "application/json") });
        });
        using var client = new HttpClient(transport);
        var observed = await Observe(client);
        index.Should().Be(scenario.Steps.Count);
        return new(observed.Outcome, observed.Bars, index);
    }
    // AUTHORING_BASELINE_END

    // AUTHORING_WIREMOCK_START
    private static async Task<Result> WireMock(ProviderScenario scenario)
    {
        using var simulation = new ProviderSimulation(scenario);
        using var client = simulation.CreateClient();
        var observed = await Observe(client);
        simulation.Complete.Should().BeTrue();
        return new(observed.Outcome, observed.Bars, simulation.Matched);
    }
    // AUTHORING_WIREMOCK_END

    [Fact]
    public async Task PairedTransportBenchmark_RecordsActualResultsAndTimings()
    {
        var cases = new[] {
            (Id: "identical-page", Body: Identical, Expected: new Result("admitted", 1, 2)),
            (Id: "conflicting-page", Body: Conflict, Expected: new Result("ConflictingObservation", 0, 2)),
            (Id: "schema-drift", Body: Drift, Expected: new Result("MissingRequiredField", 0, 2))
        };
        var samples = new List<Sample>();
        foreach (var item in cases)
        {
            var scenario = new ProviderScenario("benchmark-" + item.Id, 1, "data.alpaca.markets", [
                new("GET", Path, 200, First),
                new("GET", Path, 200, item.Body, "page_token", "next")
            ], ClockUtc: new DateTimeOffset(2026, 11, 6, 0, 0, 0, TimeSpan.Zero));
            // Repeat both orderings so a single cold-start ordering cannot define the comparison.
            for (var repeat = 0; repeat < 2; repeat++)
            {
                var order = repeat == 0 ? new[] { "scripted", "wiremock" } : new[] { "wiremock", "scripted" };
                foreach (var transport in order)
                {
                    var timer = Stopwatch.StartNew();
                    var result = transport == "scripted" ? await Scripted(scenario) : await WireMock(scenario);
                    timer.Stop();
                    result.Should().Be(item.Expected);
                    samples.Add(new(item.Id, transport, repeat, timer.Elapsed.TotalMilliseconds, result, scenario.Digest));
                }
            }
        }
        samples.Should().HaveCount(12);
        var output = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_DIR");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.CreateDirectory(output);
            var revision = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_SHA");
            revision.Should().NotBeNullOrWhiteSpace();
            var path = System.IO.Path.Combine(output, "paired-transport-metrics.json");
            using var stream = new FileStream(path, FileMode.CreateNew);
            JsonSerializer.Serialize(stream, new
            {
                schemaVersion = 1,
                notice = "SYNTHETIC TEST MEASUREMENTS ONLY",
                sourceRevision = revision,
                sampleCount = samples.Count,
                samples
            }, new JsonSerializerOptions { WriteIndented = true });
        }
    }
}
