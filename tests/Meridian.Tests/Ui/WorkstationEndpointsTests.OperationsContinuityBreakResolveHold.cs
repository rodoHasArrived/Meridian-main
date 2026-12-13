using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Strategies.Services;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

// test-gap-F004: the operations-continuity resolve route
// (POST /api/workstation/operations/continuity/{workflowId}/reconciliation/breaks/{breakId}/resolve)
// runs the same adjusting-journal hold as the break-queue resolve, waive and casework routes. A
// break whose correcting journal is still unposted must not be resolved or waived through this
// route either, or the operations workflow could clear the break and move toward close while the
// correction can still be rejected. Superseded is not held: the replacement case carries the
// correction. The workflow service is substituted so the tests can prove a held request never
// reaches it; the hold itself, the break queue and the adjustment link are real.
public sealed partial class WorkstationEndpointsTests
{
    private static readonly Guid ContinuityWorkflowId = Guid.Parse("c0c0c0c0-0000-4000-8000-000000000f04");

    [Fact]
    public async Task OperationsContinuityResolveRoute_HoldsBreakUntilItsAdjustingJournalPosts_AndNeverReachesTheWorkflowWhileHeld()
    {
        await using var harness = await ContinuityHoldHarness.CreateAsync("break-continuity-resolve-hold");
        var prepared = await harness.PrepareAdjustmentAsync();

        var whileDraft = await harness.ResolveAsync("Resolved");

        whileDraft.StatusCode.Should().Be(HttpStatusCode.Conflict, "the correcting journal is still a draft");
        (await whileDraft.Content.ReadAsStringAsync()).Should().Contain("post it or reject it");
        harness.ResolveCalls.Should().BeEmpty("a held resolution must not reach the operations workflow");
        (await harness.CurrentBreakAsync()).Status.Should().Be(ReconciliationBreakQueueStatus.InReview);

        harness.SetJournalStatus(prepared, ManualJournalEntryStatusDto.Submitted);
        var whileSubmitted = await harness.ResolveAsync("Resolved");
        whileSubmitted.StatusCode.Should().Be(HttpStatusCode.Conflict, "a submitted journal can still be rejected");
        harness.ResolveCalls.Should().BeEmpty();

        harness.SetJournalStatus(prepared, ManualJournalEntryStatusDto.Posted);
        var afterPosting = await harness.ResolveAsync("Resolved");

        afterPosting.StatusCode.Should().Be(HttpStatusCode.OK);
        var forwarded = harness.ResolveCalls.Should().ContainSingle("the posted correction releases the hold exactly once").Subject;
        forwarded.WorkflowId.Should().Be(ContinuityWorkflowId);
        forwarded.BreakId.Should().Be(harness.BreakId);
        forwarded.Request.ResolutionStatus.Should().Be("Resolved");
        forwarded.Request.Actor.Should().Be("ops-user", "the route stamps the authenticated operator, not the body's actor");
    }

