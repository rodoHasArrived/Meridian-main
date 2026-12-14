using System.Net;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Operating configuration-only providers from evidence: failed requests leave receipts, and
/// instance health and drift are derived from retained receipts without contacting the provider.
/// </summary>
public sealed class DeclarativeInstanceHealthTests : IDisposable
{
    private const string Secret = "synthetic-health-secret-91c2";
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-declarative-health", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 10, 22, 0, 0, TimeSpan.Zero));

    public DeclarativeInstanceHealthTests() => Directory.CreateDirectory(_root);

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

    /// <summary>The vendor renamed its close field: the same definition revision that worked now refuses every row.</summary>
    private static string RenamedClosePage => GoodPage.Replace("\"c\":", "\"close\":", StringComparison.Ordinal);

    [Fact]
    public async Task ProviderResponseChange_IsReportedAsShapeDrift_ThenFailing_ThenRecovers()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var body = GoodPage;
        using var runtime = CreateRuntime(new StubHandler(_ => StubHandler.Ok(body)), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        await provider.GetDailyBarsAsync("AAPL", From, To);
        body = RenamedClosePage;
        await Advance(() => provider.GetDailyBarsAsync("AAPL", From, To), expectFailure: true);

        var drifted = await AssessAsync(store, "acme-us");
        drifted.Status.Should().Be("degraded", "the instance admitted data before; one refused acquisition is not yet failing");
        drifted.LastOutcome.Should().Be("rejected");
        drifted.ConsecutiveFailures.Should().Be(1);
        var drift = drifted.Signals.Should().ContainSingle(s => s.Code == "shape-drift").Subject;
        drift.Severity.Should().Be("critical");
        drift.Detail.Should().Contain("missing-field");
        drift.ReceiptId.Should().StartWith("sha256:");
        drifted.RejectionsByCode.Should().ContainKey("missing-field");

        await Advance(() => provider.GetDailyBarsAsync("AAPL", From, To), expectFailure: true);
        await Advance(() => provider.GetDailyBarsAsync("AAPL", From, To), expectFailure: true);
        var failing = await AssessAsync(store, "acme-us");
        failing.Status.Should().Be("failing");
        failing.ConsecutiveFailures.Should().Be(3);
        failing.Signals[0].Code.Should().Be("consecutive-failures");
        failing.Signals.Should().Contain(s => s.Code == "shape-drift");

        body = GoodPage;
        await Advance(() => provider.GetDailyBarsAsync("AAPL", From, To), expectFailure: false);
        var recovered = await AssessAsync(store, "acme-us");
        recovered.Status.Should().Be("degraded", "the window still shows refused rows");
        recovered.Signals.Should().NotContain(s => s.Code == "shape-drift" || s.Code == "consecutive-failures");
        recovered.ConsecutiveFailures.Should().Be(0);
        recovered.LastAdmittedUtc.Should().Be(_clock.GetUtcNow());
    }

    [Fact]
    public async Task RefusalsAfterAnInstanceChange_AreAttributedToConfiguration_NotToTheProvider()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using (var runtime = CreateRuntime(StubHandler.Json(GoodPage), store))
        using (var provider = Activate(runtime, Instance("acme-us", "acme-api-key")))
            await provider.GetDailyBarsAsync("AAPL", From, To);

        // The operator edits the mapping; the provider has not changed.
        var edited = AcmeDefinition.Replace("\"close\": \"$.c\"", "\"close\": \"$.closePrice\"", StringComparison.Ordinal);
        edited.Should().NotBe(AcmeDefinition);
        _clock.Advance(TimeSpan.FromHours(1));
        using (var runtime = CreateRuntime(StubHandler.Json(GoodPage), store))
        using (var provider = Activate(runtime, Instance("acme-us", "acme-api-key"), edited))
        {
            var act = () => provider.GetDailyBarsAsync("AAPL", From, To);
            await act.Should().ThrowAsync<DeclarativeResponseRejectedException>();
        }

