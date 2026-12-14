using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Rehearsal.Tests.Runner;
using Meridian.Rehearsal.Tests.Scenarios;
using Microsoft.Extensions.Time.Testing;

namespace Meridian.Rehearsal.Tests;

public sealed class RehearsalRunnerTests
{
    internal const string ThreeSteps = """
        {
          "id": "three-steps",
          "title": "Three steps",
          "evidenceLabel": "synthetic-verified",
          "clock": { "start": "2026-01-31T22:00:00Z" },
          "period": { "from": "2026-01-01", "to": "2026-01-31" },
          "actors": { "maker": ["ManageLedgerReports"], "checker": ["ApproveReporting"] },
          "steps": [
            { "id": "create", "kind": "http", "actor": "maker",
              "request": { "method": "POST", "route": "/api/ledger/things", "body": { "name": "loan" } },
              "capture": { "thingId": "$.id" }, "retains": { "artifactId": "doc-{{thingId}}", "contentHashSha256": "abc123" },
              "checkpoints": ["created"] },
            { "id": "month-end", "kind": "advance-clock", "to": "2026-02-01T00:00:00Z" },
            { "id": "read", "kind": "http", "actor": "checker",
              "request": { "method": "GET", "route": "/api/ledger/things/{{thingId}}" },
              "checkpoints": ["amount", "identity"] }
          ],
          "checkpoints": [
            { "id": "created", "covers": [ { "item": "W9-REHEARSAL-012", "criteria": [1] } ],
              "assert": [ { "path": "$.id", "exists": true } ] },
            { "id": "amount", "covers": [ { "item": "W9-REHEARSAL-012", "criteria": [2, 4] } ],
              "assert": [ { "path": "$.total", "equals": "12.50" } ] },
            { "id": "identity", "covers": [ { "item": "W9-REHEARSAL-012", "criteria": [2] } ],
              "assert": [ { "path": "$.id", "equals": "{{thingId}}" }, { "path": "$.items[?id=='{{thingId}}'].total", "equals": "12.50" } ] }
          ]
        }
        """;

    internal static RehearsalScenario Scenario() => RehearsalScenarioLoader.Parse(ThreeSteps, "/tmp/three-steps.json");

    internal static RehearsalContext Context(RehearsalScenario scenario, StubApi api)
        => new(scenario, new FakeTimeProvider(scenario.Clock.Start), actor => new HttpClient(api.For(actor)) { BaseAddress = new Uri("http://rehearsal.test") });

    [Fact]
    public async Task AHappyRunPassesEveryStepAndCheckpointAndResolvesCaptures()
    {
        var api = new StubApi();
        var context = Context(Scenario(), api);

        var result = await RehearsalRunner.CreateDefault().RunAsync(context, CancellationToken.None);

        result.Passed.Should().BeTrue(string.Join("; ", result.Failures));
        api.Calls.Should().Equal("maker POST /api/ledger/things", "checker GET /api/ledger/things/thing-1");
        context.Clock.GetUtcNow().Should().Be(DateTimeOffset.Parse("2026-02-01T00:00:00Z"));
        result.RetainedArtifacts.Should().Equal(new RehearsalRetainedArtifact("doc-thing-1", "abc123"));
        result.Checkpoints.Single(c => c.CheckpointId == "identity").Assertions[0].Actual.Should().Be(CheckpointEvaluator.MatchesCapture);
    }