    // Blank resolves, so it is held like an explicit resolution. A waiver would orphan the
    // in-flight journal (test-gap-Q001), so it is held too. Status matching ignores case and padding.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("resolved")]
    [InlineData(" Resolved ")]
    [InlineData("Waived")]
    [InlineData("WAIVED")]
    public async Task OperationsContinuityResolveRoute_ClosingStatusWhileJournalUnposted_IsHeldWithoutSideEffects(string status)
    {
        await using var harness = await ContinuityHoldHarness.CreateAsync("break-continuity-closing-status");
        await harness.PrepareAdjustmentAsync();

        var response = await harness.ResolveAsync(status);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"status '{status}' would close the break");
        (await response.Content.ReadAsStringAsync()).Should().Contain("post it or reject it");
        harness.ResolveCalls.Should().BeEmpty();
        var current = await harness.CurrentBreakAsync();
        current.Status.Should().Be(ReconciliationBreakQueueStatus.InReview);
        current.Disposition.Should().NotBe(ReconciliationBreakDispositionDto.Waived);
    }

    [Fact]
    public async Task OperationsContinuityResolveRoute_SupersededWhileJournalUnposted_IsNotHeld()
    {
        await using var harness = await ContinuityHoldHarness.CreateAsync("break-continuity-superseded");
        await harness.PrepareAdjustmentAsync();

        var response = await harness.ResolveAsync("Superseded", supersedingBreakId: "break-continuity-replacement");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the replacement case carries the correction");
        harness.ResolveCalls.Should().ContainSingle()
            .Which.Request.SupersedingBreakId.Should().Be("break-continuity-replacement");
    }

    [Fact]
    public async Task OperationsContinuityResolveRoute_RejectedAdjustmentOrNoAdjustment_DoesNotHoldTheBreak()
    {
        await using var rejected = await ContinuityHoldHarness.CreateAsync("break-continuity-rejected");
        var prepared = await rejected.PrepareAdjustmentAsync();
        rejected.SetJournalStatus(prepared, ManualJournalEntryStatusDto.Rejected);

        (await rejected.ResolveAsync("Resolved")).StatusCode.Should().Be(HttpStatusCode.OK,
            "a rejected adjustment no longer holds the break");
        rejected.ResolveCalls.Should().ContainSingle();

        await using var unlinked = await ContinuityHoldHarness.CreateAsync("break-continuity-unlinked");

        (await unlinked.ResolveAsync("Resolved")).StatusCode.Should().Be(HttpStatusCode.OK,
            "a break with no adjusting journal has nothing to wait for");
        unlinked.ResolveCalls.Should().ContainSingle();
    }

    private sealed record ForwardedResolve(Guid WorkflowId, string BreakId, OperationsResolveBreakCaseRequestDto Request);

    private sealed class ContinuityHoldHarness : IAsyncDisposable
    {
        private readonly SharedEndpointGraph.EndpointTestApp _app;
        private readonly Dictionary<Guid, ManualJournalEntryDraftDto> _drafts;
        private readonly HttpClient _client;
        private readonly IReconciliationBreakQueueRepository _repository;

        private ContinuityHoldHarness(
            SharedEndpointGraph.EndpointTestApp app,
            Dictionary<Guid, ManualJournalEntryDraftDto> drafts,
            List<ForwardedResolve> calls,
            string breakId)
        {
            _app = app;
            _drafts = drafts;
            ResolveCalls = calls;
            BreakId = breakId;
            _client = app.GetTestClient();
            _repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        }

        public string BreakId { get; }

        public List<ForwardedResolve> ResolveCalls { get; }

        public static async Task<ContinuityHoldHarness> CreateAsync(string breakId)
        {
            var drafts = new Dictionary<Guid, ManualJournalEntryDraftDto>();
            var store = Substitute.For<IManualJournalEntryDraftStore>();
            store.GetAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(call => drafts.GetValueOrDefault(call.ArgAt<Guid>(1)));
            Task<ManualJournalEntryDraftDto> SaveDraft(SaveManualJournalEntryDraftRequest request, CancellationToken _)
            {
                var draft = request.Draft with { Version = 1 };
                drafts[draft.JournalEntryId] = draft;
                return Task.FromResult(draft);
            }

            var calls = new List<ForwardedResolve>();
            var workflows = Substitute.For<IOperationsContinuityWorkflowService>();
            workflows.ResolveBreakCaseAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<OperationsResolveBreakCaseRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    lock (calls)
                    {
                        calls.Add(new ForwardedResolve(call.ArgAt<Guid>(0), call.ArgAt<string>(1), call.ArgAt<OperationsResolveBreakCaseRequestDto>(2)));
                    }

                    return Task.FromResult(new OperationsTransitionResultDto(true, null, null, null, [], [], 2));
                });

            var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(workflows);
                services.AddSingleton(sp => new ReconciliationBreakAdjustmentService(
                    sp.GetRequiredService<IReconciliationBreakQueueRepository>(), store, SaveDraft));
            });

            var harness = new ContinuityHoldHarness(app, drafts, calls, breakId);
            var seeded = BuildBreakQueueItem(breakId, Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")) with
            {
                FundProfileId = "fund-alpha"
            };
            (await harness._repository.CreateIfMissingAsync(TestReconciliationQueueScope, seeded)).Should().BeTrue();
            (await harness._client.PostAsJsonAsync(
                $"/api/workstation/reconciliation/break-queue/{breakId}/review",
                new ReviewReconciliationBreakRequest(breakId, "ops-review", "ops-review", "Investigating the cash variance.")))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            return harness;
        }

        /// <summary>Prepares a balanced 25.00 USD bank-fee adjusting journal linked to the break, left as a draft.</summary>
        public async Task<ManualJournalEntryDraftDto> PrepareAdjustmentAsync()
        {
            var reviewed = await CurrentBreakAsync();
            var prepared = await _app.Services.GetRequiredService<ReconciliationBreakAdjustmentService>().PrepareAsync(
                TestReconciliationQueueScope,
                new PrepareReconciliationBreakAdjustmentRequest(
                    BreakId, reviewed.Version, new DateOnly(2026, 6, 30), "2026-06", "usd",
                    "Expenses/Bank Fees", "Assets/Cash", "Unbooked bank fee found on the June statement."),
                "controller-1");
            prepared.Draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft);
            return prepared.Draft;
        }

        public void SetJournalStatus(ManualJournalEntryDraftDto draft, ManualJournalEntryStatusDto status)
            => _drafts[draft.JournalEntryId] = draft with { Status = status };

        public async Task<ReconciliationBreakQueueItem> CurrentBreakAsync()
            => (await _repository.GetByIdAsync(TestReconciliationQueueScope, BreakId))!;

        public Task<HttpResponseMessage> ResolveAsync(string status, string? supersedingBreakId = null)
            => _client.PostAsJsonAsync(
                $"/api/workstation/operations/continuity/{ContinuityWorkflowId:D}/reconciliation/breaks/{BreakId}/resolve",
                new OperationsResolveBreakCaseRequestDto(
                    ExpectedVersion: 1,
                    Actor: "spoofed-actor",
                    ResolutionStatus: status,
                    Rationale: "Bank fee booked by the adjusting journal.",
                    CorrelationId: $"continuity-{BreakId}",
                    EvidenceLinks: [new OperationsEvidenceLinkDto(
                        $"evidence-{BreakId}", "reconciliation", "/evidence/bank-statement-2026-06", "statement",
                        new DateTimeOffset(2026, 6, 30, 18, 0, 0, TimeSpan.Zero))],
                    ApprovalActor: "controller-reviewer",
                    ApprovalReference: "approval:continuity-hold",
                    SupersedingBreakId: supersedingBreakId));

        public ValueTask DisposeAsync()
        {
            _client.Dispose();
            return _app.DisposeAsync();
        }
    }
}