        var health = await AssessAsync(store, "acme-us");
        health.Signals.Should().ContainSingle(s => s.Code == "configuration-regression")
            .Which.Detail.Should().Contain("instance revision changed");
        health.Signals.Should().NotContain(s => s.Code == "shape-drift");
    }

    [Fact]
    public async Task CredentialRefusal_LeavesAFailedReceiptWithoutTheSecret_AndMarksTheInstanceFailing()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        var receipt = (await store.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("failed");
        receipt.RejectionsByCode.Should().Equal(new Dictionary<string, int> { ["authentication-failed"] = 1 });
        receipt.RowsAdmitted.Should().Be(0);
        DeclarativeConnectorEvidence.IsIntact(receipt).Should().BeTrue();

        var health = await AssessAsync(store, "acme-us");
        health.Status.Should().Be("failing", "the instance never admitted anything");
        health.Signals.Should().Contain(s => s.Code == "authentication-failing" && s.Severity == "critical");
        health.RefusalRate.Should().BeNull("no rows were received, so there is no row refusal rate");
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            (await File.ReadAllTextAsync(file)).Should().NotContain(Secret);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "throttled", "throttled")]
    [InlineData(HttpStatusCode.BadGateway, "transport-failed", "transport-failing")]
    public async Task TransportFailures_AreRetainedWithStableCodes(HttpStatusCode status, string code, string signal)
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(new StubHandler(_ => new HttpResponseMessage(status)), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To);

        await act.Should().ThrowAsync<Exception>();
        var receipt = (await store.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be("failed");
        receipt.RejectionsByCode.Keys.Should().Equal(code);
        provider.LastAcquisition!.Outcome.Should().Be("failed");
        (await AssessAsync(store, "acme-us")).Signals.Should().Contain(s => s.Code == signal);
    }

    [Fact]
    public async Task CallerCancellation_IsNotRecordedAsAProviderFailure()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using var runtime = CreateRuntime(new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return StubHandler.Ok(GoodPage);
        }), store);
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var act = () => provider.GetDailyBarsAsync("AAPL", From, To, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await store.GetReceiptsAsync("acme-us")).Receipts.Should().BeEmpty();
        (await AssessAsync(store, "acme-us")).Status.Should().Be("no-evidence");
    }

    [Fact]
    public async Task CatalogHealth_CoversConfiguredDisabledAndRemovedInstances_FailingFirst()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        using (var runtime = CreateRuntime(StubHandler.Json(GoodPage), store))
        using (var healthy = Activate(runtime, Instance("acme-good", "acme-api-key")))
            await healthy.GetDailyBarsAsync("AAPL", From, To);
        using (var runtime = CreateRuntime(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)), store))
        using (var refused = Activate(runtime, Instance("acme-retired", "acme-api-key")))
        {
            var act = () => refused.GetDailyBarsAsync("AAPL", From, To);
            await act.Should().ThrowAsync<UnauthorizedAccessException>();
        }

        var catalog = new DeclarativeConnectorCatalogService(CreateRuntime(StubHandler.Json(GoodPage), store), store,
            Definitions(("acme.json", AcmeDefinition)));
        var response = await catalog.GetHealthAsync(
            [Instance("acme-good"), Instance("acme-new"), Instance("acme-off", enabled: false)], _clock.GetUtcNow());

        response.EvidenceRetained.Should().BeTrue();
        response.Instances.Select(static a => (a.InstanceId, a.Status)).Should().Equal(
            ("acme-retired", "failing"), ("acme-good", "healthy"), ("acme-new", "no-evidence"), ("acme-off", "no-evidence"));
    }

    [Fact]
    public void Assessment_FlagsStaleness_AndHighRefusalRate_FromReceiptsAlone()
    {
        var now = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var receipts = new[]
        {
            Receipt("complete", received: 100, admitted: 100, at: now.AddDays(-10)),
            Receipt("partial", received: 100, admitted: 80, at: now.AddDays(-9), refusals: ("ohlc-inconsistent", 20))
        };

        var health = DeclarativeInstanceHealth.Assess("acme-us", receipts, now,
            new DeclarativeInstanceHealthOptions(StaleAfter: TimeSpan.FromDays(7)));

        health.Status.Should().Be("degraded");
        health.RefusalRate.Should().Be(0.1m);
        health.Signals.Select(static s => s.Code).Should().BeEquivalentTo("high-refusal-rate", "stale");
        health.Signals.Should().NotContain(s => s.Code == "shape-drift", "inconsistent OHLC is a data-quality refusal, not a shape change");
    }

    private static DeclarativeAcquisitionReceipt Receipt(string outcome, int received, int admitted, DateTimeOffset at, params (string Code, int Count)[] refusals)
        => DeclarativeConnectorEvidence.Seal(new DeclarativeAcquisitionReceipt(1, string.Empty, "acme-us", "acme-prices", "1.0.0",
            "sha256:def", "sha256:inst", "production", "AAPL", "AAPL", null, null, outcome, 1, received, admitted, 0,
            refusals.Sum(static r => r.Count), refusals.ToDictionary(static r => r.Code, static r => r.Count), [], null, null,
            Meridian.Contracts.Domain.Models.HistoricalPriceBasis.Raw, "USD", "sha256:bars", null, at));

    private async Task Advance(Func<Task> acquire, bool expectFailure)
    {
        _clock.Advance(TimeSpan.FromHours(1));
        if (expectFailure)
            await acquire.Should().ThrowAsync<DeclarativeResponseRejectedException>();
        else
            await acquire();
    }

    private Task<DeclarativeInstanceHealthAssessment> AssessAsync(IDeclarativeConnectorEvidenceStore store, string id)
        => new DeclarativeConnectorCatalogService(evidence: store).GetInstanceHealthAsync(id, _clock.GetUtcNow());

    private DeclarativeConnectorRuntime CreateRuntime(StubHandler handler, IDeclarativeConnectorEvidenceStore store)
        => new(new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = Secret }), _ => handler,
            timeProvider: _clock, enableResilience: false, evidence: store);

    private static DeclarativeHistoricalDataProvider Activate(
        DeclarativeConnectorRuntime runtime, DeclarativeConnectorInstanceConfig instance, string? definition = null)
    {
        var report = runtime.Discover([instance], Definitions(("acme.json", definition ?? AcmeDefinition)));
        report.Failures.Should().BeEmpty();
        return runtime.Activate(report.Instances.Single(), out var failure) ?? throw new InvalidOperationException(failure!.Diagnostics[0].Message);
    }
}
