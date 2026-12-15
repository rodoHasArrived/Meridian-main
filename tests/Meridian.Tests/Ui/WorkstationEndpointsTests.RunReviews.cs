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

    private static void RegisterRunReviews(IServiceCollection services, string root)
    {
        RegisterRunReadServices(services);
        services.AddSingleton<IStrategyRunReviewStore>(new JsonlStrategyRunReviewStore(root));
        services.AddSingleton(sp => new StrategyRunReviewService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyRunReviewStore>()));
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
