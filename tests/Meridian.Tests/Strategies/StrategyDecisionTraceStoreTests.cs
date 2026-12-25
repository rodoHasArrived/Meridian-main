using System.Text;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A run's decision trace is retained as it is recorded: changed decisions only, durably, bounded
/// with an explicit marker, and readable after a crash up to the last decision retained.
/// </summary>
public sealed class StrategyDecisionTraceStoreTests : IDisposable
{
    private const string RunId = "trace-run-1";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-decision-traces", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Capture_AppendsOnlyNewOrChangedDecisions_AndTheLatestVersionWins()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var source = new TraceSource();
        var capture = await StrategyDecisionTraceCapture.OpenAsync(store, RunId,
            orderId => ($"mlt-{RunId}-{orderId:N}", orderId));

        var entry = source.Add("SPY", StrategyDecisionOutcome.Enter);
        (await capture.CaptureAsync(source)).Should().Be(1);
        (await capture.CaptureAsync(source)).Should().Be(0, "nothing changed since the last capture");

        var orderId = Guid.NewGuid();
        source.Replace(entry with { OrderId = orderId });
        source.Add("QQQ", StrategyDecisionOutcome.Enter);
        (await capture.CaptureAsync(source)).Should().Be(2, "the linked entry is a new version and QQQ is new");