    [Fact]
    public async Task AFailedStepStopsTheRunAndLeavesLaterCheckpointsNotReached()
    {
        var api = new StubApi { CreateStatus = HttpStatusCode.Conflict };

        var result = await RehearsalRunner.CreateDefault().RunAsync(Context(Scenario(), api), CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.Steps.Select(s => s.Outcome).Should().Equal(RehearsalOutcome.Failed, RehearsalOutcome.NotReached, RehearsalOutcome.NotReached);
        result.Checkpoints.Should().OnlyContain(c => c.Outcome == RehearsalOutcome.NotReached);
        result.Steps[0].Failure.Should().Contain("returned 409");
        api.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task AFailedCheckpointDoesNotStopTheRun()
    {
        var api = new StubApi { Total = "12.5" };

        var result = await RehearsalRunner.CreateDefault().RunAsync(Context(Scenario(), api), CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.Steps.Should().OnlyContain(s => s.Outcome == RehearsalOutcome.Passed);
        result.Checkpoints.Single(c => c.CheckpointId == "amount").Outcome.Should().Be(RehearsalOutcome.Failed);
        result.Checkpoints.Single(c => c.CheckpointId == "identity").Outcome.Should().Be(RehearsalOutcome.Passed);
    }

    [Fact]
    public async Task AnExpectedRefusalIsAPassingStep()
    {
        var scenario = RehearsalScenarioLoader.Parse(
            ThreeSteps.Replace("\"capture\": { \"thingId\": \"$.id\" }, \"retains\": { \"artifactId\": \"doc-{{thingId}}\", \"contentHashSha256\": \"abc123\" },", "\"expectStatus\": 409,", StringComparison.Ordinal)
                .Replace("{ \"id\": \"read\"", "{ \"id\": \"read\", \"expectStatus\": 404", StringComparison.Ordinal)
                .Replace("/api/ledger/things/{{thingId}}", "/api/ledger/things/none", StringComparison.Ordinal)
                .Replace(", { \"path\": \"$.items[?id=='{{thingId}}'].total\", \"equals\": \"12.50\" }", string.Empty, StringComparison.Ordinal)
                .Replace("{{thingId}}", "thing-1", StringComparison.Ordinal),
            "/tmp/three-steps.json");
        var api = new StubApi { CreateStatus = HttpStatusCode.Conflict };

        var result = await RehearsalRunner.CreateDefault().RunAsync(Context(scenario, api), CancellationToken.None);

        result.Steps[0].Outcome.Should().Be(RehearsalOutcome.Passed);
        result.Steps[0].HttpStatus.Should().Be(409);
    }

    [Fact]
    public async Task CancellationPropagates()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => RehearsalRunner.CreateDefault().RunAsync(Context(Scenario(), new StubApi()), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task TwoRunsGiveTheSameCheckpointResultsEvenWhenIdsDiffer()
    {
        var first = await RehearsalRunner.CreateDefault().RunAsync(Context(Scenario(), new StubApi { Id = "thing-1" }), CancellationToken.None);
        var second = await RehearsalRunner.CreateDefault().RunAsync(Context(Scenario(), new StubApi { Id = "thing-2" }), CancellationToken.None);

        Comparable(first).Should().Equal(Comparable(second));
    }

    internal static IReadOnlyList<string> Comparable(RehearsalRunResult result)
        => [.. result.Checkpoints.SelectMany(static c => c.Assertions.Select(a => $"{c.CheckpointId}|{c.Outcome}|{a.Path}|{a.Expectation}|{a.Actual}|{a.Passed}"))];

    internal sealed class StubApi
    {
        public List<string> Calls { get; } = [];

        public HttpStatusCode CreateStatus { get; init; } = HttpStatusCode.OK;

        public string Total { get; init; } = "12.50";

        public string Id { get; init; } = "thing-1";

        public HttpMessageHandler For(string actor) => new Handler(this, actor);

        private sealed class Handler(StubApi api, string actor) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (api.Calls)
                    api.Calls.Add($"{actor} {request.Method} {request.RequestUri!.AbsolutePath}");
                var (status, body) = request.Method == HttpMethod.Post
                    ? (api.CreateStatus, $$"""{ "id": "{{api.Id}}" }""")
                    : request.RequestUri!.AbsolutePath.EndsWith("/none", StringComparison.Ordinal)
                        ? (HttpStatusCode.NotFound, """{ "id": "thing-1", "total": "12.50" }""")
                        : (HttpStatusCode.OK, $$"""{ "id": "{{api.Id}}", "total": "{{api.Total}}", "items": [ { "id": "other", "total": "0.00" }, { "id": "{{api.Id}}", "total": "12.50" } ] }""");
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
        }
    }
}
