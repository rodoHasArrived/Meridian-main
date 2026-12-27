using System.Globalization;
using System.Net;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Meridian.Tests.Integration;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Acquisition completeness and its evidence, end to end: what each acquisition attests (response
/// admission, requested-window gaps, retained receipt identity) travels with the acquisition, and
/// source resolution, composite routing and backfill admit it by purpose rather than treating a
/// nonempty answer as complete.
/// </summary>
public sealed class AcquisitionCompletenessTests : IAsyncLifetime
{
    private static readonly DateOnly Saturday = new(2026, 1, 3);
    private static readonly DateOnly Monday = new(2026, 1, 5);
    private static readonly DateOnly Friday = new(2026, 1, 9);
    private static readonly DateOnly[] Weekdays = Enumerable.Range(0, 5).Select(i => Monday.AddDays(i)).ToArray();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-acquisition-completeness", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 10, 22, 0, 0, TimeSpan.Zero));
    private readonly List<IDisposable> _disposables = [];
    private InMemoryStorageSink _sink = null!;
    private EventPipeline _pipeline = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _sink = new InMemoryStorageSink();
        _pipeline = new EventPipeline(_sink, capacity: 10_000, enablePeriodicFlush: false);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _pipeline.DisposeAsync();
        foreach (var disposable in Enumerable.Reverse(_disposables))
            disposable.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ── Adapter-level evidence ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task HundredRowsWithTwentyRefused_IsAnExplicitlyPartialAcquisition_WithAnEightyPercentAdmissionRate()
    {
        var start = new DateOnly(2025, 1, 1);
        var rows = Enumerable.Range(0, 100).Select(i => i % 5 == 4
            ? Row(Iso(start.AddDays(i)), 100m, 101m, 99m, null!, 1_000)
            : Row(Iso(start.AddDays(i)), 100m, 101m, 99m, 100.5m, 1_000)).ToArray();
        var provider = ActivateOne(StubHandler.Json(Page(null, rows)), Instance("acme-us", "acme-api-key"));

        var acquired = await provider.AcquireDailyBarsAsync("AAPL", start, start.AddDays(99));

        acquired.Bars.Should().HaveCount(80, "every valid observation is still admitted");
        var attestation = acquired.Attestation;
        attestation.SourceId.Should().Be("acme-us");
        attestation.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Partial,
            "a nonempty answer of valid observations is not complete when rows were refused");
        attestation.RowsReceived.Should().Be(100);
        attestation.RowsRejected.Should().Be(20);
        attestation.RowsAdmitted.Should().Be(80);
        attestation.AdmissionRate.Should().Be(0.8);
        attestation.RejectionsByCode.Should().Equal(new Dictionary<string, int> { ["missing-field"] = 20 });
        attestation.Gaps.Should().HaveCount(20).And.OnlyContain(g => g.Dated && g.From == g.To && g.Code == "missing-field");
        attestation.Describe().Should().Be("partial: 80 of 100 rows admitted (missing-field x20)");
        attestation.Revision.Should().Be(provider.Provenance.InstanceRevision);
    }

    [Fact]
    public async Task CompleteAndGenuinelyEmptyResponses_AreAttestedAsSuch()
    {
        var complete = ActivateOne(StubHandler.Json(GoodPage), Instance("acme-us", "acme-api-key"));
        var empty = ActivateOne(StubHandler.Json(Page(null)), Instance("acme-empty", "acme-api-key"));

        var full = await complete.AcquireDailyBarsAsync("AAPL", Monday, Friday);
        var none = await empty.AcquireDailyBarsAsync("AAPL", Monday, Friday);

        full.Attestation.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Complete);
        full.Attestation.AdmissionRate.Should().Be(1.0);
        full.Attestation.Gaps.Should().BeEmpty();
        none.Bars.Should().BeEmpty();
        none.Attestation.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Empty);
        none.Attestation.AdmissionRate.Should().BeNull("nothing was received, so no admission rate exists");

        // A genuinely empty answer is empty even where complete data is required: it is not a refusal.
        var reader = new ResolvedHistoricalSourceReader([empty], observeHealth: false);
        var result = await reader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Backtest));
        result.Status.Should().Be("empty");
        result.Attempts.Should().ContainSingle().Which.AcquisitionStatus.Should().Be("empty");
    }

    [Fact]
    public async Task ConcurrentAcquisitions_EachCarryTheirOwnEvidence_RegardlessOfLastAcquisition()
    {
        var releaseAapl = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/AAPL", StringComparison.Ordinal))
            {
                await releaseAapl.Task.WaitAsync(ct);
                return StubHandler.Ok(GoodPage);
            }

            return StubHandler.Ok(Page(null,
                Row("2026-01-05", 50m, 51m, 49m, 50.5m, 500, ticker: "MSFT"),
                Row("2026-01-06", 50m, 51m, 49m, null!, 500, ticker: "MSFT")));
        });
        var provider = ActivateOne(handler, Instance("acme-us", "acme-api-key"));
        var reader = new ResolvedHistoricalSourceReader([provider], observeHealth: false);

        var aapl = reader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Backtest));
        var msft = await reader.ReadAsync(Requirement("MSFT", HistoricalDataUse.Backtest));
        provider.LastAcquisition!.RequestedSymbol.Should().Be("MSFT");
        releaseAapl.SetResult();
        var aaplResult = await aapl;

        provider.LastAcquisition!.RequestedSymbol.Should().Be("AAPL", "shared state now describes the other acquisition");
        msft.Status.Should().Be("incomplete");
        msft.Attempts.Should().ContainSingle().Which.Acquisition!.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Partial);
        aaplResult.Status.Should().Be("served");
        aaplResult.Acquisition!.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Complete);
        aaplResult.Acquisition.RowsReceived.Should().Be(2);
    }

    [Fact]
    public async Task RefusedResponse_CarriesItsOwnFailedReceiptAfterAnotherAcquisition()
    {
        var handler = new StubHandler((request, _) => Task.FromResult(StubHandler.Ok(
            request.RequestUri!.AbsolutePath.EndsWith("/AAPL", StringComparison.Ordinal)
                ? GoodPage : Page(null, Row("2026-01-06", 50m, 51m, 49m, null!, 500, ticker: "MSFT")))));
        using var runtime = CreateRuntime(handler, new FileDeclarativeConnectorEvidenceStore(_root));
        using var provider = Activate(runtime, Instance("acme-us", "acme-api-key")).Single();
        var reader = new ResolvedHistoricalSourceReader([provider], observeHealth: false);
        var refused = await reader.ReadAsync(Requirement("MSFT", HistoricalDataUse.Research));
        var complete = await reader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Research));

        var failure = refused.Attempts.Should().ContainSingle().Which.Acquisition!;
        failure.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Failed);
        failure.RowsRejected.Should().Be(1);
        failure.Evidence.Should().Be(HistoricalEvidenceRetention.Retained);
        failure.ReceiptId.Should().StartWith("sha256:").And.NotBe(complete.Acquisition!.ReceiptId);
        refused.HasBars.Should().BeFalse();
    }

    [Fact]
    public async Task PartialAcquisitionReceipt_SurvivesRestart_AndReplayIsVerifiedAgainstIt()
    {
        var body = Page(null,
            Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000),
            Row("2026-01-06", 100m, 102m, 99m, 101m, 1_000, ccy: "EUR"),
            Row("2026-01-07", 101m, 103m, 100m, 102m, 1_100));
        HistoricalDailyBarAcquisition first;
        using (var runtime = CreateRuntime(StubHandler.Json(body), new FileDeclarativeConnectorEvidenceStore(_root)))
        using (var provider = Activate(runtime, Instance("acme-us", "acme-api-key")).Single())
        {
            first = await provider.AcquireDailyBarsAsync("AAPL", Monday, Friday);
        }

        first.Attestation.Evidence.Should().Be(HistoricalEvidenceRetention.Retained);
        first.Attestation.ReceiptId.Should().StartWith("sha256:");

        // Restart: a new store over the same root finds the receipt the acquisition named.
        var restarted = new FileDeclarativeConnectorEvidenceStore(_root);
        var receipt = (await restarted.GetReceiptsAsync("acme-us")).Receipts.Should().ContainSingle().Subject;
        receipt.ReceiptId.Should().Be(first.Attestation.ReceiptId);
        receipt.Outcome.Should().Be("partial");
        receipt.RowsRejected.Should().Be(1);
        receipt.RejectionsByCode.Should().ContainKey("currency-mismatch");
        DeclarativeConnectorEvidence.Verify(receipt, first.Bars).Should().Be(DeclarativeReproducibilityStatus.Reproduced);

        // Replay: the same request after restart admits the same observations under the same outcome.
        using var replayRuntime = CreateRuntime(StubHandler.Json(body), restarted);
        using var replayProvider = Activate(replayRuntime, Instance("acme-us", "acme-api-key")).Single();
        var replay = await replayProvider.AcquireDailyBarsAsync("AAPL", Monday, Friday);
        replay.Attestation.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Partial);
        DeclarativeConnectorEvidence.Verify(receipt, replay.Bars).Should().Be(DeclarativeReproducibilityStatus.Reproduced);
        var receipts = (await restarted.GetReceiptsAsync("acme-us")).Receipts;
        receipts.Should().HaveCount(2);
        DeclarativeConnectorEvidence.FindObservationRevisions(receipts).Should().BeEmpty();
        (await replayProvider.AssessHealthAsync())!.PartialAcquisitions.Should().Be(2);
    }

    // ── Purpose-specific admission through source resolution ─────────────────────────────────

    [Fact]
    public async Task PartialInstrumentIdentityWindow_IsServedExplicitlyPartialForResearch_AndFallsBackForBacktest()
    {
        var handler = ByHost(new()
        {
            ["mapped.acme.example"] = Page(null, MetaRow("2026-01-07"), MetaRow("2026-01-08")),
            ["full.acme.example"] = Page(null, Weekdays.Select(d => MetaRow(Iso(d))).ToArray()),
        });
        var providers = ActivateMany(handler,
            Instance("acme-mapped", "acme-api-key", priority: 1, baseUrlOverride: "https://mapped.acme.example") with
            {
                InstrumentMap = [new("META", "META", "2026-01-07", null)],
                UnmappedInstruments = "refuse"
            },
            Instance("acme-full", "acme-api-key", priority: 2, baseUrlOverride: "https://full.acme.example"));
        var reader = new ResolvedHistoricalSourceReader(providers, observeHealth: false);

        var research = await reader.ReadAsync(Requirement("META", HistoricalDataUse.Research));
        research.Status.Should().Be("partial");
        research.ServedBy.Should().Be("acme-mapped");
        research.Bars.Select(b => b.SessionDate).Should().Equal(new DateOnly(2026, 1, 7), new DateOnly(2026, 1, 8));
        research.Acquisition!.Gaps.Should().ContainSingle(g => g.Code == "unresolved-instrument" &&
            g.From == Monday && g.To == new DateOnly(2026, 1, 6));

        var requestsBefore = handler.Requests.Count(r => r.Uri.Host == "mapped.acme.example");
        var backtest = await reader.ReadAsync(Requirement("META", HistoricalDataUse.Backtest));
        backtest.Status.Should().Be("served");
        backtest.ServedBy.Should().Be("acme-full");
        backtest.Bars.Should().HaveCount(5).And.OnlyContain(b => b.Source == "acme-full", "sources are never combined");
        backtest.Attempts.Select(a => (a.SourceId, a.Outcome)).Should().Equal(("acme-mapped", "incomplete"), ("acme-full", "served"));
        handler.Requests.Count(r => r.Uri.Host == "mapped.acme.example").Should().Be(requestsBefore,
            "a source that can only answer part of the window is not asked when the whole window is required");
    }

    [Fact]
    public async Task ExternallySourcedInstrumentWindows_AreResolvedByTheAcquisition_NotRejectedBeforeContact()
    {
        // Configured windows cover only Wednesday onward; Security Master supplies Monday and Tuesday.
        var handler = StubHandler.Json(Page(null, Weekdays.Select(d => MetaRow(Iso(d))).ToArray()));
        var runtime = CreateRuntime(handler, null, new FixedWindowSource(
            new DeclarativeInstrumentWindow("META", "META", Monday, new DateOnly(2026, 1, 6), "security-master")));
        _disposables.Add(runtime);
        var providers = Activate(runtime, Instance("acme-us", "acme-api-key") with
        {
            InstrumentMap = [new("META", "META", "2026-01-07", null)],
            InstrumentSource = "securityMaster",
            UnmappedInstruments = "refuse"
        });
        _disposables.AddRange(providers);
        var reader = new ResolvedHistoricalSourceReader(providers, observeHealth: false);

        var backtest = await reader.ReadAsync(Requirement("META", HistoricalDataUse.Backtest));

        backtest.Status.Should().Be("served", "the combined map resolves every requested session");
        backtest.ServedBy.Should().Be("acme-us");
        backtest.Bars.Select(b => b.SessionDate).Should().Equal(Weekdays);
        backtest.Acquisition!.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Complete);
    }

    [Fact]
    public async Task CompleteDataRequirement_NeverFallsBackToAnIncompatibleSource_OrCombinesObservations()
    {
        var handler = ByHost(new()
        {
            ["primary.acme.example"] = Page(null, Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000), Row("2026-01-06", 100m, 102m, 99m, null!, 1_000)),
            ["adjusted.acme.example"] = GoodPage,
        });
        var adjustedDefinition = AcmeDefinition.Replace("\"priceBasis\": \"raw\"", "\"priceBasis\": \"fullyAdjusted\"", StringComparison.Ordinal);
        using var runtime = CreateRuntime(handler, null);
        var providers = Activate(runtime, Definitions(("acme.json", AcmeDefinition), ("adjusted.json", adjustedDefinition)),
            Instance("acme-primary", "acme-api-key", priority: 1, baseUrlOverride: "https://primary.acme.example"),
            Instance("acme-adjusted", "acme-api-key", priority: 2, definitionPath: "adjusted.json", baseUrlOverride: "https://adjusted.acme.example"));
        _disposables.AddRange(providers);
        var gate = new SourcePolicyHistoricalDataProvider("composite", providers,
            new HistoricalSourcePolicy { PriceBasis = "raw", Use = "backtest" });

        var act = async () => await gate.GetDailyBarsAsync("AAPL", Monday, Friday);

        var thrown = (await act.Should().ThrowAsync<HistoricalSourceUnavailableException>()).Which;
        thrown.Result.Status.Should().Be("incomplete");
        thrown.Result.Bars.Should().BeEmpty("the partial raw observations are not promoted and adjusted ones never substitute");
        thrown.Message.Should().Contain("partial observations are not admitted").And.Contain("missing-field x1");
        handler.Requests.Should().NotContain(r => r.Uri.Host == "adjusted.acme.example");
    }

    [Fact]
    public async Task FailedEvidenceRetention_RefusesGovernedUse_ButKeepsExploratoryUseLabelled()
    {
        var providers = ActivateMany(StubHandler.Json(GoodPage), new FailingStore(),
            Instance("acme-us", "acme-api-key") with { PermittedUses = ["research", "valuation"] });
        var reader = new ResolvedHistoricalSourceReader(providers, observeHealth: false);

        var valuation = await reader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Valuation));
        var research = await reader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Research));

        valuation.Status.Should().Be("incomplete");
        valuation.Attempts.Should().ContainSingle().Which.AcquisitionStatus.Should().Be("evidence-retention-failed");
        valuation.Bars.Should().BeEmpty();
        research.Status.Should().Be("served");
        research.Acquisition!.Evidence.Should().Be(HistoricalEvidenceRetention.Failed);
        research.Acquisition.ReceiptId.Should().BeNull();
        research.Attempts.Single().Detail.Should().Contain("receipt could not be retained");
    }

    [Fact]
    public async Task EmptyAnswerWithoutRetainedEvidence_IsNotAdmittedWhereEvidenceIsRequired()
    {
        var failing = ActivateMany(StubHandler.Json(Page(null)), new FailingStore(),
            Instance("acme-us", "acme-api-key") with { PermittedUses = ["research", "valuation"] });
        var failingReader = new ResolvedHistoricalSourceReader(failing, observeHealth: false);

        var valuation = await failingReader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Valuation));
        var research = await failingReader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Research));

        valuation.Status.Should().Be("incomplete", "an unverified empty answer is not evidence of absence for a governed use");
        valuation.Attempts.Should().ContainSingle().Which.AcquisitionStatus.Should().Be("evidence-retention-failed");
        research.Status.Should().Be("empty");

        // Attested completeness also needs a retained receipt for an empty answer; here no store retains one.
        var unretained = new ResolvedHistoricalSourceReader(
            [ActivateOne(StubHandler.Json(Page(null)), Instance("acme-plain", "acme-api-key"))], observeHealth: false);
        var attested = await unretained.ReadAsync(Requirement("AAPL", HistoricalDataUse.Backtest) with
        { Completeness = HistoricalCompletenessRequirement.RequireAttestedComplete });
        attested.Status.Should().Be("incomplete");
        attested.Attempts.Should().ContainSingle().Which.AcquisitionStatus.Should().Be("evidence-retention-failed");
    }

    [Fact]
    public async Task NonTradingSessionRow_IsNotAnAcquisitionDefect_AndAnIlliquidSessionIsReportedAsCoverage()
    {
        // The vendor publishes a placeholder row for a Saturday (refused: no volume) and no row for
        // Wednesday, when the instrument did not trade.
        var body = Page(null,
            Row(Iso(Saturday), 100m, 100m, 100m, 100m, null!),
            Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000),
            Row("2026-01-06", 101m, 102m, 100m, 101m, 900),
            Row("2026-01-08", 101m, 103m, 100m, 102m, 1_100),
            Row("2026-01-09", 102m, 103m, 101m, 102m, 1_000));
        var provider = ActivateOne(StubHandler.Json(body), Instance("acme-us", "acme-api-key"));
        var reader = new ResolvedHistoricalSourceReader([provider], observeHealth: false);
        var requirement = new HistoricalSourceRequirement("AAPL", Saturday, Friday, null, null, HistoricalDataUse.Backtest);

        var withoutCalendar = await reader.ReadAsync(requirement);
        var withCalendar = await reader.ReadAsync(requirement, Weekdays);

        var explicitComplete = await reader.ReadAsync(requirement with
        {
            Completeness = HistoricalCompletenessRequirement.RequireComplete
        }, Weekdays);
        explicitComplete.Status.Should().Be("incomplete");
        explicitComplete.Attempts.Single().Coverage!.ObservedSessions.Should().Be(4);
        explicitComplete.Bars.Should().BeEmpty();

        withoutCalendar.Status.Should().Be("incomplete", "without a calendar every refusal may hide a session");
        withCalendar.Status.Should().Be("served");
        withCalendar.Acquisition!.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Partial, "the evidence is not rewritten");
        withCalendar.Attempts.Single().Detail.Should().Contain("outside the expected sessions");
        withCalendar.Coverage!.ExpectedSessions.Should().Be(5);
        withCalendar.Coverage.ObservedSessions.Should().Be(4);
        withCalendar.Coverage.MissingSessions.Should().Equal(new DateOnly(2026, 1, 7));
    }

    [Fact]
    public async Task PartialFailureMidPagination_RateLimit_AndLegacyProviders_AreClassified_AndNeverPromoted()
    {
        var handler = new StubHandler(request =>
        {
            var host = request.RequestUri!.Host;
            var query = request.RequestUri.Query;
            return host switch
            {
                "paged.acme.example" when !query.Contains("cursor=", StringComparison.Ordinal) =>
                    StubHandler.Ok(Page("p2", Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000))),
                "paged.acme.example" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                "throttled.acme.example" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                _ => StubHandler.Ok(GoodPage)
            };
        });
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var providers = ActivateMany(handler, store,
            Instance("acme-paged", "acme-api-key", priority: 1, baseUrlOverride: "https://paged.acme.example"),
            Instance("acme-throttled", "acme-api-key", priority: 2, baseUrlOverride: "https://throttled.acme.example"));
        var legacy = new LegacyProvider("legacy-vendor", 3);
        var reader = new ResolvedHistoricalSourceReader([.. providers, legacy], observeHealth: false);

        var backtest = await reader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Backtest));
        // The throttled instance now honours the vendor's back-off (on the test clock), so it is left out here.
        var attested = await new ResolvedHistoricalSourceReader([providers[0], legacy], observeHealth: false)
            .ReadAsync(Requirement("AAPL", HistoricalDataUse.Backtest) with
            {
                Completeness = HistoricalCompletenessRequirement.RequireAttestedComplete
            });

        backtest.Attempts.Select(a => (a.SourceId, a.Outcome, a.AcquisitionStatus)).Should().Equal(
            ("acme-paged", "failed", "unavailable"),
            ("acme-throttled", "failed", "rate-limited"),
            ("legacy-vendor", "served", "unattested"));
        backtest.Acquisition!.IsAttested.Should().BeFalse("a compiled adapter keeps working but is never presented as complete");
        backtest.Bars.Should().OnlyContain(b => b.Source == "legacy-vendor", "page one of the failed acquisition is never served");
        attested.HasBars.Should().BeFalse("attested completeness cannot be established by a compiled adapter");
        attested.Attempts.Last().Should().Match<HistoricalSourceAttempt>(a => a.Outcome == "incomplete" && a.AcquisitionStatus == "unattested");
        (await store.GetReceiptsAsync("acme-paged")).Receipts.Should().Contain(r => r.Outcome == "failed" && r.RejectionsByCode.ContainsKey("transport-failed"));
    }

    [Fact]
    public async Task CallerCancellation_Propagates_AndIsNeverRecordedAsAnAcquisitionOutcome()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return StubHandler.Ok(GoodPage);
        });
        var provider = ActivateMany(handler, store, Instance("acme-us", "acme-api-key")).Single();
        var reader = new ResolvedHistoricalSourceReader([provider], observeHealth: false);
        using var cts = new CancellationTokenSource();

        var pending = reader.ReadAsync(Requirement("AAPL", HistoricalDataUse.Backtest), cts.Token);
        cts.Cancel();

        await ((Func<Task>)(async () => await pending)).Should().ThrowAsync<OperationCanceledException>();
        (await store.GetReceiptsAsync("acme-us")).Receipts.Should().BeEmpty();
    }

    [Fact]
    public void GovernedUses_CannotAllowPartialAcquisitions_AndPoliciesRoundTripCompleteness()
    {
        new HistoricalSourcePolicy { Use = "valuation", Completeness = "allowPartial" }.Validate()
            .Should().ContainSingle(p => p.Contains("cannot allow partial", StringComparison.Ordinal));
        new HistoricalSourcePolicy { Use = "backtest", Completeness = "allowPartial" }.Validate().Should().BeEmpty();
        new HistoricalSourcePolicy { Completeness = "sometimes" }.Validate().Should().ContainSingle();

        var act = () => HistoricalSourceResolver.Resolve(Requirement("AAPL", HistoricalDataUse.Redistribution) with
        {
            Completeness = HistoricalCompletenessRequirement.AllowPartial
        }, []);
        act.Should().Throw<ArgumentException>();

        new HistoricalSourcePolicy { PriceBasis = "raw" }.Describe().Should().Be("basis=raw;currency=any;use=research",
            "feeds labelled before completeness existed keep their label");
        new HistoricalSourcePolicy { PriceBasis = "raw", Completeness = "attested" }.ToRequirement("AAPL", null, null)
            .EffectiveCompleteness.Should().Be(HistoricalCompletenessRequirement.RequireAttestedComplete);
        Requirement("AAPL", HistoricalDataUse.Research).EffectiveCompleteness.Should().Be(HistoricalCompletenessRequirement.AllowPartial);
        Requirement("AAPL", HistoricalDataUse.Valuation).EffectiveCompleteness.Should().Be(HistoricalCompletenessRequirement.RequireComplete);
    }

    // ── Downstream: composite routing and backfill ───────────────────────────────────────────

    [Fact]
    public async Task Composite_ReportsAnExplicitlyPartialAcceptance_InsteadOfCompletion()
    {
        var partial = ActivateOne(StubHandler.Json(PartialPage), Instance("acme-us", "acme-api-key", priority: 1));
        using var composite = new CompositeHistoricalDataProvider([partial], ownsProviders: false);
        var attempts = new List<BackfillRoutingAttempt>();
        var observed = new List<HistoricalAcquisitionAttestation>();

        var bars = await composite.GetDailyBarsAsync("AAPL", Monday, Friday, capture: null, CancellationToken.None,
            attempts.Add, observed.Add);

        bars.Should().HaveCount(2);
        attempts.Should().ContainSingle(a => a.Attempted).Which.Reason.Should().Be("completed-partial");
        observed.Should().ContainSingle().Which.RowsRejected.Should().Be(1);
    }

    [Fact]
    public async Task Composite_AcceptingStaleFallback_StillReportsItsAcquisitionEvidence()
    {
        var partial = ActivateOne(StubHandler.Json(PartialPage), Instance("acme-us", "acme-api-key", priority: 1));
        using var composite = new CompositeHistoricalDataProvider([partial], ownsProviders: false);
        var attempts = new List<BackfillRoutingAttempt>();
        var observed = new List<HistoricalAcquisitionAttestation>();

        // The newest bar (Friday 9 January) is months short of the requested end, so only stale data exists.
        var bars = await composite.GetDailyBarsAsync("AAPL", Monday, new DateOnly(2026, 4, 30), capture: null, CancellationToken.None,
            attempts.Add, observed.Add);

        bars.Should().HaveCount(2);
        attempts.Should().Contain(a => a.Reason == "stale-data-accepted");
        observed.Should().ContainSingle("the evidence of the bars actually returned is reported")
            .Which.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Partial);
    }

    [Fact]
    public async Task Backfill_ResearchPolicyKeepsLabelledPartialBars_BacktestPolicyRefusesThem_AndNoPolicyNeverPasses()
    {
        var partial = ActivateOne(StubHandler.Json(PartialPage), Instance("acme-us", "acme-api-key"));
        using var composite = new CompositeHistoricalDataProvider([partial], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite, partial]);

        var direct = await service.RunAsync(new AppBackfillRequest("acme-us", ["AAPL"], Monday, Friday), _pipeline);
        var routed = await service.RunAsync(new AppBackfillRequest("composite", ["AAPL"], Monday, Friday), _pipeline);
        var research = await service.RunAsync(new AppBackfillRequest("composite", ["AAPL"], Monday, Friday)
        { SourcePolicy = new HistoricalSourcePolicy { Use = "research" } }, _pipeline);
        await _pipeline.FlushAsync();
        var storedBeforeBacktest = _sink.StoredEvents.Count;
        var backtest = await service.RunAsync(new AppBackfillRequest("composite", ["AAPL"], Monday, Friday)
        { SourcePolicy = new HistoricalSourcePolicy { Use = "backtest" } }, _pipeline);
        await _pipeline.FlushAsync();

        // Without this evidence the admitted bars span the window and the symbol would pass.
        foreach (var run in new[] { direct, routed, research })
        {
            run.Success.Should().BeTrue(run.Error);
            var attempt = run.ProviderProvenance!.Acquisitions.Should().ContainSingle().Which;
            attempt.Completeness.Should().Be("Partial");
            attempt.RowsReceived.Should().Be(3);
            attempt.RowsAdmitted.Should().Be(2);
            attempt.RowsRejected.Should().Be(1);
            attempt.Gaps.Should().ContainSingle().Which.From.Should().Be(Monday.AddDays(2));
            attempt.ExpectedSessions.Should().BeNull();
            run.SymbolValidationSignals.Should().ContainSingle().Which.Should().Match<SymbolValidationSignal>(s =>
                s.Status != "Pass" && s.Reason!.Contains("explicitly partial") && s.Reason.Contains("missing-field x1"));
        }

        var refused = backtest.ProviderProvenance!.Acquisitions.Should().ContainSingle().Which;
        refused.Outcome.Should().Be("incomplete");
        refused.Completeness.Should().Be("Partial");
        refused.IntendedUse.Should().Be("Backtest");
        var store = new Meridian.Storage.Backfill.BackfillStatusStore(_root);
        await store.WriteAsync(backtest);
        var retained = store.TryReadRetainedResult(backtest.ProviderProvenance.ReceiptId);
        retained!.Receipt.Acquisitions.Should().BeEquivalentTo(backtest.ProviderProvenance.Acquisitions);
        backtest.Success.Should().BeFalse("a backtest requires a complete acquisition and none was available");
        _sink.StoredEvents.Count.Should().Be(storedBeforeBacktest, "nothing from the refused acquisition is written");
    }

    [Fact]
    public async Task Backfill_WithASessionCalendar_AdmitsARefusedNonTradingRowForBacktest()
    {
        var body = Page(null,
            Row(Iso(Saturday), 100m, 100m, 100m, 100m, null!),
            Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000));
        var provider = ActivateOne(StubHandler.Json(body), Instance("acme-us", "acme-api-key"));
        using var composite = new CompositeHistoricalDataProvider([provider], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite, provider])
        {
            ResolveSessionsAsync = (_, from, to, _) => Task.FromResult<HistoricalSessionSchedule?>(
                new HistoricalSessionSchedule("synthetic-weekdays", Weekdays.Where(d => d >= from && d <= to).ToArray()))
        };

        var result = await service.RunAsync(new AppBackfillRequest("composite", ["AAPL"], Saturday, Monday)
        { SourcePolicy = new HistoricalSourcePolicy { Use = "backtest" } }, _pipeline);
        await _pipeline.FlushAsync();

        result.Success.Should().BeTrue(result.Error);
        var acquisition = result.ProviderProvenance!.Acquisitions.Should().ContainSingle().Which;
        acquisition.Completeness.Should().Be("Partial");
        acquisition.ExpectedSessions.Should().Be(1);
        acquisition.ObservedSessions.Should().Be(1);
        acquisition.MissingSessions.Should().BeEmpty();
        result.SymbolValidationSignals.Should().ContainSingle().Which.Status.Should().Be("Pass");
        _sink.StoredEvents.Should().ContainSingle(e => e.Source == "acme-us");
    }

    [Fact]
    public async Task Backfill_ResumingFromCheckpoint_DoesNotPromoteAPartialAcquisitionToPass()
    {
        // Every weekday has an admitted bar, and Wednesday also has a refused duplicate row.
        var body = Page(null,
            Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000),
            Row("2026-01-06", 100m, 102m, 99m, 101m, 1_000),
            Row("2026-01-07", 100m, 102m, 99m, 101m, 1_000),
            Row("2026-01-07", 100m, 102m, 99m, null!, 1_000),
            Row("2026-01-08", 100m, 102m, 99m, 101m, 1_000),
            Row("2026-01-09", 100m, 102m, 99m, 101m, 1_000));
        var provider = ActivateOne(StubHandler.Json(body), Instance("acme-us", "acme-api-key"));
        var checkpoint = new Meridian.Storage.Backfill.BackfillStatusStore(Path.Combine(_root, "checkpoints"));
        using var service = new HistoricalBackfillService([provider], checkpointStore: checkpoint)
        {
            ResolveSessionsAsync = (_, from, to, _) => Task.FromResult<HistoricalSessionSchedule?>(
                new HistoricalSessionSchedule("synthetic-weekdays", Weekdays.Where(d => d >= from && d <= to).ToArray()))
        };
        var request = new AppBackfillRequest("acme-us", ["AAPL"], Monday, Friday);

        var first = await service.RunAsync(request, _pipeline);
        var resumed = await service.RunAsync(request with { ResumeFromCheckpoint = true }, _pipeline);

        foreach (var run in new[] { first, resumed })
        {
            run.Success.Should().BeTrue(run.Error);
            var attempt = run.ProviderProvenance!.Acquisitions.Should().ContainSingle().Which;
            attempt.Completeness.Should().Be("Partial");
            run.SymbolValidationSignals.Should().ContainSingle().Which.Should().Match<SymbolValidationSignal>(s =>
                s.Status == "Warn" && s.Reason!.Contains("explicitly partial"));
        }

        checkpoint.TryReadSymbolCoverage(Meridian.Infrastructure.Adapters.Core.DataGranularity.Daily, provider.Name, ((IHistoricalDataProvider)provider).CoverageFeed)!["AAPL"]
            .Should().NotContain(r => r.From <= new DateOnly(2026, 1, 7) && r.To >= new DateOnly(2026, 1, 7),
                "a session with refused rows is not recorded as covered");
    }

    [Fact]
    public void WithheldCoverage_IsLimitedToTheWindowEachPartialAcquisitionWasRequestedFor()
    {
        var undated = new HistoricalBackfillService.PartialAcquisition(
            new HistoricalAcquisitionAttestation("acme-us", HistoricalAcquisitionCompleteness.Partial, 6, 5, 1, 0,
                new Dictionary<string, int> { ["missing-field"] = 1 }, [new HistoricalAcquisitionGap(null, null, "missing-field", Dated: false)],
                HistoricalEvidenceRetention.NotRetained),
            Monday, Friday);
        var dated = new HistoricalBackfillService.PartialAcquisition(
            undated.Attestation with { Gaps = [new HistoricalAcquisitionGap(new DateOnly(2026, 1, 7), new DateOnly(2026, 1, 7), "missing-field")] },
            Monday, Friday);

        var laterPartition = HistoricalBackfillService.WithheldSessions([undated], new DateOnly(2026, 1, 12), new DateOnly(2026, 1, 16));
        laterPartition.All.Should().BeFalse();
        laterPartition.Dates.Should().BeEmpty("a later partition's complete acquisition keeps its coverage");

        var samePartition = HistoricalBackfillService.WithheldSessions([undated], Monday, Friday);
        samePartition.Dates.Should().BeEquivalentTo(Weekdays, "an undated refusal withholds only its own requested window");

        HistoricalBackfillService.WithheldSessions([dated], new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31))
            .Dates.Should().Equal(new DateOnly(2026, 1, 7));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Monday and Friday admitted, Wednesday refused: the admitted bars span the whole window.</summary>
    private static string PartialPage => Page(null,
        Row("2026-01-05", 100m, 102m, 99m, 101m, 1_000),
        Row("2026-01-07", 100m, 102m, 99m, null!, 1_000),
        Row("2026-01-09", 101m, 103m, 100m, 102m, 1_100));

    private static string MetaRow(string date) => Row(date, 300m, 305m, 298m, 302m, 2_000, ticker: "META");

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static HistoricalSourceRequirement Requirement(string symbol, HistoricalDataUse use)
        => new(symbol, Monday, Friday, null, null, use);

    private static StubHandler ByHost(Dictionary<string, string> pages)
        => new(request => pages.TryGetValue(request.RequestUri!.Host, out var page)
            ? StubHandler.Ok(page)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

    private DeclarativeConnectorRuntime CreateRuntime(
        StubHandler handler, IDeclarativeConnectorEvidenceStore? store, IDeclarativeInstrumentWindowSource? instrumentWindows = null)
        => new(new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = "synthetic-key" }), _ => handler,
            timeProvider: _clock, enableResilience: false, evidence: store, instrumentWindows: instrumentWindows);

    private static IReadOnlyList<DeclarativeHistoricalDataProvider> Activate(DeclarativeConnectorRuntime runtime, params DeclarativeConnectorInstanceConfig[] instances)
        => Activate(runtime, Definitions(("acme.json", AcmeDefinition)), instances);

    private static IReadOnlyList<DeclarativeHistoricalDataProvider> Activate(
        DeclarativeConnectorRuntime runtime, Func<string, string> definitions, params DeclarativeConnectorInstanceConfig[] instances)
    {
        var report = runtime.Discover(instances, definitions);
        report.Failures.Should().BeEmpty();
        return report.Instances.Select(descriptor =>
        {
            var provider = runtime.Activate(descriptor, out var failure);
            failure.Should().BeNull();
            return provider!;
        }).ToArray();
    }

    private IReadOnlyList<DeclarativeHistoricalDataProvider> ActivateMany(StubHandler handler, params DeclarativeConnectorInstanceConfig[] instances)
        => ActivateMany(handler, (IDeclarativeConnectorEvidenceStore?)null, instances);

    private IReadOnlyList<DeclarativeHistoricalDataProvider> ActivateMany(
        StubHandler handler, IDeclarativeConnectorEvidenceStore? store, params DeclarativeConnectorInstanceConfig[] instances)
    {
        var runtime = CreateRuntime(handler, store);
        _disposables.Add(runtime);
        var providers = Activate(runtime, instances);
        _disposables.AddRange(providers);
        return providers;
    }

    private DeclarativeHistoricalDataProvider ActivateOne(StubHandler handler, DeclarativeConnectorInstanceConfig instance)
        => ActivateMany(handler, (IDeclarativeConnectorEvidenceStore?)null, instance).Single();

    private sealed class LegacyProvider(string name, int priority) : IHistoricalDataProvider
    {
        public string Name => name;
        public string DisplayName => name;
        public string Description => "synthetic compiled adapter";
        public int Priority => priority;

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<HistoricalBar>>(
                [new HistoricalBar(symbol, Monday, 100m, 101m, 99m, 100.5m, 1_000, Source: name, PriceBasis: HistoricalPriceBasis.Raw)]);
    }

    private sealed class FixedWindowSource(params DeclarativeInstrumentWindow[] windows) : IDeclarativeInstrumentWindowSource
    {
        public string Name => "security-master";

        public Task<IReadOnlyList<DeclarativeInstrumentWindow>> GetWindowsAsync(
            string canonicalSymbol, IReadOnlyCollection<string> providerKeys, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DeclarativeInstrumentWindow>>(
                windows.Where(w => string.Equals(w.CanonicalSymbol, canonicalSymbol, StringComparison.OrdinalIgnoreCase)).ToArray());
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
