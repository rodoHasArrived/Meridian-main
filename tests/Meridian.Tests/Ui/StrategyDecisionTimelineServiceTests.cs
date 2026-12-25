using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The decision-to-fill timeline joins a run's decisions to the records other read models retain
/// and names every link no retained record establishes, instead of leaving it out.
/// </summary>
public sealed class StrategyDecisionTimelineServiceTests : IDisposable
{
    private static readonly StrategyRunReadScope LegacyScope = new(null, null);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-decision-timeline", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task CompletedPaperRun_JoinsSignalOrderAuditFillAndPosting()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var service = new StrategyDecisionTimelineService(ReadService(fixture), traces);
        var requested = new List<string>();
        var clientOrderId = fixture.Submitted.Single().ClientOrderId!;

        var timeline = (await service.GetAsync(run.RunId, LegacyScope, signalId: null, offset: null, limit: null,
            (orderId, _) =>
            {
                requested.Add(orderId);
                return Task.FromResult(Audit(new AuditTrailTimelineEntryDto(
                    "audit-1", DateTimeOffset.Parse("2026-11-10T15:00:01Z"), "Order", orderId, "Order", "OrderSubmitted", "Filled",
                    OrderId: orderId, ActionLedgerSource: "ExecutionAuditTrail")));
            }))!;

        timeline.Mode.Should().Be(StrategyRunMode.Paper);
        timeline.TraceRetained.Should().BeTrue();
        timeline.TotalDecisions.Should().Be(2);
        timeline.Truncated.Should().BeFalse();
        requested.Should().Equal([clientOrderId], "only the decision with an order is joined to the audit, by its client order id");

        var entered = timeline.Decisions[0];
        entered.ClientOrderId.Should().Be(clientOrderId);
        entered.Conditions.Should().ContainSingle().Which.ReasonCode.Should().Be("ENTRY_GATE_PASSED");
        entered.Steps.Select(static step => step.Stage).Should().Equal(
            StrategyDecisionTimelineStages.Signal,
            StrategyDecisionTimelineStages.Intent,
            StrategyDecisionTimelineStages.Risk,
            StrategyDecisionTimelineStages.Broker,
            StrategyDecisionTimelineStages.Fill,
            StrategyDecisionTimelineStages.Posting);
        Step(entered, StrategyDecisionTimelineStages.Intent).References!["clientOrderId"].Should().Be(clientOrderId);
        var risk = Step(entered, StrategyDecisionTimelineStages.Risk);
        risk.Status.Should().Be(StrategyDecisionTimelineStepStatuses.NotRetained,
            "the audit holds no risk record for this order, and the timeline says so rather than omitting the stage");
        risk.Detail.Should().Contain("clean pass");
        var broker = Step(entered, StrategyDecisionTimelineStages.Broker);
        broker.Status.Should().Be(StrategyDecisionTimelineStepStatuses.Retained);
        broker.References!["auditId"].Should().Be("audit-1");

        var completed = (await fixture.Runs.GetRunByIdAsync(run.RunId))!;
        var fill = completed.Metrics!.Fills.Single();
        var fillStep = Step(entered, StrategyDecisionTimelineStages.Fill);
        fillStep.Status.Should().Be(StrategyDecisionTimelineStepStatuses.Retained);
        fillStep.References!["fillId"].Should().Be(fill.FillId.ToString("D"));
        fillStep.References["orderId"].Should().Be(entered.OrderId!.Value.ToString("D"));
        var posting = Step(entered, StrategyDecisionTimelineStages.Posting);
        posting.Status.Should().Be(StrategyDecisionTimelineStepStatuses.Retained);
        posting.References!["fillId"].Should().Be(fill.FillId.ToString("D"));
        posting.References["idempotencyKey"].Should().Be($"strategy-run:{run.RunId}:{fill.FillId:D}:fill");

