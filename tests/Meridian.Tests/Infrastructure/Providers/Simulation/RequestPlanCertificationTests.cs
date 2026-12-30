using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Simulation.CertificationOutcome;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>One real acquisition per fixture, many independently reported controls.</summary>
[Trait("Category", "Unit")]
public sealed partial class RequestPlanCertificationTests
{
    private const string Endpoint = "endpoint-measurement";
    private const string Instrument = "instrument-class";
    private const string Credential = "credential-entitlement";
    private const string Parameters = "parameters";
    private const string Window = "date-window";
    private const string Batch = "credential-batch-limit";
    private const string Budget = "budget-reservation";
    private const string Basis = "economic-basis";
    private const string Progress = "pagination-progress";
    private const string Cancellation = "cancellation-partial";
    private const string Identity = "response-identity";
    private const string Durable = "durable-evidence";
    private static readonly string[] Controls =
    [
        Endpoint, Instrument, Credential, Parameters, Window, Batch, Budget, Basis,
        Progress, Cancellation, Identity, Durable
    ];

    private const string Key = "synthetic-plan-only";
    private const string Symbol = "ZZSYN1";
    private static readonly DateOnly Day = new(2024, 1, 2);

    [Theory]
    [InlineData("ibkr", "IBHistoricalDataProvider", "tws-adjusted-last")]
    [InlineData("openfigi", "OpenFigiClient", "mapping-v3")]
    [InlineData("alphavantage", "AlphaVantageHistoricalDataProvider", "daily-adjusted")]
    [InlineData("twelvedata", "TwelveDataHistoricalDataProvider", "daily-splits")]
    [InlineData("fred", "FredHistoricalDataProvider", "sofr-vintage")]
    public async Task RequestPlan_RecordsEveryControl(string provider, string implementation, string feed)
    {
        var output = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_DIR");
        var revision = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_SHA");
        if (!string.IsNullOrWhiteSpace(output) && !CertificationReportStore.IsHex(revision, 40))
            throw new InvalidOperationException("Packet retention requires an exact checkout revision.");
        revision ??= new string('0', 40);
        var temporary = string.IsNullOrWhiteSpace(output) ? Directory.CreateTempSubdirectory("meridian-plan-") : null;
        var directory = temporary?.FullName ?? output!;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = deadline.Token;
            var scope = AggregateProviderCertificationTests.Scope(revision, implementation, "request-plan-v1", feed);
            if (provider == "ibkr")
                scope = scope with { SimulationClock = new DateTimeOffset(2024, 1, 4, 18, 0, 0, TimeSpan.Zero) };
            Func<Assessment, CancellationToken, Task> acquire = provider switch
            {
                "ibkr" => Ibkr,
                "openfigi" => OpenFigi,
                "alphavantage" => Alpha,
                "twelvedata" => Twelve,
                "fred" => Fred,
                _ => throw new ArgumentOutOfRangeException(nameof(provider))
            };

            var report = await new Assessment().Retain(directory, provider, scope, acquire, ct);
            Assert.Equal(Controls.Length, report.Evidence.Count);
            Assert.All(report.Evidence, item =>
            {
                Assert.NotEqual("missing-observation", item.Code);
                Assert.NotEqual("probe-not-registered", item.Code);
                if (item.Outcome == Passed || item.Outcome == NotApplicable)
                    return;
                // Live authorization and some native proofs are unavailable offline.
                // Existing admission defects stay failed in the packet until corrected.
                if (item.Outcome == NotEvaluated && (item.Probe == Credential ||
                    (provider, item.Probe) is ("openfigi" or "fred", Durable) ||
                    (provider, item.Probe) is ("alphavantage", Instrument) ||
                    (provider, item.Probe) is ("ibkr", Identity) or ("openfigi", Budget) or ("fred", Identity)))
                    return;
                if (item.Outcome == Failed && (provider, item.Probe) is ("openfigi", Batch or Identity) or ("alphavantage", Identity))
                    return;
#if !IBAPI_SMOKE
                if (provider == "ibkr" && item.Outcome == Unsupported)
                    return;
#endif
                Assert.Fail($"Unexpected {provider} {item.Probe} result: {item.Outcome} ({item.Code}).");
            });
            Assert.NotEqual(Passed, report.Outcome);
        }
        finally
        {
            temporary?.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BrokenFixtureRetainsNoSuccessfulChecksOrExceptionText()
    {
        var root = Directory.CreateTempSubdirectory("meridian-plan-error-");
        try
        {
            var scope = AggregateProviderCertificationTests.Scope(new string('0', 40));
            var result = await new Assessment().Retain(root.FullName, "fred", scope, (plan, _) =>
            {
                plan.Check(Parameters, true, "early-observation");
                throw new IOException(Key);
            }, CancellationToken.None);
            Assert.Equal(InfrastructureFailure, result.Outcome);
            Assert.DoesNotContain(result.Evidence, e => e.Outcome == Passed);
            Assert.DoesNotContain(Key, await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(root.FullName))));
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class Assessment
    {
        private readonly Dictionary<string, CertificationEvidence> _results = new(StringComparer.Ordinal);
        private readonly List<string> _fixtures = [];
        private readonly List<string> _observations = [];

        internal void Check(string probe, bool ok, string code) =>
            _results.Add(probe, new(probe, ok ? Passed : Failed, code));

        internal void Unverified(string probe, string code, CertificationOutcome outcome = NotEvaluated) =>
            _results.Add(probe, new(probe, outcome, code));

        internal void Authorization(bool routed)
        {
            if (!routed)
                Check(Credential, false, "credential-routing-mismatch");
            else
                Unverified(Credential, "synthetic-routing-only-live-entitlement-unknown");
        }

        // Only hashes of explicitly projected synthetic facts enter the packet.
        // Never retain request URIs, header values, exception text or live responses.
        internal void Observe<T>(string fixture, T observed)
        {
            _fixtures.Add(fixture);
            _observations.Add(CertificationReportStore.Digest(JsonSerializer.SerializeToUtf8Bytes(observed)));
        }

        internal async Task VerifyBarRetention(IReadOnlyList<HistoricalBar> bars, CancellationToken ct)
        {
            var root = Directory.CreateTempSubdirectory("meridian-plan-bars-");
            try
            {
                var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero));
                var writer = new JsonlBackfillBarWriter(root.FullName, clock);
                var matches = bars.Count != 0;
                foreach (var bar in bars)
                {
                    var path = await writer.WriteAsync(DataGranularity.Daily, [bar], bar.Source, ct);
                    var lines = await File.ReadAllLinesAsync(path, ct);
                    var expected = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source, bar.SequenceNumber)
                        with
                    { ReceivedAtUtc = clock.GetUtcNow() };
                    matches &= lines.Length == 1 &&
                        JsonSerializer.Deserialize(lines[0], MarketDataJsonContext.Default.MarketEvent) == expected;
                }
                Check(Durable, matches, "synthetic-jsonl-event-roundtrip");
            }
            finally { root.Delete(recursive: true); }
        }

        private CertificationArtifactReference SaveObservations(string directory, string provider, CertificationScope scope)
        {
            Assert.NotEmpty(_fixtures);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                provider,
                scope.AdapterVersion,
                scope.Feed,
                fixtures = _fixtures,
                observations = _observations
            });
            var artifact = CertificationReportStore.WriteArtifact(directory, "scenario", bytes);
            var retained = File.ReadAllBytes(Path.Combine(directory, artifact.RelativePath));
            Assert.Equal(bytes, retained);
            return artifact;
        }

        internal async Task<CertificationReport> Retain(string directory, string provider,
            CertificationScope scope, Func<Assessment, CancellationToken, Task> acquire, CancellationToken ct)
        {
            var requirements = Controls.Select(name => new CertificationRequirement(name,
                Applicable: name switch
                {
                    Batch => provider == "openfigi",
                    Window or Basis => provider != "openfigi",
                    _ => true
                })).ToArray();
            // Charge the shared fixture to the first probe. Other controls read the
            // same completed observation. Never rerun a failed acquisition to fill gaps.
            CertificationArtifactReference? artifact = null;
            var probes = new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>();
            foreach (var name in Controls)
            {
                probes.Add(name, async token =>
                {
                    if (name == Endpoint)
                    {
                        await acquire(this, token);
                        token.ThrowIfCancellationRequested();
                        artifact = SaveObservations(directory, provider, scope);
                    }
                    if (artifact is null || !_results.TryGetValue(name, out var result))
                        return new(name, NotEvaluated, "missing-observation");
                    return result with
                    {
                        ScenarioDigest = artifact.Digest,
                        Artifacts = name == Durable ? [artifact] : null
                    };
                });
            }
            var report = await OfflineProviderCertification.RunAsync(provider + "-request-plan-v1",
                requirements, probes, scope, ct);
            report = report with { Purpose = CertificationPurpose.TransportAssessment };
            var path = CertificationReportStore.Write(directory, scope.AdapterVersion, report);
            return CertificationReportStore.ReadVerified(path).Report;
        }
    }

    private static async Task<bool> RefusesCancelled(Func<CancellationToken, Task> fetch)
    {
        try
        { await fetch(new CancellationToken(canceled: true)); }
        catch (OperationCanceledException) { return true; }
        return false;
    }

    // Force cancellation after a matched exchange but before the adapter can
    // publish it. A timeout or a transport error is not proof of cancellation.
    private static async Task<bool> Interrupted(Dispatch wire, Func<CancellationToken, Task> fetch, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wire.StopAfterResponse = stop;
        var sent = wire.Sent;
        try
        { await fetch(stop.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested)
        {
            return wire.Sent == sent + 1;
        }
        finally { wire.StopAfterResponse = null; }
        return false;
    }

    // WireMock checks expected values and the origin. Also reject unexpected query
    // fields, duplicate inputs and reservations made only after the response.
    private sealed class Dispatch(ProviderSimulation sim) : DelegatingHandler(sim.CreateHandler())
    {
        internal Func<int>? Usage { get; set; }
        internal bool Reserved { get; private set; } = true;
        internal bool Exact { get; private set; } = true;
        internal int Sent { get; private set; }
        internal CancellationTokenSource? StopAfterResponse { get; set; }
        internal Func<HttpRequestMessage, int, Task>? Inspect { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var index = Sent++;
            var expected = sim.Scenario.Steps[index];
            var actual = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Exact &= actual.Count == (expected.Query?.Count ?? 0) &&
                actual.All(p => p.Value.Count == 1 && expected.Query is not null &&
                    expected.Query.TryGetValue(p.Key, out var value) && p.Value[0] == value);
            Reserved &= Usage?.Invoke() == Sent;
            if (Inspect is not null)
                await Inspect(request, index);
            var response = await base.SendAsync(request, ct);
            StopAfterResponse?.Cancel();
            return response;
        }
    }
}
