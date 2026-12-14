using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.StrategyRevisionAssessmentTokens;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task RevisionAssessment_OverHttp_ListsWhatTheEarlierVersionHoldsAndTheRevisionDoesNot()
    {
        var root = Directory.CreateTempSubdirectory("meridian-revision-assessment-http-");
        try
        {
            var promotions = new StrategyRevisionAssessmentTests.RecordingPromotionStore();
            await using var app = await CreateAppAsync(
                services => RegisterRevisionAssessment(services, root.FullName, promotions),
                currentUserPermissions: UserPermission.ViewStrategies);
            var (first, second) = await SeedTwoVersionsAsync(app.Services, scope: "tenant-test");
            promotions.Records.Add(new StrategyPromotionRecord(
                "promo-paper", first.StrategyId, first.StrategyName, RunType.Backtest, RunType.Paper, first.RunId, "paper-v1",
                1.5, 0.02m, 0.10m, PromotionDecisionKinds.Approved, first.StartedAt.AddDays(1), ApprovedBy: "synthetic-reviewer")
            {
                StrategyArtifactId = first.StrategyArtifactId
            });

            var response = await app.GetTestClient().GetAsync(
                $"/api/workstation/runs/{first.RunId}/revision-assessment?againstRunId={second.RunId}");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var assessment = await response.Content.ReadFromJsonAsync<StrategyRevisionAssessmentDto>(ServerJsonOptions);
            assessment!.Status.Should().Be(StrategyVersionDiffTokens.StatusCompared);
            assessment.BaseArtifactId.Should().Be(first.StrategyArtifactId);
            assessment.TargetArtifactId.Should().Be(second.StrategyArtifactId);
            assessment.ChangedInputs.Should().Equal("Parameters");
            // The earlier version holds walk-forward evidence and a paper approval; the revision holds neither.
            StrategyRevisionAssessmentTests.Line(assessment, Tokens.KindWalkForward).Standing.Should().Be(Tokens.ToProduceAgain);
            var approval = StrategyRevisionAssessmentTests.Line(assessment, Tokens.KindPaperApproval);
            approval.Standing.Should().Be(Tokens.ToProduceAgain);
            approval.Base.Single().PromotionId.Should().Be("promo-paper");
            approval.TargetCount.Should().Be(0);
            StrategyRevisionAssessmentTests.Line(assessment, Tokens.KindLiveAuthorization).Standing.Should().Be(Tokens.NotHeld);
            promotions.Writes.Should().Be(0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RevisionAssessment_OverHttp_HidesRunsOfAnotherTenant_AndNeedsStrategyAccess()
    {
        var root = Directory.CreateTempSubdirectory("meridian-revision-assessment-http-");
        try
        {
            await using var app = await CreateAppAsync(
                services => RegisterRevisionAssessment(services, root.FullName, new StrategyRevisionAssessmentTests.RecordingPromotionStore()),
                currentUserPermissions: UserPermission.ViewStrategies);
            var (first, second) = await SeedTwoVersionsAsync(app.Services, scope: "tenant-elsewhere");
            var route = $"/api/workstation/runs/{first.RunId}/revision-assessment?againstRunId={second.RunId}";

            (await app.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await app.GetTestClient().GetAsync("/api/workstation/runs/unknown/revision-assessment")).StatusCode
                .Should().Be(HttpStatusCode.NotFound);

            await using var denied = await CreateAppAsync(
                services => RegisterRevisionAssessment(services, root.FullName, new StrategyRevisionAssessmentTests.RecordingPromotionStore()),
                currentUserPermissions: UserPermission.ViewTrades);
            (await denied.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RevisionAssessment_OverHttp_DoesNotHandOutApprovalsDecidedOnRunsThatNameNoTenant()
    {
        var root = Directory.CreateTempSubdirectory("meridian-revision-assessment-http-");
        try
        {
            var promotions = new StrategyRevisionAssessmentTests.RecordingPromotionStore();
            await using var app = await CreateAppAsync(
                services => RegisterRevisionAssessment(services, root.FullName, promotions),
                currentUserPermissions: UserPermission.ViewStrategies);
            var (first, second) = await SeedTwoVersionsAsync(app.Services, scope: null);
            promotions.Records.Add(new StrategyPromotionRecord(
                "promo-paper", first.StrategyId, first.StrategyName, RunType.Backtest, RunType.Paper, first.RunId, "paper-v1",
                1.5, 0.02m, 0.10m, PromotionDecisionKinds.Approved, first.StartedAt.AddDays(1), ApprovedBy: "synthetic-reviewer")
            {
                StrategyArtifactId = first.StrategyArtifactId
            });

            var response = await app.GetTestClient().GetAsync(
                $"/api/workstation/runs/{first.RunId}/revision-assessment?againstRunId={second.RunId}");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("promo-paper").And.NotContain("synthetic-reviewer");
            var assessment = await response.Content.ReadFromJsonAsync<StrategyRevisionAssessmentDto>(ServerJsonOptions);
            assessment!.UnassignedApprovalCount.Should().Be(1);
            StrategyRevisionAssessmentTests.Line(assessment, Tokens.KindPaperApproval).Standing.Should().Be(Tokens.Unavailable);
            // The runs themselves are legacy-visible, so run-held evidence is still read.
            StrategyRevisionAssessmentTests.Line(assessment, Tokens.KindWalkForward).Standing.Should().Be(Tokens.ToProduceAgain);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void RegisterRevisionAssessment(
        IServiceCollection services, string root, IPromotionRecordStore promotions)
    {
        RegisterRunReadServices(services);
        services.AddSingleton(new StrategyArtifactRegistry(root));
        services.AddSingleton(promotions);
        services.AddSingleton(sp => new StrategyVersionDiffService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<StrategyArtifactRegistry>()));
        services.AddSingleton(sp => new StrategyRevisionAssessmentService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<StrategyVersionDiffService>(),
            sp.GetRequiredService<IPromotionRecordStore>()));
    }

    private static async Task<(StrategyRunEntry First, StrategyRunEntry Second)> SeedTwoVersionsAsync(
        IServiceProvider services, string? scope)
    {
        var artifacts = services.GetRequiredService<StrategyArtifactRegistry>();
        var runs = services.GetRequiredService<IStrategyRepository>();
        var started = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);

        async Task<StrategyRunEntry> RecordAsync(string runId, string lookback, bool walkForward)
        {
            var artifactId = await artifacts.RetainAsync(new StrategyArtifact(
                "synthetic-momentum", StrategyAuthoringRoute.Code, "synthetic-revision",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = lookback },
                ["SPY"], "synthetic-dataset", "synthetic-realism"));
            // The test host serves tenant and company "tenant-test". A run with no scope is legacy-visible.
            var run = new StrategyRunEntry(
                runId, "synthetic-momentum", "Synthetic momentum", RunType.Backtest, started, EndedAt: null, Metrics: null,
                ParameterSet: scope is null
                    ? null
                    : new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["workstationTenantId"] = scope,
                        ["workstationCompanyId"] = scope
                    },
                WalkForwardEvidence: walkForward
                    ? new StrategyRunWalkForwardEvidence(1.1, 0.06m, 0.8, 4, started.AddHours(2))
                    : null)
            {
                StrategyArtifactId = artifactId
            };
            await runs.RecordRunAsync(run);
            return run;
        }

        return (await RecordAsync("bt-v1", "20", walkForward: true), await RecordAsync("bt-v2", "30", walkForward: false));
    }
}
