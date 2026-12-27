using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData(ReconciliationCaseworkAction.Assign)]
    [InlineData(ReconciliationCaseworkAction.TransitionStatus)]
    [InlineData(ReconciliationCaseworkAction.AddComment)]
    [InlineData(ReconciliationCaseworkAction.Resolve)]
    public async Task BulkCasework_ReviewedActionsRetainSessionAttributionAndReplayOnce(ReconciliationCaseworkAction action)
    {
        const string breakId = "case-for-migration";
        const string note = "Custodian confirmed the wire.";
        const string assignee = "recon-analyst";
        await using var app = await CreateAppAsync(RegisterBulkCaseworkHandoff);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var item = BuildBreakQueueItem(breakId, null);
        if (action == ReconciliationCaseworkAction.Resolve)
        {
            item = item with
            {
                AssignedTo = assignee,
                LifecycleState = ReconciliationCaseLifecycleState.Investigating,
                Status = ReconciliationBreakQueueStatus.InReview
            };
        }

        await repository.CreateIfMissingAsync(TestReconciliationQueueScope, item);
        using var client = app.GetTestClient();
        var preview = BulkRequest("operator:preview", action, [breakId], dryRun: true) with { Note = note };
        preview = action switch
        {
            ReconciliationCaseworkAction.Assign => preview with { Assignee = assignee },
            ReconciliationCaseworkAction.TransitionStatus => preview with
            {
                Assignee = assignee,
                Status = ReconciliationCaseLifecycleState.Investigating
            },
            ReconciliationCaseworkAction.Resolve => preview with
            {
                RootCauseCode = "BrokerCashTiming",
                ResolutionCode = "EvidenceAccepted",
                EvidenceLinks = ["evidence:bank-confirmation"]
            },
            _ => preview
        };

        var initial = await repository.GetByIdAsync(TestReconciliationQueueScope, breakId);
        var review = await SendAsync(UiApiRoutes.ReconciliationBreakBulkDryRun, preview);
        review.Results.Should().ContainSingle().Which.WouldSucceed.Should().BeTrue();
        (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId)).Should().BeEquivalentTo(initial);
        var execute = ReviewedExecute(preview, "operator:execute");
        var first = await SendAsync(UiApiRoutes.ReconciliationBreakBulkExecute, execute);
        first.SucceededCount.Should().Be(1);
        var retry = await SendAsync(UiApiRoutes.ReconciliationBreakBulkExecute, execute);
        retry.Should().BeEquivalentTo(first);

        var persisted = await repository.GetByIdAsync(TestReconciliationQueueScope, breakId);
        persisted!.Version.Should().Be(initial!.Version + 1);
        var audit = await repository.GetAuditHistoryAsync(TestReconciliationQueueScope, breakId);
        var success = audit.Should().ContainSingle(entry => entry.EventType == "BulkActionCaseSucceeded").Which;
        success.Actor.Should().Be("ops-user");
        success.CommandId.Should().Be($"{execute.CommandId}:{breakId}");
        success.Source.Should().Be("workstation-reconciliation-bulk-casework");
        switch (action)
        {
            case ReconciliationCaseworkAction.Assign:
                persisted.AssignedTo.Should().Be(assignee);
                persisted.Status.Should().Be(ReconciliationBreakQueueStatus.Open);
                break;
            case ReconciliationCaseworkAction.TransitionStatus:
                persisted.Status.Should().Be(ReconciliationBreakQueueStatus.InReview);
                persisted.LifecycleState.Should().Be(ReconciliationCaseLifecycleState.Investigating);
                persisted.LifecycleRationale.Should().Be(note);
                persisted.ResolvedBy.Should().BeNull();
                break;
            case ReconciliationCaseworkAction.AddComment:
                var comment = persisted.Comments.Should().ContainSingle().Which;
                comment.AuthorId.Should().Be("ops-user");
                comment.Body.Should().Be(note);
                persisted.ResolutionNote.Should().BeNull();
                break;
            case ReconciliationCaseworkAction.Resolve:
                persisted.Status.Should().Be(ReconciliationBreakQueueStatus.Resolved);
                persisted.ResolvedBy.Should().Be("ops-user");
                persisted.ResolvedAt.Should().Be(persisted.LastUpdatedAt);
                persisted.EvidenceLinks.Should().Contain("evidence:bank-confirmation");
                break;
        }

        async Task<ReconciliationBulkCaseworkResult> SendAsync(string url, ReconciliationBulkCaseworkRequest request)
        {
            using var response = await client.PostAsJsonAsync(url, request, ServerJsonOptions);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ReconciliationBulkCaseworkResult>(ServerJsonOptions))!;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BulkCasework_ViewOnlyCannotPreviewOrExecute(bool dryRun)
    {
        await using var app = await CreateAppAsync(RegisterBulkCaseworkHandoff, currentUserPermissions: UserPermission.ViewConfig);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        const string breakId = "read-only";
        await repository.CreateIfMissingAsync(TestReconciliationQueueScope, BuildBreakQueueItem(breakId, null));
        var before = await repository.GetByIdAsync(TestReconciliationQueueScope, breakId);
        var history = await repository.GetAuditHistoryAsync(TestReconciliationQueueScope, breakId);
        var input = BulkRequest("forbidden", ReconciliationCaseworkAction.Assign, [breakId], dryRun) with { Assignee = "reviewer" };

        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(dryRun ? UiApiRoutes.ReconciliationBreakBulkDryRun
            : UiApiRoutes.ReconciliationBreakBulkExecute, input, ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId)).Should().BeEquivalentTo(before);
        (await repository.GetAuditHistoryAsync(TestReconciliationQueueScope, breakId)).Should().BeEquivalentTo(history);
    }

    [Theory]
    [InlineData((ReconciliationCaseworkAction)255, "Unsupported reconciliation casework action")]
    [InlineData(ReconciliationCaseworkAction.TransitionStatus, "dedicated governed casework action")]
    public async Task BulkCasework_UnknownActionsAndGenericTerminalTransitionsCannotMutateTheCase(
        ReconciliationCaseworkAction action, string expected)
    {
        const string breakId = "invalid-action";
        await using var app = await CreateAppAsync(RegisterBulkCaseworkHandoff);
        var queue = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        await queue.CreateIfMissingAsync(TestReconciliationQueueScope, BuildBreakQueueItem(breakId, null));
        var before = await queue.GetByIdAsync(TestReconciliationQueueScope, breakId);
        var preview = BulkRequest("invalid:preview", action, [breakId], dryRun: true) with
        {
            Status = ReconciliationCaseLifecycleState.Resolved,
            Note = "Cannot force a resolution by setting the status."
        };
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(UiApiRoutes.ReconciliationBreakBulkDryRun, preview, ServerJsonOptions);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ReconciliationBulkCaseworkResult>(ServerJsonOptions);

        var denied = result!.Results.Should().ContainSingle().Which;
        denied.WouldSucceed.Should().BeFalse();
        denied.Error.Should().Contain(expected);
        (await queue.GetByIdAsync(TestReconciliationQueueScope, breakId)).Should().BeEquivalentTo(before);
        (await queue.GetAuditHistoryAsync(TestReconciliationQueueScope, breakId))
            .Should().NotContain(entry => entry.EventType == "BulkActionCaseSucceeded");
    }
}
