using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

// test-gap-D001: the live break-queue resolve route must hold a break whose adjusting journal is
// still unposted, exactly as the casework Resolve and SignOff actions do. #3884 added the hold only
// to the retired legacy mapper, so the live route resolved the break and unblocked period close
// while its correcting journal was still a draft.
public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task MapWorkstationEndpoints_BreakQueueResolveRoute_HoldsBreakUntilItsAdjustingJournalPosts()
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

        await using var app = await CreateAppAsync(services =>
            services.AddSingleton(sp => new ReconciliationBreakAdjustmentService(
                sp.GetRequiredService<IReconciliationBreakQueueRepository>(), store, SaveDraft)));

        const string breakId = "break-adjustment-hold";
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var seeded = BuildBreakQueueItem(breakId, Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")) with
        {
            FundProfileId = "fund-alpha"
        };
        (await repository.CreateIfMissingAsync(TestReconciliationQueueScope, seeded)).Should().BeTrue();
        var client = app.GetTestClient();

        var review = await client.PostAsJsonAsync(
            $"/api/workstation/reconciliation/break-queue/{breakId}/review",
            new ReviewReconciliationBreakRequest(breakId, "ops-review", "ops-review", "Investigating the cash variance."));
        review.StatusCode.Should().Be(HttpStatusCode.OK);

        var reviewed = (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!;
        var adjustments = app.Services.GetRequiredService<ReconciliationBreakAdjustmentService>();
        var prepared = await adjustments.PrepareAsync(
            TestReconciliationQueueScope,
            new PrepareReconciliationBreakAdjustmentRequest(
                breakId, reviewed.Version, new DateOnly(2026, 6, 30), "2026-06", "usd",
                "Expenses/Bank Fees", "Assets/Cash", "Unbooked bank fee found on the June statement."),
            "controller-1");

        var whileDraft = await client.PostAsJsonAsync(
            $"/api/workstation/reconciliation/break-queue/{breakId}/resolve",
            ResolveRequest(breakId));
        whileDraft.StatusCode.Should().Be(HttpStatusCode.Conflict, "the correcting journal is still a draft");
        (await whileDraft.Content.ReadAsStringAsync()).Should().Contain("post it or reject it");
        (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!.Status
            .Should().Be(ReconciliationBreakQueueStatus.InReview, "a held resolve changes nothing");

        drafts[prepared.Draft.JournalEntryId] = prepared.Draft with { Status = ManualJournalEntryStatusDto.Posted };

        var afterPosting = await client.PostAsJsonAsync(
            $"/api/workstation/reconciliation/break-queue/{breakId}/resolve",
            ResolveRequest(breakId));
        afterPosting.StatusCode.Should().Be(HttpStatusCode.OK);
        (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!.Status
            .Should().Be(ReconciliationBreakQueueStatus.Resolved);
    }

    // test-gap-Q001 (decided): a waiver waits on the adjusting journal as Resolve and Sign-off do.
    [Fact]
    public async Task MapWorkstationEndpoints_BreakWaiveRoute_HoldsBreakUntilItsAdjustingJournalPosts()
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

        await using var app = await CreateAppAsync(services =>
        {
            RegisterBulkCaseworkHandoff(services);
            services.AddSingleton(sp => new ReconciliationBreakAdjustmentService(
                sp.GetRequiredService<IReconciliationBreakQueueRepository>(), store, SaveDraft));
        });

        const string breakId = "break-adjustment-waive-hold";
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var seeded = BuildBreakQueueItem(breakId, Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")) with
        {
            FundProfileId = "fund-alpha"
        };
        (await repository.CreateIfMissingAsync(TestReconciliationQueueScope, seeded)).Should().BeTrue();
        var client = app.GetTestClient();
        (await client.PostAsJsonAsync(
            $"/api/workstation/reconciliation/break-queue/{breakId}/review",
            new ReviewReconciliationBreakRequest(breakId, "ops-review", "ops-review", "Investigating the cash variance.")))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var reviewed = (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!;
        var prepared = await app.Services.GetRequiredService<ReconciliationBreakAdjustmentService>().PrepareAsync(
            TestReconciliationQueueScope,
            new PrepareReconciliationBreakAdjustmentRequest(
                breakId, reviewed.Version, new DateOnly(2026, 6, 30), "2026-06", "usd",
                "Expenses/Bank Fees", "Assets/Cash", "Unbooked bank fee found on the June statement."),
            "controller-1");

        async Task<HttpResponseMessage> WaiveAsync(string commandId)
        {
            var current = (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!;
            return await client.PostAsJsonAsync(
                $"/api/workstation/reconciliation/break-queue/{breakId}/waive",
                new ReconciliationCaseworkCommand(
                    breakId,
                    ReconciliationCaseworkAction.Waive,
                    Actor: "ops-review",
                    CommandId: commandId,
                    CorrelationId: commandId,
                    Source: "browser-workstation",
                    ExpectedVersion: current.Version,
                    Reason: "Approved policy exception.",
                    EvidenceLinks: ["evidence:waive-hold"],
                    ApprovalActor: "controller-reviewer",
                    ApprovalReference: "approval:waive-hold"));
        }

        var whileDraft = await WaiveAsync("waive-hold-draft");
        whileDraft.StatusCode.Should().Be(HttpStatusCode.Conflict, "the correcting journal is still a draft");
        (await whileDraft.Content.ReadAsStringAsync()).Should().Contain("post it or reject it");
        (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!.Disposition
            .Should().NotBe(ReconciliationBreakDispositionDto.Waived, "a held waiver changes nothing");

        drafts[prepared.Draft.JournalEntryId] = prepared.Draft with { Status = ManualJournalEntryStatusDto.Rejected };

        var afterRejection = await WaiveAsync("waive-hold-rejected");
        afterRejection.StatusCode.Should().NotBe(HttpStatusCode.Conflict, "a rejected adjustment no longer holds the break");
    }

    private static ResolveReconciliationBreakRequest ResolveRequest(string breakId)
        => new(
            BreakId: breakId,
            Status: ReconciliationBreakQueueStatus.Resolved,
            ResolvedBy: "qa-resolve",
            ResolutionNote: "Adjusting journal accounts for the variance.",
            OperatorRationale: "Bank fee booked by the adjusting journal.");
}
