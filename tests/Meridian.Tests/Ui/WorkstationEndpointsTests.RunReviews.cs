using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.StrategyRunReviewTokens;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task RunReviews_OverHttp_RecordsUnderTheSignedInReviewer_AndReturnsTheReferenceToCite()
    {
        var root = Directory.CreateTempSubdirectory("meridian-run-reviews-http-");
        try
        {
            await using var app = await CreateAppAsync(
                services => RegisterRunReviews(services, root.FullName),
                currentUserPermissions: UserPermission.ManageStrategies);
            await SeedReviewedRunsAsync(app.Services, scope: "tenant-test");
            var client = app.GetTestClient();
            const string route = "/api/workstation/runs/paper-1/reviews";

            var before = await client.GetFromJsonAsync<StrategyRunReviewHistoryDto>(route, ServerJsonOptions);
            before!.Standing.Should().Be(Tokens.StandingNone);
            before.CurrentComparison.Status.Should().Be(StrategyRunResearchComparisonTokens.StatusCompared);

            // The body cannot name the reviewer or supply figures: both come from the server.
            var created = await client.PostAsJsonAsync(route, new RecordStrategyRunReviewRequest(
                Tokens.ConclusionSupportsNextStage, "Traded as researched.", ExpectedFingerprint: before.CurrentFingerprint), ServerJsonOptions);

            created.StatusCode.Should().Be(HttpStatusCode.Created);
            var result = await created.Content.ReadFromJsonAsync<StrategyRunReviewResultDto>(ServerJsonOptions);
            result!.Review!.ReviewedBy.Should().NotBeNullOrWhiteSpace();
            result.Review.Fingerprint.Should().Be(before.CurrentFingerprint);

            var after = await client.GetFromJsonAsync<StrategyRunReviewHistoryDto>(route, ServerJsonOptions);
            after!.Standing.Should().Be(Tokens.StandingCurrent);
            after.PromotionEvidenceReference.Should().Be($"PAPER_VALIDATION_REVIEWED:paper-review/{result.Review.ReviewId}");
            after.Reviews.Should().ContainSingle().Which.ReviewId.Should().Be(result.Review.ReviewId);

            var stale = await client.PostAsJsonAsync(route, new RecordStrategyRunReviewRequest(
                Tokens.ConclusionDoNotProceed, "No.", ExpectedFingerprint: "not-what-is-retained"), ServerJsonOptions);
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict);

            var invalid = await client.PostAsJsonAsync(route, new RecordStrategyRunReviewRequest("approve", "No."), ServerJsonOptions);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.GetAsync(route + "?maxAgeDays=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.GetFromJsonAsync<StrategyRunReviewHistoryDto>(route, ServerJsonOptions))!.Reviews.Should().ContainSingle();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunReviews_OverHttp_NeedManageStrategiesToRecord_AndHideAnotherTenantsRun()
    {
        var root = Directory.CreateTempSubdirectory("meridian-run-reviews-http-");
        try
        {
            const string route = "/api/workstation/runs/paper-1/reviews";
            var body = new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No.");

            await using (var viewer = await CreateAppAsync(
                services => RegisterRunReviews(services, root.FullName), currentUserPermissions: UserPermission.ViewStrategies))
            {
                await SeedReviewedRunsAsync(viewer.Services, scope: "tenant-test");
                (await viewer.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.OK);
                (await viewer.GetTestClient().PostAsJsonAsync(route, body, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            await using var elsewhere = await CreateAppAsync(
                services => RegisterRunReviews(services, root.FullName), currentUserPermissions: UserPermission.ManageStrategies);
            await SeedReviewedRunsAsync(elsewhere.Services, scope: "tenant-elsewhere");
            (await elsewhere.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await elsewhere.GetTestClient().PostAsJsonAsync(route, body, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            File.Exists(Path.Combine(root.FullName, "strategies", "run-reviews", "run-reviews.jsonl")).Should().BeFalse(
                "neither refused request retained a review");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RevisionAssessment_OverHttp_ListsARunReviewUnderTheVersionItWasMadeFor()
    {
        var root = Directory.CreateTempSubdirectory("meridian-run-reviews-http-");
        try
        {
            await using var app = await CreateAppAsync(
                services =>
                {
                    RegisterRevisionAssessment(services, root.FullName, new StrategyRevisionAssessmentTests.RecordingPromotionStore());
                    services.AddSingleton<IStrategyRunReviewStore>(new JsonlStrategyRunReviewStore(root.FullName));
                    services.AddSingleton(sp => new StrategyRunReviewService(
                        sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyRunReviewStore>()));
                    services.AddSingleton(sp => new StrategyRevisionAssessmentService(
                        sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<StrategyVersionDiffService>(),
                        sp.GetRequiredService<IPromotionRecordStore>(), runReviews: sp.GetRequiredService<StrategyRunReviewService>()));
                },
                currentUserPermissions: UserPermission.ManageStrategies);
            var (first, second) = await SeedTwoVersionsAsync(app.Services, scope: "tenant-test");
            // A paper run of the earlier version, still running: it can be reviewed, not supported.
            await app.Services.GetRequiredService<IStrategyRepository>().RecordRunAsync(first with
            {
                RunId = "paper-v1",
                RunType = RunType.Paper,
                ParentRunId = first.RunId,
                WalkForwardEvidence = null
            });
            var client = app.GetTestClient();

            (await client.PostAsJsonAsync("/api/workstation/runs/paper-v1/reviews",
                new RecordStrategyRunReviewRequest(Tokens.ConclusionReassessResearch, "Fills cluster at the open."), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.Created);

            var assessment = await client.GetFromJsonAsync<StrategyRevisionAssessmentDto>(
                $"/api/workstation/runs/{first.RunId}/revision-assessment?againstRunId={second.RunId}", ServerJsonOptions);

            var line = StrategyRevisionAssessmentTests.Line(assessment!, StrategyRevisionAssessmentTokens.KindRunReview);
            line.Standing.Should().Be(StrategyRevisionAssessmentTokens.ToProduceAgain);
            line.BaseCount.Should().Be(1);
            line.TargetCount.Should().Be(0);
            line.Base.Single().RunId.Should().Be("paper-v1");
            line.Base.Single().Detail.Should().Contain("reassess-research");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunReviewQueue_OverHttp_CarriesAnUnreviewedRunIntoTheInboxAndItsPacket_AndFollowsTheReview()
    {
        // Synthetic runs, a temporary review store, no brokerage connection and no order.
        var root = Directory.CreateTempSubdirectory("meridian-run-review-queue-http-");
        try
        {
            await using var app = await CreateAppAsync(
                services => RegisterRunReviews(services, root.FullName),
                currentUserPermissions: UserPermission.ManageStrategies);
            await SeedReviewedRunsAsync(app.Services, scope: "tenant-test");
            var client = app.GetTestClient();
            const string queueRoute = "/api/workstation/run-reviews/queue";

            // 1. The ended paper run is in the queue, the operator inbox and its own review packet.
            var queue = await client.GetFromJsonAsync<StrategyRunReviewQueueDto>(queueRoute, ServerJsonOptions);
            var awaiting = queue!.Items.Should().ContainSingle().Subject;
            awaiting.RunId.Should().Be("paper-1");
            awaiting.State.Should().Be(StrategyRunReviewQueueTokens.StateAwaitingReview);
            queue.Counts.DeployedRuns.Should().Be(1);
            queue.AuthorityStatement.Should().Contain("records no review, lifts no hold");

            var inboxItem = (await RunReviewInboxItemsAsync(client)).Should().ContainSingle().Subject;
            inboxItem.WorkItemId.Should().Be("run-review-awaiting-review-paper-1-none");
            inboxItem.RunId.Should().Be("paper-1");
            inboxItem.TargetRoute.Should().Be("/api/workstation/runs/paper-1/reviews");
            inboxItem.Tone.Should().Be(OperatorWorkItemToneDto.Warning);

            var packet = await client.GetFromJsonAsync<StrategyRunReviewPacketDto>("/api/workstation/runs/paper-1/review-packet", ServerJsonOptions);
            packet!.WorkItems.Should().ContainSingle(item => item.Kind == OperatorWorkItemKindDto.StrategyRunReview)
                .Which.WorkItemId.Should().Be(inboxItem.WorkItemId, "the inbox and the packet describe the same condition");
            packet.Warnings.Should().Contain(warning => warning.Contains("no review of it is retained"));
            (await client.GetFromJsonAsync<StrategyRunReviewPacketDto>("/api/workstation/runs/bt-1/review-packet", ServerJsonOptions))!
                .WorkItems.Should().NotContain(item => item.Kind == OperatorWorkItemKindDto.StrategyRunReview, "a backtest is not reviewed");

            // 2. A review against the run replaces that item with the hold, everywhere.
            var recorded = await client.PostAsJsonAsync("/api/workstation/runs/paper-1/reviews",
                new RecordStrategyRunReviewRequest(Tokens.ConclusionReassessResearch, "Fills cluster at the open."), ServerJsonOptions);
            recorded.StatusCode.Should().Be(HttpStatusCode.Created);
            var review = (await recorded.Content.ReadFromJsonAsync<StrategyRunReviewResultDto>(ServerJsonOptions))!.Review!;

            var held = (await client.GetFromJsonAsync<StrategyRunReviewQueueDto>(queueRoute, ServerJsonOptions))!.Items.Single();
            held.State.Should().Be(StrategyRunReviewQueueTokens.StateAdverseReview);
            held.HoldsLivePromotion.Should().BeTrue();
            held.FollowUp!.Status.Should().Be(StrategyRunReviewQueueTokens.FollowUpNone);
            var heldInbox = (await RunReviewInboxItemsAsync(client)).Should().ContainSingle().Subject;
            heldInbox.AuditReference.Should().Be(review.ReviewId);
            heldInbox.Label.Should().StartWith("Review concludes against run");

            // 3. A supporting review empties the queue and the inbox. The reads recorded nothing themselves.
            (await client.PostAsJsonAsync("/api/workstation/runs/paper-1/reviews",
                new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Research repeated; consistent."), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.Created);
            var settled = await client.GetFromJsonAsync<StrategyRunReviewQueueDto>(queueRoute, ServerJsonOptions);
            settled!.Items.Should().BeEmpty();
            settled.Counts.ReviewedCurrent.Should().Be(1);
            (await RunReviewInboxItemsAsync(client)).Should().BeEmpty();
            (await client.GetFromJsonAsync<StrategyRunReviewHistoryDto>("/api/workstation/runs/paper-1/reviews", ServerJsonOptions))!
                .Reviews.Should().HaveCount(2, "only the two posted reviews are retained");

            (await client.GetAsync(queueRoute + "?maxAgeDays=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.GetAsync(queueRoute + "?limit=201")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync(queueRoute, new { }, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunReviewQueue_OverHttp_IsReadableWithViewStrategies_HidesAnotherTenantsRuns_AndNeedsAStrategyPermission()
    {
        var root = Directory.CreateTempSubdirectory("meridian-run-review-queue-http-");
        try
        {
            const string queueRoute = "/api/workstation/run-reviews/queue";
            await using (var viewer = await CreateAppAsync(
                services => RegisterRunReviews(services, root.FullName), currentUserPermissions: UserPermission.ViewStrategies))
            {
                await SeedReviewedRunsAsync(viewer.Services, scope: "tenant-test");
                (await viewer.GetTestClient().GetFromJsonAsync<StrategyRunReviewQueueDto>(queueRoute, ServerJsonOptions))!
                    .Items.Should().ContainSingle();
            }

            await using (var elsewhere = await CreateAppAsync(
                services => RegisterRunReviews(services, root.FullName), currentUserPermissions: UserPermission.ManageStrategies))
            {
                await SeedReviewedRunsAsync(elsewhere.Services, scope: "tenant-elsewhere");
                var queue = await elsewhere.GetTestClient().GetFromJsonAsync<StrategyRunReviewQueueDto>(queueRoute, ServerJsonOptions);
                queue!.Items.Should().BeEmpty();
                queue.Counts.DeployedRuns.Should().Be(0, "another tenant's runs are not counted either");
                (await RunReviewInboxItemsAsync(elsewhere.GetTestClient())).Should().BeEmpty();
            }

            await using var trader = await CreateAppAsync(
                services => RegisterRunReviews(services, root.FullName), currentUserPermissions: UserPermission.ViewTrades);
            await SeedReviewedRunsAsync(trader.Services, scope: "tenant-test");
            (await trader.GetTestClient().GetAsync(queueRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<IReadOnlyList<OperatorWorkItemDto>> RunReviewInboxItemsAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/workstation/operator/inbox");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var inbox = await response.Content.ReadFromJsonAsync<OperatorInboxDto>(ServerJsonOptions);
        return [.. inbox!.Items.Where(item => item.Kind == OperatorWorkItemKindDto.StrategyRunReview)];
    }

    private static void RegisterRunReviews(IServiceCollection services, string root)
    {
        RegisterRunReadServices(services);
        services.AddSingleton<IStrategyRunReviewStore>(new JsonlStrategyRunReviewStore(root));
        services.AddSingleton(sp => new StrategyRunReviewService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyRunReviewStore>()));
        services.AddSingleton(sp => new StrategyRunReviewQueueService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyRunReviewStore>(),
            sp.GetRequiredService<StrategyRunReviewService>()));
    }

    // The comparison fixtures: a backtest and a paper run whose judged measures are all within range.
    private static async Task SeedReviewedRunsAsync(IServiceProvider services, string scope)
    {
        var runs = services.GetRequiredService<IStrategyRepository>();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["workstationTenantId"] = scope,
            ["workstationCompanyId"] = scope
        };
        await runs.RecordRunAsync((StrategyRunResearchComparisonTests.Research() with { ParameterSet = parameters })
            .WithStrategyArtifact("sa1-" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
        await runs.RecordRunAsync((StrategyRunResearchComparisonTests.Paper(fills: 60, commissionPerFill: 12.5m, maxDrawdown: 0.08m) with
        {
            ParameterSet = parameters
        }).WithStrategyArtifact("sa1-" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
    }
}