        var load = await store.LoadAsync(RunId);
        load.RetainedLines.Should().Be(3);
        load.IsTruncated.Should().BeFalse();
        load.Decisions.Select(static line => line.Decision!.Input.SubjectId).Should().Equal("SPY", "QQQ");
        var spy = load.Decisions[0];
        spy.Decision!.OrderId.Should().Be(orderId, "the later version of the decision supersedes the first");
        spy.ClientOrderId.Should().Be($"mlt-{RunId}-{orderId:N}");
        spy.IntentId.Should().Be(orderId);
        load.Decisions[1].ClientOrderId.Should().BeNull("a decision without an order has no order identities");
        load.Decisions.Select(static line => line.Sequence).Should().Equal(2L, 3L);
    }

    [Fact]
    public async Task Load_RoundTripsTheDecisionRecord()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var source = new TraceSource();
        var recorded = source.Add("SPY", StrategyDecisionOutcome.Exit) with { IntendedQuantity = -10, ReferencePrice = 101.5m };
        source.Replace(recorded);
        await (await StrategyDecisionTraceCapture.OpenAsync(store, RunId)).CaptureAsync(source);

        var read = (await store.LoadAsync(RunId)).Decisions.Should().ContainSingle().Subject.Decision!;
        read.SignalId.Should().Be(recorded.SignalId);
        read.Decision.Score.Should().Be(StrategyDecisionOutcome.Exit);
        read.IntendedQuantity.Should().Be(-10);
        read.ReferencePrice.Should().Be(101.5m);
        read.Decision.Trace.EvaluatedAt.Should().Be(recorded.Decision.Trace.EvaluatedAt);
        var reason = read.Decision.Reasons.Should().ContainSingle().Subject;
        reason.ReasonCode.Should().Be("ENTRY_GATE_PASSED");
        reason.Severity.Should().Be(DecisionSeverity.Warning);
        reason.EvidenceRefs.Should().Equal("PRICE=101.5");
    }

    [Fact]
    public async Task CrashMidWrite_KeepsEveryDecisionRetainedBeforeIt_AndLaterAppendsStayReadable()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var source = new TraceSource();
        var capture = await StrategyDecisionTraceCapture.OpenAsync(store, RunId);
        source.Add("SPY", StrategyDecisionOutcome.Enter);
        source.Add("QQQ", StrategyDecisionOutcome.Enter);
        await capture.CaptureAsync(source);

        // The host died part-way through its next write: a torn line with no newline.
        await File.AppendAllTextAsync(store.PathFor(RunId), "{\"kind\":\"decision\",\"runId\":\"trace-", Encoding.UTF8);
        var afterCrash = await store.LoadAsync(RunId);
        afterCrash.Decisions.Should().HaveCount(2, "every decision retained before the crash survives it");
        afterCrash.UnreadableLines.Should().Be(1, "the torn line is counted, not repaired or silently dropped");

        // The next activation continues the same history; its first line is not glued to the tear.
        var resumed = await StrategyDecisionTraceCapture.OpenAsync(store, RunId);
        var next = new TraceSource();
        next.Add("IWM", StrategyDecisionOutcome.Enter);
        (await resumed.CaptureAsync(next)).Should().Be(1);

        var load = await store.LoadAsync(RunId);
        load.Decisions.Select(static line => line.Decision!.Input.SubjectId).Should().Equal("SPY", "QQQ", "IWM");
        load.UnreadableLines.Should().Be(1);
        load.Decisions[2].Sequence.Should().Be(4, "sequence counts every line, the torn one included");
    }

    [Fact]
    public async Task ReachingTheCap_AppendsOneTruncationMarker_AndRetainsNothingAfterIt()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var source = new TraceSource();
        var capture = await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxLines: 2);
        source.Add("SPY", StrategyDecisionOutcome.Enter);
        await capture.CaptureAsync(source);
        source.Add("QQQ", StrategyDecisionOutcome.Enter);
        source.Add("IWM", StrategyDecisionOutcome.Enter);

        (await capture.CaptureAsync(source)).Should().Be(1, "only one line fits under the cap");
        capture.IsTruncated.Should().BeTrue();
        source.Add("DIA", StrategyDecisionOutcome.Enter);
        (await capture.CaptureAsync(source)).Should().Be(0);

        var load = await store.LoadAsync(RunId);
        load.Decisions.Select(static line => line.Decision!.Input.SubjectId).Should().Equal("SPY", "QQQ");
        load.IsTruncated.Should().BeTrue();
        load.Truncation!.Cap.Should().Be(2);
        load.Truncation.Note.Should().Contain("not retained");
        load.RetainedLines.Should().Be(3, "two decisions and one marker");

        // A later activation of the same run respects the marker.
        var resumed = await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxLines: 2);
        resumed.IsTruncated.Should().BeTrue();
        (await resumed.CaptureAsync(source)).Should().Be(0);
        (await store.LoadAsync(RunId)).RetainedLines.Should().Be(3);
    }

    [Fact]
    public async Task CapCountsLinesAcrossActivations()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var first = new TraceSource();
        first.Add("SPY", StrategyDecisionOutcome.Enter);
        await (await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxLines: 2)).CaptureAsync(first);

        var second = new TraceSource();
        second.Add("QQQ", StrategyDecisionOutcome.Enter);
        second.Add("IWM", StrategyDecisionOutcome.Enter);
        var resumed = await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxLines: 2);
        (await resumed.CaptureAsync(second)).Should().Be(1);

        var load = await store.LoadAsync(RunId);
        load.Decisions.Should().HaveCount(2);
        load.IsTruncated.Should().BeTrue();
    }

    [Fact]
    public async Task ReachingTheByteCap_AppendsTheMarker_EvenWhenFewLinesAreRetained()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var source = new TraceSource();
        var one = StrategyDecisionTraceCapture.MeasureLine(new StoredStrategyDecisionTrace(
            StoredStrategyDecisionTraceKinds.Decision, RunId, 1, DateTimeOffset.UtcNow, source.Add("SPY", StrategyDecisionOutcome.Enter)));
        var capture = await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxBytes: one + one / 2);

        source.Add("QQQ", StrategyDecisionOutcome.Enter);
        (await capture.CaptureAsync(source)).Should().Be(1, "only one line fits in the byte budget");
        capture.IsTruncated.Should().BeTrue();

        var load = await store.LoadAsync(RunId);
        load.Decisions.Should().ContainSingle().Which.Decision!.Input.SubjectId.Should().Be("SPY");
        load.Truncation!.Note.Should().Contain("byte(s) of decision history").And.Contain("not retained");
        load.Truncation.Cap.Should().Be(1, "the marker records how many decision lines were retained");
        load.RetainedBytes.Should().Be(new FileInfo(store.PathFor(RunId)).Length);
    }

    [Fact]
    public async Task ByteCapCountsBytesAcrossActivations()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var first = new TraceSource();
        var spy = first.Add("SPY", StrategyDecisionOutcome.Enter);
        var one = StrategyDecisionTraceCapture.MeasureLine(new StoredStrategyDecisionTrace(
            StoredStrategyDecisionTraceKinds.Decision, RunId, 1, DateTimeOffset.UtcNow, spy));
        await (await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxBytes: one + one / 2)).CaptureAsync(first);

        var second = new TraceSource();
        second.Add("QQQ", StrategyDecisionOutcome.Enter);
        var resumed = await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxBytes: one + one / 2);
        (await resumed.CaptureAsync(second)).Should().Be(0, "the earlier activation already used most of the budget");
        (await store.LoadAsync(RunId)).IsTruncated.Should().BeTrue();
    }

    [Fact]
    public async Task Abandon_AppendsAMarkerNamingWhy_AndStopsTheCapture()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var source = new TraceSource();
        var capture = await StrategyDecisionTraceCapture.OpenAsync(store, RunId);
        source.Add("SPY", StrategyDecisionOutcome.Enter);
        await capture.CaptureAsync(source);

        await capture.AbandonAsync("the trace source threw");
        source.Add("QQQ", StrategyDecisionOutcome.Enter);
        (await capture.CaptureAsync(source)).Should().Be(0);
        await capture.AbandonAsync("a second reason");

        var load = await store.LoadAsync(RunId);
        load.Decisions.Should().ContainSingle();
        load.Truncation!.Note.Should().Contain("the trace source threw");
        load.RetainedLines.Should().Be(2, "one decision and exactly one marker");
    }

    [Fact]
    public async Task A_NaN_reason_weight_is_retained_rather_than_failing_the_append()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var source = new TraceSource();
        var record = source.Add("SPY", StrategyDecisionOutcome.Enter);
        source.Replace(record with
        {
            Decision = record.Decision with
            {
                Reasons = [new DecisionReason("score", double.NaN, "SCORE", "Computed score was undefined")]
            }
        });

        (await (await StrategyDecisionTraceCapture.OpenAsync(store, RunId)).CaptureAsync(source)).Should().Be(1);
        double.IsNaN((await store.LoadAsync(RunId)).Decisions.Single().Decision!.Decision.Reasons.Single().Weight)
            .Should().BeTrue();
    }

    [Fact]
    public async Task Capture_with_no_room_left_appends_only_the_marker()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var first = new TraceSource();
        first.Add("SPY", StrategyDecisionOutcome.Enter);
        first.Add("QQQ", StrategyDecisionOutcome.Enter);
        await (await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxLines: 5)).CaptureAsync(first);

        // A later activation opened with a smaller cap than the history already holds.
        var resumed = await StrategyDecisionTraceCapture.OpenAsync(store, RunId, maxLines: 1);
        var next = new TraceSource();
        next.Add("IWM", StrategyDecisionOutcome.Enter);
        (await resumed.CaptureAsync(next)).Should().Be(0);

        var load = await store.LoadAsync(RunId);
        load.Decisions.Should().HaveCount(2);
        load.IsTruncated.Should().BeTrue();
    }

    [Fact]
    public async Task FailedAppend_MarksNothingRetained_SoTheNextCaptureRetriesIt()
    {
        var inner = new JsonlStrategyDecisionTraceStore(_root);
        var flaky = new FailingOnceStore(inner);
        var source = new TraceSource();
        var capture = await StrategyDecisionTraceCapture.OpenAsync(flaky, RunId);
        source.Add("SPY", StrategyDecisionOutcome.Enter);

        var failed = () => capture.CaptureAsync(source);
        await failed.Should().ThrowAsync<IOException>();
        (await capture.CaptureAsync(source)).Should().Be(1);

        (await inner.LoadAsync(RunId)).Decisions.Should().ContainSingle();
    }

    [Fact]
    public async Task RetainCompleted_RetainsNothingForAStrategyWithoutATrace()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        (await StrategyDecisionTraceCapture.RetainCompletedAsync(store, RunId, new object())).Should().BeFalse();
        (await store.LoadAsync(RunId)).Should().BeSameAs(StrategyDecisionTraceLoad.Empty);
        File.Exists(store.PathFor(RunId)).Should().BeFalse();
    }

    [Fact]
    public async Task Append_RefusesALineFromAnotherRun()
    {
        var store = new JsonlStrategyDecisionTraceStore(_root);
        var line = new StoredStrategyDecisionTrace(StoredStrategyDecisionTraceKinds.Truncated, "other-run", 1, DateTimeOffset.UtcNow);
        var append = () => store.AppendAsync(RunId, [line]);
        await append.Should().ThrowAsync<ArgumentException>();
    }

    internal static StrategyDecisionRecord Decision(string symbol, StrategyDecisionOutcome outcome)
    {
        var signalId = Guid.NewGuid();
        return new StrategyDecisionRecord(
            signalId,
            new DecisionInput(symbol, "symbol", "strategy-design-trace"),
            new DecisionResult<StrategyDecisionOutcome>(
                outcome,
                [new DecisionReason("price-gate", 1.0, "ENTRY_GATE_PASSED", "Price gate passed (PRICE=101.5)",
                    DecisionSeverity.Warning, ["PRICE=101.5"])],
                new DecisionTrace("1.0.0", "test-kernel", new DateTimeOffset(2026, 1, 5, 21, 0, 0, TimeSpan.Zero),
                    signalId.ToString("N"))),
            IntendedQuantity: 10,
            ReferencePrice: 101.5m);
    }

    internal sealed class TraceSource : IStrategyDecisionTraceSource
    {
        private readonly List<StrategyDecisionRecord> _records = [];

        public IReadOnlyList<StrategyDecisionRecord> DecisionTraces => _records;

        public StrategyDecisionRecord Add(string symbol, StrategyDecisionOutcome outcome)
        {
            var record = Decision(symbol, outcome);
            _records.Add(record);
            return record;
        }

        public void Replace(StrategyDecisionRecord record) =>
            _records[_records.FindIndex(existing => existing.SignalId == record.SignalId)] = record;
    }

    private sealed class FailingOnceStore(IStrategyDecisionTraceStore inner) : IStrategyDecisionTraceStore
    {
        private bool _failed;

        public Task AppendAsync(string runId, IReadOnlyList<StoredStrategyDecisionTrace> lines, CancellationToken ct = default)
        {
            if (_failed)
                return inner.AppendAsync(runId, lines, ct);
            _failed = true;
            throw new IOException("disk full");
        }

        public Task<StrategyDecisionTraceLoad> LoadAsync(string runId, CancellationToken ct = default) => inner.LoadAsync(runId, ct);
    }
}
