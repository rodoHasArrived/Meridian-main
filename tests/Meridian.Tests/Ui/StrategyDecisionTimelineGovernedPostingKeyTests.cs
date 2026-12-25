using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The decision timeline joins a paper run's fill to its governed posting by fill id. The key it
/// shows must be the one <see cref="LedgerPostingConsumer"/> actually wrote for that fill, not a
/// key the timeline reconstructs.
/// <para>
/// Scope: this proves the key format and that the timeline repeats the consumer's key for the
/// run's fill id. It does not prove that the OMS publishes <see cref="TradeExecutedEvent"/> under
/// that same fill id: the fixture's order manager is a substitute, so the event is built here from
/// the run's fill row. Both producers derive the id from the broker report through
/// <c>PaperSessionFillRecord.ComputeCanonicalFillId</c> (<c>OrderFillProcessor</c> and
/// <c>LiveStrategyRunSession</c>), and that shared derivation is what this test relies on.
/// </para>
/// </summary>
public sealed class StrategyDecisionTimelineGovernedPostingKeyTests : IDisposable
{
    private const string PostingScope = "paper-ledger/open-period";
    private static readonly Guid SecurityId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-timeline-posting-key", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task PostingStepKey_IsTheKeyLedgerPostingConsumerWroteForTheRunsFillId()
    {
        var traces = new JsonlStrategyDecisionTraceStore(_root);
        var run = StrategyRunEntry.Start("tracing-strategy", "Tracing strategy", RunType.Paper);
        var fixture = new LiveStrategyRunSessionDecisionTraceTests.Fixture(_root, run, traces,
            new LiveStrategyRunSessionDecisionTraceTests.GatedFeed(Task.CompletedTask,
                LiveStrategyRunSessionDecisionTraceTests.TradeAt(0, 101m)))
        { FillPrice = 101m };
        await fixture.Runs.RecordRunAsync(run);
        await fixture.Session.ExecuteAsync(CancellationToken.None);
        var fill = (await fixture.Runs.GetRunByIdAsync(run.RunId))!.Metrics!.Fills.Single();
        var clientOrderId = fixture.Submitted.Single().ClientOrderId!;

        // The governed posting path for the same fill: the OMS publishes it under the client order
        // id it routed, with the run's lineage, and the consumer posts it durably.
        var postingContext = new TradeFillLedgerPostingContext(PostingScope, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var target = new RecordingPostingTarget();
        var posted = new Meridian.Ledger.Ledger();
        await using (var postingStore = new WalTradeFillPostingStore(
            new TradeFillPostingStoreOptions(Path.Combine(_root, "fill-postings"), postingContext),
            NullLogger<WalTradeFillPostingStore>.Instance))
        {
            var consumer = new LedgerPostingConsumer(
                target,
                NullLogger<LedgerPostingConsumer>.Instance,
                postingStore,
                postingContext,
                projectionLedger: posted,
                securityValidationGate: new ResolvedSecurityValidationGate());
            consumer.Publish(new TradeExecutedEvent(
                fill.FillId, clientOrderId, fill.Symbol, fill.FilledQuantity < 0 ? OrderSide.Sell : OrderSide.Buy,
                FilledQuantity: Math.Abs(fill.FilledQuantity), FillPrice: fill.FillPrice, Commission: fill.Commission,
                RealizedPnl: 0m, NewCash: 0m, OccurredAt: fill.FilledAt,
                StrategyId: run.StrategyId, RunId: run.RunId));
            await consumer.DisposeAsync();
        }

        var written = target.Records
            .Where(record => record.Entry.Metadata.FillId == fill.FillId)
            .Select(static record => record.Entry)
            .OrderBy(static entry => entry.Timestamp)
            .ToArray();
        written.Should().NotBeEmpty("the consumer posts the run's fill");
        written.Select(static entry => entry.Metadata.IdempotencyKey)
            .Should().Contain($"execution:{PostingScope}:{fill.FillId:D}:trade-fill");

        var timeline = (await new StrategyDecisionTimelineService(
                new StrategyRunReadService(fixture.Runs, new PortfolioReadService(), new LedgerReadService(),
                    postedLedgerSource: new ProjectionLedgerSource(posted)),
                traces)
            .GetAsync(run.RunId, new StrategyRunReadScope(null, null), null, null, null, null))!;

        var postings = timeline.Decisions[0].Steps
            .Where(static step => step.Stage == StrategyDecisionTimelineStages.Posting)
            .ToArray();
        postings.Should().NotBeEmpty();
        postings.Should().OnlyContain(step => step.Status == StrategyDecisionTimelineStepStatuses.Retained);
        postings.Select(static step => step.References!["idempotencyKey"])
            .Should().Equal(written.Select(static entry => entry.Metadata.IdempotencyKey),
                "the timeline shows execution:{scope}:{fillId}:{activityType} exactly as the consumer wrote it");
        postings.Should().OnlyContain(step => step.References!["fillId"] == fill.FillId.ToString("D"));
    }

    private sealed class ProjectionLedgerSource(IReadOnlyLedger ledger) : IStrategyRunLedgerSource
    {
        public Task<IReadOnlyLedger?> ReadAsync(StrategyRunEntry run, StrategyRunReadScope scope, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyLedger?>(ledger);
    }

    private sealed class RecordingPostingTarget : ITradeFillLedgerPostingTarget
    {
        public List<LedgerJournalEntryRecord> Records { get; } = [];

        public Task<TradeFillLedgerPostingConfirmation> PostAndConfirmAsync(LedgerJournalEntryWrite write, CancellationToken ct = default)
        {
            var retained = Records.SingleOrDefault(record => record.Entry.JournalEntryId == write.Entry.JournalEntryId);
            if (retained is not null)
                return Task.FromResult(new TradeFillLedgerPostingConfirmation(retained, false));
            retained = new(write.Entry, write.AggregateId, write.PeriodId, write.CommandId, write.CorrelationId,
                Records.Count + 1, DateTimeOffset.UtcNow, write.AccountingBasis, write.AccountingPolicyId,
                write.AccountingPolicyVersion, write.RuleId, write.RuleVersion, write.SourceEventId,
                write.SourceJournalEntryId, write.PostingKind, write.AdjustmentApproval);
            Records.Add(retained);
            return Task.FromResult(new TradeFillLedgerPostingConfirmation(retained, true));
        }
    }

    /// <summary>Resolves every symbol to one Security Master identity with no blocking issues.</summary>
    private sealed class ResolvedSecurityValidationGate : ISecurityValidationGateService
    {
        public Task<SecurityValidationGateResultDto> ValidateSymbolAsync(
            string symbol,
            SecurityValidationWorkflowDto workflow,
            string? workflowReference = null,
            string? actor = null,
            bool persistSnapshot = false,
            CancellationToken ct = default)
            => Task.FromResult(Result(symbol, workflow));

        public Task<SecurityValidationGateResultDto> ValidateSecurityAsync(
            Guid requestedSecurityId,
            SecurityValidationWorkflowDto workflow,
            string? workflowReference = null,
            string? actor = null,
            bool persistSnapshot = false,
            string? symbol = null,
            CancellationToken ct = default)
            => Task.FromResult(Result(symbol ?? requestedSecurityId.ToString(), workflow));

        private static SecurityValidationGateResultDto Result(string symbol, SecurityValidationWorkflowDto workflow) =>
            new(workflow, symbol.Trim().ToUpperInvariant(), SecurityId, IsResolved: true, IsBlocked: false,
                Report: new SecurityValidationReportDto(SecurityId, Scope: "Security", EvaluatedAtUtc: DateTimeOffset.UtcNow,
                    HasBlockingIssues: false, CriticalIssueCount: 0, ErrorIssueCount: 0, Issues: []),
                Snapshot: null);
    }
}