        var held = timeline.Decisions[1];
        held.OrderId.Should().BeNull();
        held.Steps.Select(static step => step.Stage).Should().Equal(StrategyDecisionTimelineStages.Signal, StrategyDecisionTimelineStages.Intent);
        var none = Step(held, StrategyDecisionTimelineStages.Intent);
        none.Status.Should().Be(StrategyDecisionTimelineStepStatuses.NotApplicable);
        none.Detail.Should().Contain("position slot", "the reason the decision placed no order is shown");
    }

    [Fact]
    public async Task SubmittedOrder_ShowsTheCleanRiskPassItRoutedOn_FromItsSubmissionRecord()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var service = new StrategyDecisionTimelineService(ReadService(fixture), traces);
        var submittedAt = DateTimeOffset.Parse("2026-11-10T15:00:01Z");

        var timeline = (await service.GetAsync(run.RunId, LegacyScope, null, null, null,
            (orderId, _) => Task.FromResult(Audit(new AuditTrailTimelineEntryDto(
                "audit-submit", submittedAt, "Order", orderId, "Order", "OrderSubmitted", "Filled",
                OrderId: orderId, ActionLedgerSource: "ExecutionAuditTrail",
                Metadata: new Dictionary<string, string>
                {
                    ["risk.decision"] = "Approved",
                    ["risk.rules.evaluated"] = "2",
                    ["risk.rule.0.name"] = "MaxPositionSize",
                    ["risk.rule.0.outcome"] = "Passed",
                    ["risk.rule.1.name"] = "DailyLossLimit",
                    ["risk.rule.1.outcome"] = "Passed"
                })))))!;

        var entered = timeline.Decisions[0];
        var risk = Step(entered, StrategyDecisionTimelineStages.Risk);
        risk.Status.Should().Be(StrategyDecisionTimelineStepStatuses.Retained,
            "the submission record carries the verdict the OMS routed on, so a clean pass is no longer missing");
        risk.Title.Should().Be("Pre-trade risk passed");
        risk.OccurredAt.Should().Be(submittedAt);
        risk.Detail.Should().Contain("2 rule(s) evaluated: MaxPositionSize (Passed), DailyLossLimit (Passed).");
        risk.References!["riskDecision"].Should().Be("Approved");
        risk.References["auditId"].Should().Be("audit-submit");
        Step(entered, StrategyDecisionTimelineStages.Broker).References!["auditId"].Should().Be("audit-submit",
            "the same record is still the order's broker submission");
        timeline.CoverageNote.Should().Contain("the verdict on each order it submitted");
    }

    [Theory]
    [InlineData("evaluated", "Pre-trade risk passed", "2 rule(s) evaluated: MaxPositionSize (Passed), DailyLossLimit (NotApplicable).")]
    [InlineData("unreported", "Pre-trade risk passed", "reported no individual rule evaluations")]
    [InlineData("no-validator", "Pre-trade risk not evaluated", "no risk validator configured")]
    public async Task SubmittedOrder_ReadsTheVerdictTheOmsWritesOnItsSubmissionRecord(
        string verdictCase, string expectedTitle, string expectedDetail)
    {
        RiskValidationResult? verdict = verdictCase switch
        {
            "evaluated" => new RiskValidationResult
            {
                IsApproved = true,
                Evaluations =
                [
                    new RiskRuleEvaluation("MaxPositionSize", RiskRuleOutcome.Passed, ObservedValue: 10m, LimitValue: 1_000m),
                    new RiskRuleEvaluation("DailyLossLimit", RiskRuleOutcome.NotApplicable)
                ]
            },
            "unreported" => new RiskValidationResult { IsApproved = true },
            _ => null
        };
        // The metadata comes from the OMS's own writer for OrderSubmitted, not hand-typed keys, so a
        // change to those keys breaks this join instead of silently dropping the clean pass.
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Meridian.Execution.OrderManagement.OrderAuditMetadata.AppendRiskEvaluationMetadata(metadata, verdict);
        var (run, fixture, traces) = await RunPaperAsync();
        var service = new StrategyDecisionTimelineService(ReadService(fixture), traces);

        var timeline = (await service.GetAsync(run.RunId, LegacyScope, null, null, null,
            (orderId, _) => Task.FromResult(Audit(new AuditTrailTimelineEntryDto(
                "audit-submit", DateTimeOffset.Parse("2026-11-10T15:00:01Z"), "Order", orderId, "Order", "OrderSubmitted", "Filled",
                OrderId: orderId, ActionLedgerSource: "ExecutionAuditTrail", Metadata: metadata)))))!;

        var risk = Step(timeline.Decisions[0], StrategyDecisionTimelineStages.Risk);
        risk.Status.Should().Be(StrategyDecisionTimelineStepStatuses.Retained);
        risk.Title.Should().Be(expectedTitle);
        risk.Detail.Should().Contain(expectedDetail);
        risk.References!["riskDecision"].Should().Be(verdict?.Decision.ToString() ?? "NotEvaluated");
    }

    [Fact]
    public async Task SubmissionRoutedWithoutAValidator_IsShownAsNotEvaluated_AndWarningsKeepTheirOwnStep()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var service = new StrategyDecisionTimelineService(ReadService(fixture), traces);

        var timeline = (await service.GetAsync(run.RunId, LegacyScope, null, null, null,
            (orderId, _) => Task.FromResult(Audit(
                new AuditTrailTimelineEntryDto(
                    "audit-warn", DateTimeOffset.Parse("2026-11-10T15:00:00Z"), "Order", orderId, "Risk", "RiskWarningsFlagged", "Flagged",
                    OrderId: orderId, Message: "Position near cap"),
                new AuditTrailTimelineEntryDto(
                    "audit-submit", DateTimeOffset.Parse("2026-11-10T15:00:01Z"), "Order", orderId, "Order", "OrderSubmitted", "Accepted",
                    OrderId: orderId, Metadata: new Dictionary<string, string> { ["risk.decision"] = "NotEvaluated" })))))!;

        var risk = timeline.Decisions[0].Steps.Where(static step => step.Stage == StrategyDecisionTimelineStages.Risk).ToArray();
        risk.Select(static step => step.References!["auditId"]).Should().Equal("audit-warn", "audit-submit");
        risk[1].Title.Should().Be("Pre-trade risk not evaluated");
        risk[1].Detail.Should().Contain("no risk validator");
    }

    [Fact]
    public async Task ClientOrderIdFilter_OpensTheDecisionThatPlacedThatOrder()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var service = new StrategyDecisionTimelineService(ReadService(fixture), traces);
        var clientOrderId = fixture.Submitted.Single().ClientOrderId!;

        var own = (await service.GetAsync(run.RunId, LegacyScope, null, null, null, null, clientOrderId: clientOrderId))!;
        own.TotalDecisions.Should().Be(1);
        own.Decisions.Should().ContainSingle().Which.ClientOrderId.Should().Be(clientOrderId);

        var other = (await service.GetAsync(run.RunId, LegacyScope, null, null, null, null, clientOrderId: "mlt-other-order"))!;
        other.TotalDecisions.Should().Be(0, "an order this run's trace does not name opens no decision");
        other.TraceRetained.Should().BeTrue();
    }

    [Fact]
    public async Task CallerWithoutAuditAccess_SeesTheAuditStagesAsUnavailable_NotAsMissing()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var service = new StrategyDecisionTimelineService(ReadService(fixture), traces);

        var timeline = (await service.GetAsync(run.RunId, LegacyScope, null, null, null, readOrderAudit: null))!;

        var entered = timeline.Decisions[0];
        Step(entered, StrategyDecisionTimelineStages.Risk).Status.Should().Be(StrategyDecisionTimelineStepStatuses.Unavailable);
        Step(entered, StrategyDecisionTimelineStages.Broker).Status.Should().Be(StrategyDecisionTimelineStepStatuses.Unavailable);
    }

    [Fact]
    public async Task Pages_AndFiltersToOneSignal()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var service = new StrategyDecisionTimelineService(ReadService(fixture), traces);

        var second = (await service.GetAsync(run.RunId, LegacyScope, null, offset: 1, limit: 1, null))!;
        second.TotalDecisions.Should().Be(2);
        second.Offset.Should().Be(1);
        second.Limit.Should().Be(1);
        var onlyHeld = second.Decisions.Should().ContainSingle().Subject;
        onlyHeld.SubjectId.Should().Be("MSFT");

        var filtered = (await service.GetAsync(run.RunId, LegacyScope, onlyHeld.SignalId, null, null, null))!;
        filtered.TotalDecisions.Should().Be(1);
        filtered.Decisions.Should().ContainSingle().Which.SignalId.Should().Be(onlyHeld.SignalId);

        var past = (await service.GetAsync(run.RunId, LegacyScope, null, offset: 50, limit: 5_000, null))!;
        past.Decisions.Should().BeEmpty();
        past.Offset.Should().Be(2, "an offset past the end is clamped");
        past.Limit.Should().Be(StrategyDecisionTimelineService.MaximumLimit);
    }

    [Fact]
    public async Task RunWithoutATrace_IsReportedAsNotRetained_AndAnUnknownRunIsNotFound()
    {
        var (run, fixture, _) = await RunPaperAsync();
        var emptyStore = new JsonlStrategyDecisionTraceStore(Path.Combine(_root, "elsewhere"));
        var service = new StrategyDecisionTimelineService(ReadService(fixture), emptyStore);

        var timeline = (await service.GetAsync(run.RunId, LegacyScope, null, null, null, null))!;
        timeline.TraceRetained.Should().BeFalse();
        timeline.TotalDecisions.Should().Be(0);
        timeline.CoverageNote.Should().Contain("not retained");

        (await service.GetAsync("no-such-run", LegacyScope, null, null, null, null)).Should().BeNull();
    }

    [Fact]
    public async Task TruncatedTrace_IsFlaggedWithItsNote()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var capture = await StrategyDecisionTraceCapture.OpenAsync(traces, run.RunId, maxLines: 2);
        var more = new StrategyDecisionTraceStoreTests.TraceSource();
        more.Add("IWM", Meridian.Contracts.RuleEvaluation.StrategyDecisionOutcome.Enter);
        await capture.CaptureAsync(more);

        var timeline = (await new StrategyDecisionTimelineService(ReadService(fixture), traces)
            .GetAsync(run.RunId, LegacyScope, null, null, null, null))!;
        timeline.Truncated.Should().BeTrue();
        timeline.TruncationNote.Should().Contain("retention cap");
        timeline.TotalDecisions.Should().Be(2);
    }

    [Fact]
    public async Task GovernedPostedLedger_JoinsTheFillToItsExecutionPostingKey_AndTheBrokerExecutionId()
    {
        var (run, fixture, traces) = await RunPaperAsync();
        var completed = (await fixture.Runs.GetRunByIdAsync(run.RunId))!;
        var fill = completed.Metrics!.Fills.Single();
        const string Scope = "tenant-a:company-a:book-1";
        var governedKey = $"execution:{Scope}:{fill.FillId:D}:trade";
        var posted = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
        posted.PostLines(fill.FilledAt, "Governed trade posting", SecurityTradePostingProjector.Commission(1m, "account"),
            new JournalEntryMetadata(ActivityType: "trade", Symbol: fill.Symbol, OrderId: fill.OrderId, FillId: fill.FillId,
                IdempotencyKey: governedKey));
        var service = new StrategyDecisionTimelineService(ReadService(fixture, new PostedLedger(posted)), traces);

        var timeline = (await service.GetAsync(run.RunId, LegacyScope, null, null, null,
            (orderId, _) => Task.FromResult(Audit(new AuditTrailTimelineEntryDto(
                "audit-fill", fill.FilledAt, "Order", orderId, "Execution", "ExecutionReport", "Filled",
                OrderId: orderId, Metadata: new Dictionary<string, string> { ["executionId"] = "EX-42" })))))!;

        var entered = timeline.Decisions[0];
        Step(entered, StrategyDecisionTimelineStages.Broker).References!["executionId"].Should().Be("EX-42",
            "the broker's execution id is a fill reference of its own");
        Step(entered, StrategyDecisionTimelineStages.Fill).References!["fillId"].Should().Be(fill.FillId.ToString("D"));
        var posting = Step(entered, StrategyDecisionTimelineStages.Posting);
        posting.Status.Should().Be(StrategyDecisionTimelineStepStatuses.Retained);
        posting.References!["idempotencyKey"].Should().Be(governedKey,
            "the governed posting is joined by the same fill id the run, the trace and the OMS carry");
        posting.References["fillId"].Should().Be(fill.FillId.ToString("D"));
    }

    [Fact]
    public async Task ActiveRun_WithoutFillRows_UsesTheJournalForTheFill_OrSaysNeitherIsRetained()
    {
        var traces = new JsonlStrategyDecisionTraceStore(_root);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = StrategyRunEntry.Start("tracing-strategy", "Tracing strategy", RunType.Paper);
        var fixture = new LiveStrategyRunSessionDecisionTraceTests.Fixture(_root, run, traces,
            new LiveStrategyRunSessionDecisionTraceTests.GatedFeed(release.Task, LiveStrategyRunSessionDecisionTraceTests.TradeAt(0, 101m)))
        { FillPrice = 101m };
        await fixture.Runs.RecordRunAsync(run);
        using var stop = new CancellationTokenSource();
        var running = fixture.Session.ExecuteAsync(stop.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((await traces.LoadAsync(run.RunId)).Decisions.Count == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            // Without a journal naming the fill, both the fill and its posting are explicitly missing.
            var bare = (await new StrategyDecisionTimelineService(ReadService(fixture), traces)
                .GetAsync(run.RunId, LegacyScope, null, null, null, null))!;
            var item = bare.Decisions.Should().ContainSingle().Subject;
            Step(item, StrategyDecisionTimelineStages.Fill).Status.Should().Be(StrategyDecisionTimelineStepStatuses.NotRetained);
            var noPosting = Step(item, StrategyDecisionTimelineStages.Posting);
            noPosting.Status.Should().Be(StrategyDecisionTimelineStepStatuses.NotRetained,
                "a missing fill does not hide the posting stage");
            noPosting.References!["orderId"].Should().Be(item.OrderId!.Value.ToString("D"));

            // The posted journal already names the fill while the run is still running.
            var fillId = Guid.NewGuid();
            var posted = new Meridian.Ledger.Ledger(LedgerPolicy.Trading());
            posted.PostLines(DateTimeOffset.UtcNow, "Governed trade posting", SecurityTradePostingProjector.Commission(1m, "account"),
                new JournalEntryMetadata(ActivityType: "trade", Symbol: "AAPL", OrderId: item.OrderId, FillId: fillId,
                    IdempotencyKey: $"execution:scope:{fillId:D}:trade"));
            var journaled = (await new StrategyDecisionTimelineService(ReadService(fixture, new PostedLedger(posted)), traces)
                .GetAsync(run.RunId, LegacyScope, null, null, null, null))!.Decisions.Single();
            var fillStep = Step(journaled, StrategyDecisionTimelineStages.Fill);
            fillStep.Status.Should().Be(StrategyDecisionTimelineStepStatuses.Retained);
            fillStep.Source.Should().Be("RunLedger");
            fillStep.References!["fillId"].Should().Be(fillId.ToString("D"));
            Step(journaled, StrategyDecisionTimelineStages.Posting).References!["idempotencyKey"]
                .Should().Be($"execution:scope:{fillId:D}:trade");
        }
        finally
        {
            await stop.CancelAsync();
            release.TrySetResult();
            await running;
        }
    }

    private async Task<(StrategyRunEntry Run, LiveStrategyRunSessionDecisionTraceTests.Fixture Fixture, JsonlStrategyDecisionTraceStore Traces)> RunPaperAsync()
    {
        var traces = new JsonlStrategyDecisionTraceStore(_root);
        var journals = new FileLedgerJournalLogFactory(Path.Combine(_root, "journals"));
        var run = StrategyRunEntry.Start("tracing-strategy", "Tracing strategy", RunType.Paper);
        var fixture = new LiveStrategyRunSessionDecisionTraceTests.Fixture(_root, run, traces,
            new LiveStrategyRunSessionDecisionTraceTests.GatedFeed(Task.CompletedTask,
                LiveStrategyRunSessionDecisionTraceTests.TradeAt(0, 101m),
                LiveStrategyRunSessionDecisionTraceTests.TradeAt(1, 101.5m)), journals)
        { FillPrice = 101m };
        await fixture.Runs.RecordRunAsync(run);
        await fixture.Session.ExecuteAsync(CancellationToken.None);
        return (run, fixture, traces);
    }

    private static StrategyRunReadService ReadService(
        LiveStrategyRunSessionDecisionTraceTests.Fixture fixture, IStrategyRunLedgerSource? posted = null) =>
        new(fixture.Runs, new PortfolioReadService(), new LedgerReadService(), postedLedgerSource: posted);

    private sealed class PostedLedger(IReadOnlyLedger ledger) : IStrategyRunLedgerSource
    {
        public Task<IReadOnlyLedger?> ReadAsync(StrategyRunEntry run, StrategyRunReadScope scope, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyLedger?>(ledger);
    }

    private static StrategyDecisionTimelineStepDto Step(StrategyDecisionTimelineItemDto item, string stage) =>
        item.Steps.Single(step => step.Stage == stage);

    private static AuditTrailExplorerResultDto Audit(params AuditTrailTimelineEntryDto[] entries) =>
        new(DateTimeOffset.UtcNow, entries.Length, entries.Length, entries,
            new AuditTrailSourceAvailabilityDto(true, false), [], "retained only", "CanonicalOrder");
}
