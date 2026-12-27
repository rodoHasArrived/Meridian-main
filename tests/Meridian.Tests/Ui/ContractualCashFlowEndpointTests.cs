using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class ContractualCashFlowEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ContractualCashFlowRequest Request = new(new(2026, 1, 1), new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData("", StructuredCashFlowScenario.Base)]
    [InlineData("?scenario=Base", StructuredCashFlowScenario.Base)]
    [InlineData("?scenario=dOwN200", StructuredCashFlowScenario.Down200)]
    [InlineData("?scenario=0", StructuredCashFlowScenario.Base)]
    [InlineData("?scenario=7", StructuredCashFlowScenario.Stress)]
    public async Task Projection_get_forwards_the_selected_scenario_and_returns_its_evidence(
        string queryString, StructuredCashFlowScenario expected)
    {
        var id = Guid.Parse("73e4272b-fbe1-49cb-9722-8f3174b45f05");
        var service = Substitute.For<ISecurityMasterCashFlowService>();
        var projection = new StructuredCashFlowProjectionDto(id, StructuredCashFlowSourceKind.ClientProvided,
            expected, Request.KnowledgeCutoff, []);
        service.GetProjectionAsync(id, expected, Arg.Any<CancellationToken>()).Returns(projection);
        await using var app = await CreateApp(Substitute.For<IContractualCashFlowPreviewService>(),
            UserPermission.ViewSecurityMaster, cashFlow: service);
        using var client = app.GetTestClient();

        var response = await client.GetAsync($"/api/security-master/{id:D}/cashflow-projections{queryString}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<StructuredCashFlowProjectionDto>(Json);
        result!.SecurityId.Should().Be(id);
        result.Scenario.Should().Be(expected);
        await service.Received(1).GetProjectionAsync(id, expected, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("?scenario")]
    [InlineData("?scenario=")]
    [InlineData("?scenario=%20")]
    [InlineData("?scenario=Down250")]
    [InlineData("?scenario=8")]
    [InlineData("?scenario=-1")]
    [InlineData("?scenario=Base&scenario=Stress")]
    [InlineData("?scenario=Base&scenario=Base")]
    [InlineData("?scenario=Up100%2CUp200")]
    public async Task Projection_get_rejects_ambiguous_or_unknown_scenarios_before_calculation(string queryString)
    {
        var id = Guid.Parse("73e4272b-fbe1-49cb-9722-8f3174b45f05");
        var service = Substitute.For<ISecurityMasterCashFlowService>();
        await using var app = await CreateApp(Substitute.For<IContractualCashFlowPreviewService>(),
            UserPermission.ViewSecurityMaster, cashFlow: service);
        using var client = app.GetTestClient();

        var response = await client.GetAsync($"/api/security-master/{id:D}/cashflow-projections{queryString}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().ContainEquivalentOf("scenario");
        await service.DidNotReceive().GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<StructuredCashFlowScenario>(),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, HttpStatusCode.NoContent)]
    [InlineData(false, HttpStatusCode.Conflict)]
    public async Task Source_put_stores_the_session_identity_and_reports_a_blocked_update(bool stored, HttpStatusCode expected)
    {
        var id = Guid.Parse("73e4272b-fbe1-49cb-9722-8f3174b45f05");
        var service = Substitute.For<ISecurityMasterCashFlowService>();
        service.UpsertCashFlowSourceAsync(Arg.Any<UpsertCashFlowSourceRequest>(), Arg.Any<CancellationToken>()).Returns(stored);
        await using var app = await CreateApp(Substitute.For<IContractualCashFlowPreviewService>(),
            UserPermission.ModifySecurityMaster | UserPermission.ViewSecurityMaster, cashFlow: service);
        using var client = app.GetTestClient();

        var response = await client.PutAsJsonAsync($"/api/security-master/{id:D}/cashflow-source",
            new UpsertCashFlowSourceRequest(id, StructuredCashFlowSourceKind.ClientProvided, true, "Pat at Client Co", "someone.else"), Json);

        response.StatusCode.Should().Be(expected);
        if (!stored)
            (await response.Content.ReadAsStringAsync()).Should().Contain("ClientCashFlowSourceInForce").And.Contain("nothing was changed");
        await service.Received(1).UpsertCashFlowSourceAsync(
            Arg.Is<UpsertCashFlowSourceRequest>(request => request.Actor == "cashflow.operator" && request.ClientConfirmedBy == "Pat at Client Co"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Preview_is_a_permissioned_read_and_invalid_scenarios_are_400()
    {
        var service = Substitute.For<IContractualCashFlowPreviewService>();
        service.PreviewSecurityAsync(Arg.Any<Guid>(), Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>())
            .Returns<ContractualCashFlowResult?>(_ => throw new ArgumentException("Overlapping prepayment assumptions."));
        await using var app = await CreateApp(service, UserPermission.ViewSecurityMaster);
        using var client = app.GetTestClient();
        var response = await client.PostAsJsonAsync($"/api/security-master/{Guid.NewGuid()}/cashflow-projections/preview", Request, Json);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Overlapping prepayment assumptions");
    }

    [Theory]
    [InlineData(null, StructuredCashFlowScenario.Base)]
    [InlineData("Down200", StructuredCashFlowScenario.Down200)]
    public async Task Retained_security_run_replays_the_requested_scenario_after_store_restart(
        string? scenario, StructuredCashFlowScenario expected)
    {
        var securityId = Guid.Parse("a5216409-4871-4df4-90e2-5188d155c329");
        var runId = Guid.Parse("467d4895-77e7-46cd-a0d7-4e0ae6986631");
        var security = new SecurityDetailDto(securityId, "Bond", SecurityStatusDto.Active, "Synthetic fixed bullet", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 2,
                scheduleConventions = new { couponRateUnit = "Percent" },
                issueDate = "2026-01-01",
                maturity = "2027-01-01",
                par = 1000m,
                couponRate = 5m,
                paymentFrequency = "Quarterly",
                dayCount = "ACT/365"
            }), [], [], 1, Request.KnowledgeCutoff, null);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(securityId, Arg.Any<CancellationToken>()).Returns(security);
        query.GetRecordedByIdAsOfAsync(securityId, Request.KnowledgeCutoff, Arg.Any<CancellationToken>()).Returns(security);
        var service = new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>());
        var root = Directory.CreateTempSubdirectory("meridian-scenario-");
        try
        {
            var options = new StorageOptions { RootPath = root.FullName };
            await using var app = await CreateApp(service, UserPermission.ModifySecurityMaster, query, new FileContractualCashFlowRunStore(options));
            using var client = app.GetTestClient();
            var projection = new Dictionary<string, object>
            {
                ["valuationDate"] = Request.ValuationDate,
                ["knowledgeCutoff"] = Request.KnowledgeCutoff
            };
            if (scenario is not null)
                projection.Add("rateScenario", scenario);
            using var previewResponse = await client.PostAsJsonAsync(
                $"/api/security-master/{securityId}/cashflow-projections/preview", projection, Json);
            previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var preview = await previewResponse.Content.ReadFromJsonAsync<ContractualCashFlowResult>(Json);
            preview!.Blockers.Should().BeEmpty();

            using var response = await client.PostAsJsonAsync($"/api/security-master/{securityId}/cashflow-projections/runs",
                new { runId, projection }, Json);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var retained = await new FileContractualCashFlowRunStore(options).GetAsync("Security", securityId, runId);
            retained.Should().NotBeNull();
            retained!.Request.RateScenario.Should().Be(expected);
            retained.Result.Evidence.InputHash.Should().Be(preview.Evidence.InputHash);
            ContractualCashFlowEngine.Verify(retained).Should().BeTrue();
            var replay = ContractualCashFlowEngine.Replay(retained);
            replay.Events.Should().Equal(retained.Result.Events);
            // Contractual fixed interest on USD 1,000 over 365 days at 5% is USD 50 under either rate scenario.
            replay.Events.Sum(static item => item.CashInterest).Should().BeApproximately(50m, .00000003m);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, "Up100,Up200")]
    [InlineData(true, "Up100,Up200")]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    public async Task Contractual_security_requests_reject_invalid_rate_scenarios_before_preview_or_retention(
        bool retain, object rateScenario)
    {
        var securityId = Guid.Parse("a5216409-4871-4df4-90e2-5188d155c329");
        var preview = Substitute.For<IContractualCashFlowPreviewService>();
        var runs = Substitute.For<IContractualCashFlowRunStore>();
        await using var app = await CreateApp(preview, UserPermission.ModifySecurityMaster, runs: runs);
        using var client = app.GetTestClient();
        var projection = new { Request.ValuationDate, Request.KnowledgeCutoff, rateScenario };
        var route = $"/api/security-master/{securityId}/cashflow-projections";
        using var response = retain
            ? await client.PostAsJsonAsync(route + "/runs", new { runId = Guid.NewGuid(), projection }, Json)
            : await client.PostAsJsonAsync(route + "/preview", projection, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await preview.DidNotReceive().PreviewSecurityAsync(Arg.Any<Guid>(), Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>());
        await runs.DidNotReceive().SaveAsync(Arg.Any<ContractualCashFlowRun>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Missing_view_permission_cannot_calculate_and_viewer_cannot_retain_runs()
    {
        var service = Substitute.For<IContractualCashFlowPreviewService>();
        await using (var app = await CreateApp(service, (UserPermission)0))
        {
            var denied = await app.GetTestClient().PostAsJsonAsync($"/api/security-master/{Guid.NewGuid()}/cashflow-projections/preview", Request, Json);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        await using (var app = await CreateApp(service, UserPermission.ViewSecurityMaster))
        {
            var denied = await app.GetTestClient().PostAsJsonAsync($"/api/security-master/{Guid.NewGuid()}/cashflow-projections/runs", new CreateContractualCashFlowRunRequest(Guid.NewGuid(), Request), Json);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        await service.DidNotReceive().PreviewSecurityAsync(Arg.Any<Guid>(), Arg.Any<ContractualCashFlowRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Malformed_retained_schedule_returns_a_blocker_without_retaining_a_run(bool retainRun)
    {
        var id = Guid.NewGuid();
        var security = new SecurityDetailDto(id, "Bond", SecurityStatusDto.Active, "Synthetic schedule", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.Deserialize<JsonElement>("""
                {"issueDate":"2026-01-01","maturity":"2027-01-01","par":1000,
                 "couponRate":5,"paymentFrequency":"Quarterly","dayCount":"ACT/365",
                 "principalSchedule":[{"paymentDate":"2026-07-01","amount":0}]}
                """), [], [], 1, Request.KnowledgeCutoff, null);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(security);
        query.GetRecordedByIdAsOfAsync(id, Request.KnowledgeCutoff, Arg.Any<CancellationToken>()).Returns(security);
        var runs = Substitute.For<IContractualCashFlowRunStore>();
        var service = new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>());
        await using var app = await CreateApp(service, UserPermission.ModifySecurityMaster, query, runs);
        using var client = app.GetTestClient();

        var response = retainRun
            ? await client.PostAsJsonAsync($"/api/security-master/{id}/cashflow-projections/runs",
                new CreateContractualCashFlowRunRequest(Guid.NewGuid(), Request), Json)
            : await client.PostAsJsonAsync($"/api/security-master/{id}/cashflow-projections/preview", Request, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ContractualCashFlowResult>(Json);
        result!.Blockers.Should().ContainSingle().Which.Code.Should().Be("ContractInputsUnavailable");
        result.Events.Should().BeEmpty();
        result.ResolvedContract.Should().BeNull();
        await runs.DidNotReceive().SaveAsync(Arg.Any<ContractualCashFlowRun>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Retaining_a_calculated_fx_forward_preview_is_a_conflict_with_the_reason()
    {
        var id = Guid.NewGuid();
        var security = new SecurityDetailDto(id, "FxForward", SecurityStatusDto.Active, "EUR/USD forward", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.Deserialize<JsonElement>("""
                {"baseCurrency":"EUR","quoteCurrency":"USD","forwardRate":1.10,"valueDate":"2026-06-30",
                 "notional":1000000,"settlementType":"Physical"}
                """), [], [], 1, Request.KnowledgeCutoff, null);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(security);
        query.GetRecordedByIdAsOfAsync(id, Request.KnowledgeCutoff, Arg.Any<CancellationToken>()).Returns(security);
        var runs = Substitute.For<IContractualCashFlowRunStore>();
        var service = new ContractualCashFlowPreviewService(query, Substitute.For<ISecurityMasterCashFlowService>());
        await using var app = await CreateApp(service, UserPermission.ModifySecurityMaster, query, runs);
        using var client = app.GetTestClient();
        var route = $"/api/security-master/{id}/cashflow-projections";

        var preview = await (await client.PostAsJsonAsync($"{route}/preview", Request, Json)).Content.ReadFromJsonAsync<ContractualCashFlowResult>(Json);
        preview!.IsCalculated.Should().BeTrue(string.Join(" ", preview.Blockers.Select(static blocker => blocker.Message)));
        preview.ResolvedContract.Should().BeNull();
        var response = await client.PostAsJsonAsync($"{route}/runs", new CreateContractualCashFlowRunRequest(Guid.NewGuid(), Request), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ContractNotRetainable").And.Contain("two currencies");
        await runs.DidNotReceive().SaveAsync(Arg.Any<ContractualCashFlowRun>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Compare_reads_two_retained_runs_of_the_subject_and_refuses_missing_or_identical_runs()
    {
        var id = Guid.NewGuid();
        var contract = new ContractualCashFlowContract(new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1), "USD",
            [new("main", 1000, 3, Meridian.Contracts.SecurityMaster.DayCountConvention.Actual365, 0.10m)]);
        var left = new ContractualCashFlowRun(Guid.NewGuid(), "Security", id, Request.KnowledgeCutoff, contract, Request, ContractualCashFlowEngine.Calculate(contract, Request));
        var richer = contract with { Streams = [contract.Streams[0] with { FixedRate = 0.12m }] };
        var right = new ContractualCashFlowRun(Guid.NewGuid(), "Security", id, Request.KnowledgeCutoff, richer, Request, ContractualCashFlowEngine.Calculate(richer, Request));
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(id, "Bond", SecurityStatusDto.Active, "Bond", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), [], [], 1, Request.KnowledgeCutoff, null));
        var runs = Substitute.For<IContractualCashFlowRunStore>();
        runs.GetAsync("Security", id, left.RunId, Arg.Any<CancellationToken>()).Returns(left);
        runs.GetAsync("Security", id, right.RunId, Arg.Any<CancellationToken>()).Returns(right);
        await using var app = await CreateApp(Substitute.For<IContractualCashFlowPreviewService>(), UserPermission.ViewSecurityMaster, query, runs);
        using var client = app.GetTestClient();

        var response = await client.GetAsync($"/api/security-master/{id}/cashflow-projections/runs/{left.RunId}/compare/{right.RunId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var comparison = await response.Content.ReadFromJsonAsync<ContractualCashFlowRunComparison>(Json);
        comparison!.LeftRunId.Should().Be(left.RunId);
        comparison.RightRunId.Should().Be(right.RunId);
        comparison.LeftReplayVerified.Should().BeTrue();
        comparison.CashDeltas.Should().NotBeEmpty().And.OnlyContain(delta => delta.Delta > 0m);

        (await client.GetAsync($"/api/security-master/{id}/cashflow-projections/runs/{left.RunId}/compare/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/security-master/{id}/cashflow-projections/runs/{left.RunId}/compare/{left.RunId}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Runs_list_summarizes_retained_packets_for_viewers_hides_foreign_tenant_runs_and_reports_unverifiable_ones()
    {
        var id = Guid.NewGuid();
        var contract = new ContractualCashFlowContract(new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1), "USD",
            [new("main", 1000, 3, Meridian.Contracts.SecurityMaster.DayCountConvention.Actual365, 0.10m)]);
        var result = ContractualCashFlowEngine.Calculate(contract, Request);
        var visible = new ContractualCashFlowRun(Guid.NewGuid(), "Security", id, Request.KnowledgeCutoff, contract, Request, result, "operator-a");
        var bound = visible with
        {
            RunId = Guid.NewGuid(),
            AttestationContext = new("tenant-other", "company-other", "operator-a", Meridian.Contracts.Workstation.OperationsActionOriginDto.HumanOperator)
        };
        var unverifiable = Guid.NewGuid();
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(id, "Bond", SecurityStatusDto.Active, "Bond", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), [], [], 1, Request.KnowledgeCutoff, null));
        var runs = Substitute.For<IContractualCashFlowRunStore>();
        runs.ListAsync("Security", id, Arg.Any<CancellationToken>()).Returns(new ContractualCashFlowRunListing[]
        {
            new(visible.RunId, visible, null), new(bound.RunId, bound, null), new(unverifiable, null, "failed verification")
        });

        await using (var app = await CreateApp(Substitute.For<IContractualCashFlowPreviewService>(), UserPermission.ViewSecurityMaster, query, runs))
        {
            using var client = app.GetTestClient();
            var response = await client.GetAsync($"/api/security-master/{id}/cashflow-projections/runs");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var summaries = await response.Content.ReadFromJsonAsync<ContractualCashFlowRunSummary[]>(Json);
            summaries!.Select(static s => s.RunId).Should().Equal(visible.RunId, unverifiable);
            summaries[0].Verified.Should().BeTrue();
            summaries[0].Actor.Should().Be("operator-a");
            summaries[0].ValuationDate.Should().Be(Request.ValuationDate);
            summaries[0].EventCount.Should().Be(result.Events.Count);
            summaries[0].TotalNetCash.Should().Be(result.Events.Sum(static e => e.NetCash));
            summaries[0].OutputHash.Should().Be(result.Evidence.OutputHash);
            summaries[0].HypotheticalContract.Should().BeFalse();
            summaries[1].Verified.Should().BeFalse();
            summaries[1].VerificationFailure.Should().Be("failed verification");
            summaries[1].OutputHash.Should().BeNull();

            (await client.GetAsync($"/api/security-master/{Guid.NewGuid()}/cashflow-projections/runs")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await using (var app = await CreateApp(Substitute.For<IContractualCashFlowPreviewService>(), (UserPermission)0, query, runs))
        {
            (await app.GetTestClient().GetAsync($"/api/security-master/{id}/cashflow-projections/runs")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        await runs.Received(1).ListAsync("Security", id, Arg.Any<CancellationToken>());
    }

    private static async Task<WebApplication> CreateApp(IContractualCashFlowPreviewService service, UserPermission permissions,
        ISecurityMasterQueryService? query = null, IContractualCashFlowRunStore? runs = null,
        ISecurityMasterCashFlowService? cashFlow = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(query ?? Substitute.For<ISecurityMasterQueryService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        builder.Services.AddSingleton(service);
        if (cashFlow is not null)
            builder.Services.AddSingleton(cashFlow);
        if (runs is not null)
            builder.Services.AddSingleton(runs);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "cashflow.operator";
            await next();
        });
        app.MapSecurityMasterEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
