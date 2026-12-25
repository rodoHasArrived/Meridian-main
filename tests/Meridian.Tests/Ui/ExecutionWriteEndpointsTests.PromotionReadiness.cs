using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The approval readiness route: a read for a paper target, restricted to people who could make
/// the approval for a live one, and never a decision.
/// </summary>
public sealed partial class ExecutionWriteEndpointsTests
{
    [Fact]
    public async Task PromotionReadiness_PaperTarget_ReportsEveryItemToAReaderAndDecidesNothing()
    {
        await using var app = await CreateAppAsync(
            services => RegisterPromotionServices(services), UserPermission.ViewStrategies, currentUser: "ops-reader");
        var client = app.GetTestClient();

        var response = await client.PostAsync(
            UiApiRoutes.PromotionApprovalReadiness,
            JsonContent(new PromotionApprovalRequest(
                RunId: "run-backtest-01",
                ApprovalReason: "Looking before deciding.",
                ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
                EvidenceReferences: CreatePromotionEvidenceReferences(RunType.Paper))));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var readiness = await ReadAsync<PromotionApprovalReadiness>(response);
        readiness.TargetMode.Should().Be(RunType.Paper);
        readiness.Items.Select(item => item.Item).Should().Equal(PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper));
        readiness.Gates.Single(gate => gate.Code == PromotionReadinessGateCodes.ReviewerAndReason).Status
            .Should().Be(PromotionReadinessStatus.Passed, "the signed-in user is the approver the approval would record");
        readiness.CanApprove.Should().BeTrue();
        readiness.CheckedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        var history = await ReadAsync<StrategyPromotionRecord[]>(await client.GetAsync("/api/promotion/history"));
        history.Should().BeEmpty("a ready answer is not an approval");
    }

    [Fact]
    public async Task PromotionReadiness_WritesStatusesEvidenceStatesAndModesAsNames()
    {
        await using var app = await CreateAppAsync(
            services => RegisterPromotionServices(services), UserPermission.ViewStrategies, currentUser: "ops-reader");

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.PromotionApprovalReadiness,
            JsonContent(new PromotionApprovalRequest(
                RunId: "run-backtest-01",
                ApprovalReason: "Looking before deciding.",
                ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
                EvidenceReferences: CreatePromotionEvidenceReferences(RunType.Paper))));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("sourceMode").GetString().Should().Be("Backtest", "the browser reads the mode by name");
        root.GetProperty("targetMode").GetString().Should().Be("Paper");
        root.GetProperty("gates").EnumerateArray()
            .Select(gate => gate.GetProperty("status").GetString())
            .Should().NotBeEmpty().And.OnlyContain(status => status == "Passed" || status == "Blocked");
        root.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("evidence").GetString())
            .Should().NotBeEmpty().And.OnlyContain(state => state == "Missing" || state == "Invalid" || state == "Accepted");
    }

    [Fact]
    public async Task PromotionEvaluate_WritesModesAsNames()
    {
        await using var app = await CreateAppAsync(
            services => RegisterPromotionServices(services), UserPermission.ViewStrategies, currentUser: "ops-reader");

        var response = await app.GetTestClient().GetAsync("/api/promotion/evaluate/run-backtest-01");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("sourceMode").ValueKind.Should().Be(JsonValueKind.String,
            "the browser compares the promotion modes as text and an ordinal broke its cooling-off and live-gate checks");
        root.GetProperty("sourceMode").GetString().Should().Be("Backtest");
        root.GetProperty("targetMode").GetString().Should().Be("Paper");
    }

    [Fact]
    public void PromotionEvaluationResult_StillReadsTheOrdinalModesOlderHostsWrote()
    {
        var result = JsonSerializer.Deserialize<PromotionEvaluationResult>(
            """{"runId":"run-1","sourceMode":1,"targetMode":2,"isEligible":false,"sharpeRatio":0,"maxDrawdownPercent":0,"totalReturn":0,"reason":"x"}""",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        result!.SourceMode.Should().Be(RunType.Paper);
        result.TargetMode.Should().Be(RunType.Live);
    }

    [Fact]
    public async Task PromotionReadiness_WithoutStrategyReadPermission_IsForbidden()
    {
        await using var app = await CreateAppAsync(
            services => RegisterPromotionServices(services), currentUserPermissions: UserPermission.ViewTrades);

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.PromotionApprovalReadiness, JsonContent(new PromotionApprovalRequest("run-backtest-01")));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("run-that-does-not-exist", "execution-test-tenant")]
    [InlineData("run-backtest-01", "another-tenant")]
    public async Task PromotionReadiness_MissingRunAndAnotherTenantsRun_AreTheSameNotFound(string runId, string callerTenant)
    {
        await using var app = await CreateAppAsync(
            services => RegisterPromotionServices(services), currentTenantId: callerTenant);

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.PromotionApprovalReadiness,
            JsonContent(new PromotionApprovalRequest(runId, ApprovalReason: "Checking.")));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var readiness = await ReadAsync<PromotionApprovalReadiness>(response);
        readiness.Found.Should().BeFalse();
        readiness.FirstBlocker.Should().Be("Run not found.");
        readiness.Gates.Should().BeEmpty();
        readiness.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task PromotionReadiness_BlankRun_IsABadRequest()
    {
        await using var app = await CreateAppAsync(services => RegisterPromotionServices(services));

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.PromotionApprovalReadiness, JsonContent(new PromotionApprovalRequest(" ")));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(UserPermission.ViewStrategies)]
    [InlineData(UserPermission.ManageStrategies)]
    public async Task PromotionReadiness_LiveTarget_IsRefusedToACallerWhoCouldNotMakeTheApproval(UserPermission permissions)
    {
        // The paper run retains no fund account, so nobody holds authority over a live approval
        // of it: not a reader, and not a strategy manager either. Neither may learn what the
        // live checks would say about its overrides, broker connection or paper review.
        await using var app = await CreateAppAsync(services => RegisterPromotionServices(services), permissions);
        var store = app.Services.GetRequiredService<StrategyRunStore>();
        var backtest = await store.GetRunByIdAsync("run-backtest-01");
        await store.RecordRunAsync(backtest! with { RunId = "run-paper-01", RunType = RunType.Paper });

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.PromotionApprovalReadiness,
            JsonContent(new PromotionApprovalRequest(
                RunId: "run-paper-01",
                ApprovalReason: "Probing live readiness.",
                ManualOverrideId: "guessed-override")));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
