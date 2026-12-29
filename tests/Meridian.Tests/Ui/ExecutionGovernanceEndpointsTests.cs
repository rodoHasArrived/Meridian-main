using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Risk;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Meridian.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class ExecutionGovernanceEndpointsTests
{
    private const string ApprovedLiveRunId = "run-live";
    private static readonly Guid LiveFundAccountId = Guid.Parse("53bf0251-17f6-4fb7-8dbe-6fb4966e2749");

    [Fact]
    public async Task Preview_RequiresAccountAccessBeforeCallingObservationService()
    {
        var preview = Substitute.For<IOrderPreviewService>();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(preview);
        });
        var response = await app.GetTestClient().PostAsync("/api/execution/orders/preview", JsonContent(new
        { fundAccountId = Guid.NewGuid(), symbol = "SPY", type = 1, side = 0, quantity = 1, clientOrderId = "preview-test" }));
        response.IsSuccessStatusCode.Should().BeFalse();
        await preview.DidNotReceive().PreviewAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
        var missingAccount = await app.GetTestClient().PostAsync("/api/execution/orders/preview", JsonContent(new
        { symbol = "SPY", type = 1, side = 0, quantity = 1 }));
        missingAccount.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/api/execution/journal/orders")]
    [InlineData("/api/execution/journal/orders/ord-1/timeline")]
    [InlineData("/api/execution/journal/summary")]
    [InlineData("/api/execution/journal/execution-quality")]
    [InlineData("/api/execution/notifications")]
    public async Task WorkflowReads_RejectUnauthorizedAccountsBeforeResolvingJournal(string path)
    {
        await using var app = await CreateAppAsync(services => RegisterFundAccountScope(services, LiveFundAccountId));
        var response = await app.GetTestClient().GetAsync($"{path}?accountId={Guid.NewGuid():D}");
        response.IsSuccessStatusCode.Should().BeFalse();
        response.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task OrderTimeline_ReadsTheRetainedJournalWithoutClaimingABrokerOutcome()
    {
        var root = CreateTempRoot();
        try
        {
            await using var journal = new ExecutionJournal(root);
            var at = new DateTimeOffset(2026, 4, 6, 14, 30, 0, TimeSpan.Zero);
            const string scope = "local-paper:fixture";
            await journal.AppendAsync(new(1, "dispatch:timeline", scope, LiveFundAccountId, "timeline", "Dispatch", at, Request: new()
            {
                ClientOrderId = "timeline",
                FundAccountId = LiveFundAccountId,
                Symbol = "SPY",
                Type = OrderType.Market,
                Side = OrderSide.Buy,
                Quantity = 10m
            }));
            await using var app = await CreateAppAsync(services =>
            {
                RegisterFundAccountScope(services, LiveFundAccountId);
                var gateway = Substitute.For<IExecutionGateway>();
                gateway.GatewayId.Returns("fixture");
                services.AddSingleton(journal);
                services.AddSingleton<ExecutionWorkflowWorker>(_ => new(journal, new ExecutionAlertService(journal),
                    new LiveBrokeragePortfolioSyncService(() => null, () => null,
                        new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance)),
                    Substitute.For<IHttpClientFactory>(), NullLogger<ExecutionWorkflowWorker>.Instance, TimeProvider.System, gateway));
            }, UserPermission.ViewTrades);
            using var client = app.GetTestClient();

            using var response = JsonDocument.Parse(await client.GetStringAsync(
                $"/api/execution/journal/orders/timeline/timeline?accountId={LiveFundAccountId:D}"));
            var timeline = response.RootElement;
            timeline.GetProperty("orderId").GetString().Should().Be("timeline");
            timeline.GetProperty("steps").EnumerateArray().Select(step => step.GetProperty("stage").GetString())
                .Should().Equal("Intent", "Controls", "Approval", "Submission", "BrokerAcknowledgement", "Fills", "Booking");
            var acknowledgement = timeline.GetProperty("steps").EnumerateArray()
                .Single(step => step.GetProperty("stage").GetString() == "BrokerAcknowledgement");
            acknowledgement.GetProperty("status").GetString().Should().Be("InProgress");

            using var missing = await client.GetAsync($"/api/execution/journal/orders/absent/timeline?accountId={LiveFundAccountId:D}");
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecutionQuality_ChecksAccountBeforeBudgetAndRequiresTradeReadAccess()
    {
        const string path = "/api/execution/journal/execution-quality";
        await using var scoped = await CreateAppAsync(services => RegisterFundAccountScope(services, LiveFundAccountId));
        using var denied = await scoped.GetTestClient().GetAsync($"{path}?accountId={Guid.NewGuid():D}&budgetBasisPoints=invalid");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var restricted = await CreateAppAsync(services => RegisterFundAccountScope(services, LiveFundAccountId),
            UserPermission.ViewStrategies);
        using var unreadable = await restricted.GetTestClient().GetAsync($"{path}?accountId={LiveFundAccountId:D}&budgetBasisPoints=50");
        unreadable.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ExecutionQuality_BudgetPricesOnlyTheSelectedAccountsScopedRunAndFilledQuantity()
    {
        var root = CreateTempRoot();
        try
        {
            await using var journal = new ExecutionJournal(root);
            var at = new DateTimeOffset(2026, 4, 6, 14, 30, 0, TimeSpan.Zero);
            async Task RecordSaleAsync(string id, string run, string scope, Guid account)
            {
                await journal.AppendAsync(new(1, $"dispatch:{id}", scope, account, id, "Dispatch", at, Request: new()
                {
                    ClientOrderId = id,
                    FundAccountId = account,
                    Symbol = "SPY",
                    Type = OrderType.Market,
                    Side = OrderSide.Sell,
                    Quantity = 10m,
                    Metadata = new Dictionary<string, string> { ["runId"] = run }
                }, Reference: new(100m, at, "test quote"), ReportingAssetClass: "USD_US_EQUITY"));
                await journal.AppendAsync(new(1, $"fill:{id}", scope, account, id, "PartialFill", at.AddSeconds(1), Report: new()
                {
                    OrderId = id,
                    Symbol = "SPY",
                    Side = OrderSide.Sell,
                    FilledQuantity = 4m,
                    FillPrice = 99.50m,
                    Commission = 0.20m,
                    Fees = 0.05m,
                    SlippageCost = 0.15m,
                    OrderStatus = Meridian.Execution.Sdk.OrderStatus.PartiallyFilled,
                    ReportType = ExecutionReportType.PartialFill,
                    Timestamp = at.AddSeconds(1)
                }));
            }

            const string scope = "local-paper:fixture";
            await RecordSaleAsync("covered", "Run-A", scope, LiveFundAccountId);
            await RecordSaleAsync("different-case", "run-a", scope, LiveFundAccountId);
            await RecordSaleAsync("other-scope", "Run-A", "local-paper:other", LiveFundAccountId);
            await RecordSaleAsync("other-account", "Run-A", scope, Guid.NewGuid());
            var retained = await journal.ReadAsync();
            await using var app = await CreateAppAsync(services =>
            {
                RegisterFundAccountScope(services, LiveFundAccountId);
                var gateway = Substitute.For<IExecutionGateway>();
                gateway.GatewayId.Returns("fixture");
                services.AddSingleton(journal);
                services.AddSingleton<ExecutionWorkflowWorker>(_ => new(journal, new ExecutionAlertService(journal),
                    new LiveBrokeragePortfolioSyncService(() => null, () => null,
                        new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance)),
                    Substitute.For<IHttpClientFactory>(), NullLogger<ExecutionWorkflowWorker>.Instance, TimeProvider.System, gateway));
            }, UserPermission.ViewTrades);
            using var client = app.GetTestClient();
            var path = $"/api/execution/journal/execution-quality?accountId={LiveFundAccountId:D}";
            var window = "&from=2026-04-06T16:30:00%2B02:00&to=2026-04-06T14:30:00.500Z";
            using var response = JsonDocument.Parse(await client.GetStringAsync($"{path}{window}&runId=Run-A&budgetBasisPoints=50"));
            var quality = response.RootElement;
            quality.GetProperty("accountId").GetGuid().Should().Be(LiveFundAccountId);
            quality.GetProperty("runId").GetString().Should().Be("Run-A");
            quality.GetProperty("budgetBasisPoints").GetDecimal().Should().Be(50m);
            var order = quality.GetProperty("orders").EnumerateArray().Single();
            order.GetProperty("orderId").GetString().Should().Be("covered");
            order.GetProperty("costCoverage").GetString().Should().Be("measured");
            order.GetProperty("unfilledQuantity").GetDecimal().Should().Be(6m);
            order.GetProperty("netFillCashFlow").GetDecimal().Should().Be(397.60m);
            // 4 sold 0.50 below the reference, plus 0.40 in charges. The 50 bp allowance covers 4 x 100.
            order.GetProperty("cost").GetProperty("totalCost").GetDecimal().Should().Be(2.40m);
            var total = quality.GetProperty("total").GetProperty("cost");
            total.GetProperty("budgetAmount").GetDecimal().Should().Be(2m);
            total.GetProperty("excessCost").GetDecimal().Should().Be(0.40m);

            using var all = JsonDocument.Parse(await client.GetStringAsync(path));
            all.RootElement.GetProperty("orders").GetArrayLength().Should().Be(2);
            all.RootElement.GetProperty("total").GetProperty("cost").TryGetProperty("budgetAmount", out _).Should().BeFalse();
            using var zero = JsonDocument.Parse(await client.GetStringAsync($"{path}&budgetBasisPoints=0&runId=Run-A"));
            zero.RootElement.GetProperty("total").GetProperty("cost").GetProperty("excessCost").GetDecimal().Should().Be(2.40m);

            foreach (var invalid in new[] { "budgetBasisPoints=-1", "budgetBasisPoints=10000.1", "budgetBasisPoints=1,2",
                "budgetBasisPoints=", "budgetBasisPoints=5&budgetBasisPoints=6", "runId=%20", "runId=A&runId=B",
                "from=unknown", "from=2026-04-06&to=2026-04-06", "from=2026-04-07&to=2026-04-06" })
            {
                using var rejected = await client.GetAsync($"{path}&{invalid}");
                rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest, "invalid query {0} must not widen the result", invalid);
            }
            (await journal.ReadAsync()).Should().Equal(retained, "reading a budget cannot change retained execution evidence");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ControlsEndpoints_UpdateCircuitBreakerAndExposeAuditTrail()
    {
        var tempRoot = CreateTempRoot();
        var oms = Substitute.For<IOrderManager>();
        oms.GetOpenOrders().Returns(Array.Empty<OrderState>());
        oms.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>())
            .Returns(KillSwitchSweepResult.Empty with { BrokerVerified = true });

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton(oms);
        });

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");

        var response = await client.PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = true, reason = "manual halt" }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // The sweep runs under the operator's kill-switch authority, so each cancellation it makes
        // records who opened the breaker.
        await oms.Received(1).CancelAllAsync(
            Arg.Is<OrderCancelAllCommand>(command =>
                command.Authority.Origin == OrderCommandOrigin.KillSwitch && command.Authority.Actor == "ops-user"),
            Arg.Any<CancellationToken>());

        var controlsResponse = await client.GetAsync("/api/execution/controls");
        controlsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var controlsJson = JsonDocument.Parse(await controlsResponse.Content.ReadAsStringAsync());
        controlsJson.RootElement.GetProperty("circuitBreaker").GetProperty("isOpen").GetBoolean().Should().BeTrue();

        var auditResponse = await client.GetAsync("/api/execution/audit?take=10");
        auditResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var auditEntries = JsonSerializer.Deserialize<ExecutionAuditEntry[]>(
            await auditResponse.Content.ReadAsStringAsync(),
            JsonOptions());

        auditEntries.Should().NotBeNull();
        auditEntries!.Should().Contain(entry =>
            entry.Action == "CircuitBreakerOpened" &&
            entry.Actor == "ops-user");
        auditEntries.Should().Contain(entry =>
            entry.Action == "CircuitBreakerCancelAll" &&
            entry.Outcome == "Completed",
            because: "opening the breaker is the kill switch and must sweep the open book with an audited outcome");
    }

    [Fact]
    public async Task CircuitBreaker_RequestAbortedAfterTheBody_StillHaltsSweepsAndAudits()
    {
        var tempRoot = CreateTempRoot();
        var (app, oms) = await CreateBreakerAppAsync(tempRoot, abortAfterRequestBody: true);
        await using var _ = app;

        // The client has gone, so the response may never arrive; what matters is the state left behind.
        try
        {
            await app.GetTestClient().PostAsync(
                "/api/execution/controls/circuit-breaker",
                JsonContent(new { isOpen = true, reason = "manual halt" }));
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException)
        {
        }

        app.Services.GetRequiredService<ExecutionOperatorControlService>().GetSnapshot().CircuitBreaker.IsOpen
            .Should().BeTrue("a dropped request must not roll back or skip the halt");
        await oms.Received(1).CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
        var retained = await app.Services.GetRequiredService<ExecutionAuditTrailService>().GetAllAsync();
        retained.Should().Contain(entry => entry.Action == "CircuitBreakerOpened");
        retained.Should().ContainSingle(entry => entry.Action == "CircuitBreakerCancelAll" && entry.Outcome == "Completed",
            "the sweep is owed to the desk, not to the request that asked for it");
    }

    [Fact]
    public async Task CircuitBreaker_WhenTheControlsSnapshotCannotBeSaved_HaltsSweepsAndSaysTheHaltWasNotSaved()
    {
        var tempRoot = CreateTempRoot();
        var (app, oms) = await CreateBreakerAppAsync(tempRoot, blockControlsSnapshot: true);
        await using var _ = app;

        var response = await app.GetTestClient().PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = true, reason = "manual halt" }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("circuitBreaker").GetProperty("isOpen").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("haltPersisted").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("haltPendingTripMarkerWritten").GetBoolean().Should().BeTrue();
        await oms.Received(1).CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());

        var retained = await app.Services.GetRequiredService<ExecutionAuditTrailService>().GetAllAsync();
        retained.Should().Contain(entry => entry.Action == "CircuitBreakerOpenNotPersisted");
        retained.Should().Contain(entry => entry.Action == "CircuitBreakerCancelAll");
        File.Exists(Path.Combine(tempRoot, "controls", "pending-circuit-breaker-trip.txt")).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task CircuitBreakerReset_WithoutAReason_IsRefused(string? reason)
    {
        var tempRoot = CreateTempRoot();
        var (app, _) = await CreateBreakerAppAsync(tempRoot);
        await using var __ = app;
        var client = app.GetTestClient();
        (await client.PostAsync("/api/execution/controls/circuit-breaker", JsonContent(new { isOpen = true, reason = "halt" })))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        app.Services.GetRequiredService<ExecutionOperatorControlService>().GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task CircuitBreakerReset_AfterACompletedSweep_Resumes()
    {
        var tempRoot = CreateTempRoot();
        var (app, _) = await CreateBreakerAppAsync(tempRoot,
            sweep: KillSwitchSweepResult.From(1, 1, []) with { BrokerVerified = true });
        await using var __ = app;
        var client = app.GetTestClient();
        await client.PostAsync("/api/execution/controls/circuit-breaker", JsonContent(new { isOpen = true, reason = "halt" }));

        var response = await client.PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason = "book verified empty" }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Services.GetRequiredService<ExecutionOperatorControlService>().GetSnapshot().CircuitBreaker.IsOpen.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CircuitBreakerReset_AutomatedTripUsesTheSweepForThatHalt(bool verified)
    {
        var (app, oms) = await CreateBreakerAppAsync(CreateTempRoot(),
            sweep: KillSwitchSweepResult.Empty with { BrokerVerified = verified });
        await using var __ = app;
        var controls = app.Services.GetRequiredService<ExecutionOperatorControlService>();
        var audit = app.Services.GetRequiredService<ExecutionAuditTrailService>();
        var handler = new KillSwitchSweepTripHandler(() => oms, NullLogger<KillSwitchSweepTripHandler>.Instance, audit);
        var breach = Substitute.For<IRiskRule>();
        breach.RuleName.Returns("exposure");
        breach.Severity.Returns(RiskRuleSeverity.Critical);
        breach.EvaluateAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("Exposure exceeded"));
        var validator = new CompositeRiskValidator([breach], NullLogger<CompositeRiskValidator>.Instance,
            operatorControls: controls, tripHandler: handler);

        var decision = await validator.ValidateOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });

        decision.IsApproved.Should().BeFalse();
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
        await oms.Received(1).CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
        using var client = app.GetTestClient();
        var response = await client.PostAsync("/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason = "reviewed the critical breach" }));
        response.StatusCode.Should().Be(verified ? HttpStatusCode.OK : HttpStatusCode.Conflict);
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().Be(!verified);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("uncertified")]
    [InlineData("no-evidence")]
    [InlineData("conflicting-evidence")]
    [InlineData("inconsistent-count")]
    public async Task CircuitBreakerReset_AfterAnUnresolvedSweep_NeedsAnExplicitAcknowledgement(string shape)
    {
        var tempRoot = CreateTempRoot();
        var sweep = shape switch
        {
            "partial" => KillSwitchSweepResult.From(2, 1, [new KillSwitchSweepFailure("ord-2", "AAPL", "broker refused")]),
            "uncertified" => KillSwitchSweepResult.From(1, 1, []) with { BrokerListingUncertified = true },
            "conflicting-evidence" => KillSwitchSweepResult.Empty with { BrokerVerified = true, LocalBookOnly = true },
            "inconsistent-count" => KillSwitchSweepResult.Empty with { BrokerVerified = true, Requested = 1 },
            _ => KillSwitchSweepResult.Empty
        };
        var (app, _) = await CreateBreakerAppAsync(tempRoot, sweep: sweep);
        await using var __ = app;
        var client = app.GetTestClient();
        await client.PostAsync("/api/execution/controls/circuit-breaker", JsonContent(new { isOpen = true, reason = "halt" }));
        var controls = app.Services.GetRequiredService<ExecutionOperatorControlService>();

        var refused = await client.PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason = "resume" }));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("without establishing an empty broker book");
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();

        using var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        var reviewedHalt = problem.RootElement.GetProperty("reviewedHalt").GetString();
        var acknowledged = await client.PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason = "verified at the broker", acknowledgeUnresolvedSweep = true, reviewedHalt }));

        acknowledged.StatusCode.Should().Be(HttpStatusCode.OK);
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeFalse();
        var retained = await app.Services.GetRequiredService<ExecutionAuditTrailService>().GetAllAsync();
        retained.Should().ContainSingle(entry =>
            entry.Action == "CircuitBreakerClosedOverUnresolvedSweep" && entry.Actor == "ops-user" && entry.Reason == "verified at the broker");
    }

    [Fact]
    public async Task CircuitBreakerOpen_BrokenLocalOrderListingCannotPreventTheSweep()
    {
        var (app, oms) = await CreateBreakerAppAsync(CreateTempRoot(),
            sweep: KillSwitchSweepResult.From(2, 2, []) with { BrokerVerified = true });
        await using var __ = app;
        oms.GetOpenOrders().Returns(_ => throw new InvalidOperationException("Local order listing failed"));
        using var client = app.GetTestClient();
        var response = await client.PostAsync("/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = true, reason = "halt" }));
        response.EnsureSuccessStatusCode();
        await oms.Received(1).CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("sweep").GetProperty("cancelled").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task CircuitBreakerReset_NullSweepAndLateSuccessFromEarlierHaltCannotClearNewHalt()
    {
        var (app, oms) = await CreateBreakerAppAsync(CreateTempRoot());
        await using var __ = app;
        var client = app.GetTestClient();
        const string url = "/api/execution/controls/circuit-breaker";
        var controls = app.Services.GetRequiredService<ExecutionOperatorControlService>();
        var trail = app.Services.GetRequiredService<ExecutionAuditTrailService>();
        oms.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<KillSwitchSweepResult>(null!));
        (await client.PostAsync(url, JsonContent(new { isOpen = true, reason = "first" }))).EnsureSuccessStatusCode();
        var earlier = controls.GetSnapshot().CircuitBreaker;
        var first = await client.PostAsync(url, JsonContent(new { isOpen = false, reason = "resume" }));
        first.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var problem = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var reviewedHalt = problem.RootElement.GetProperty("reviewedHalt").GetString();

        (await client.PostAsync(url, JsonContent(new { isOpen = true, reason = "second" }))).EnsureSuccessStatusCode();
        await trail.RecordAsync("controls", ExecutionAuditTrailService.CircuitBreakerSweepAction, "Completed",
            metadata: ExecutionAuditTrailService.CircuitBreakerSweepMetadata(false, earlier.ChangedAt));

        var reset = await client.PostAsync(url, JsonContent(new { isOpen = false, reason = "resume" }));
        reset.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var stale = await client.PostAsync(url, JsonContent(new
        {
            isOpen = false,
            reason = "verified first",
            acknowledgeUnresolvedSweep = true,
            reviewedHalt
        }));
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task CircuitBreakerReset_WhileADemandedHaltWasNeverSaved_KeepsTheMarkerUnlessAcknowledged()
    {
        var tempRoot = CreateTempRoot();
        var (app, _) = await CreateBreakerAppAsync(tempRoot);
        await using var __ = app;
        // The risk engine's trip could not be saved: the breaker reads closed, the marker is on disk.
        var controls = app.Services.GetRequiredService<ExecutionOperatorControlService>();
        (await controls.TryRecordPendingCircuitBreakerTripAsync("critical rule tripped")).Should().BeTrue();
        var marker = Path.Combine(tempRoot, "controls", "pending-circuit-breaker-trip.txt");

        var refused = await app.GetTestClient().PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason = "resume" }));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("pending-trip marker");
        File.Exists(marker).Should().BeTrue("a reset must not silently delete a halt a restart would restore");
    }

    [Fact]
    public async Task CircuitBreakerReset_OverASweepRecordThatPredatesTheActionFlag_NeedsAnExplicitAcknowledgement()
    {
        var tempRoot = CreateTempRoot();
        var (app, _) = await CreateBreakerAppAsync(tempRoot);
        await using var __ = app;
        var controls = app.Services.GetRequiredService<ExecutionOperatorControlService>();
        await controls.SetCircuitBreakerAsync(true, "halt", "ops-user");
        // A sweep outcome written by an earlier version: Completed, with no requiresOperatorAction flag.
        await app.Services.GetRequiredService<ExecutionAuditTrailService>().RecordAsync(
            "controls", "CircuitBreakerCancelAll", "Completed", actor: "ops-user", message: "legacy sweep");

        var refused = await app.GetTestClient().PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason = "resume" }));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task CircuitBreakerReset_WhenNoSweepWasRecordedForTheHalt_NeedsAnExplicitAcknowledgement()
    {
        var tempRoot = CreateTempRoot();
        var (app, _) = await CreateBreakerAppAsync(tempRoot);
        await using var __ = app;
        // Opened without the endpoint (a restart into a pending trip, for example): nothing swept.
        var controls = app.Services.GetRequiredService<ExecutionOperatorControlService>();
        await controls.SetCircuitBreakerAsync(true, "restarted halted", "system");

        var refused = await app.GetTestClient().PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = false, reason = "resume" }));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("No kill-switch sweep outcome was recorded");
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Theory]
    [InlineData("uncertified", false)]
    [InlineData("uncertified", true)]
    [InlineData("certified", false)]
    [InlineData("certified", true)]
    [InlineData("paper", false)]
    public async Task CircuitBreaker_UncertifiedBrokerListing_RequiresManualVerification(string book, bool hasKnownOrder)
    {
        var tempRoot = CreateTempRoot();
        // The OMS-level derivation of these flags from the gateway is covered by
        // KillSwitchBrokerTruthTests in the execution assembly. Here the endpoint must carry them
        // into the response and the audit trail without reading the uncertified case as emptied.
        var known = hasKnownOrder ? 1 : 0;
        var sweepResult = KillSwitchSweepResult.From(known, known, []) with
        {
            BrokerVerified = book == "certified",
            LocalBookOnly = book == "paper",
            BrokerListingUncertified = book == "uncertified"
        };
        var oms = Substitute.For<IOrderManager>();
        oms.GetOpenOrders().Returns(Array.Empty<OrderState>());
        oms.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>()).Returns(sweepResult);

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton(oms);
        });
        var client = app.GetTestClient();

        var response = await client.PostAsync(
            "/api/execution/controls/circuit-breaker",
            JsonContent(new { isOpen = true, reason = "manual halt" }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var sweep = body.RootElement.GetProperty("sweep");
        var uncertified = book == "uncertified";

        // Known cancellations and broker convergence are separate facts: the former succeeds
        // either way, the latter is proven only by a certified listing or a local paper book.
        sweep.GetProperty("outcome").GetInt32().Should().Be((int)KillSwitchSweepOutcome.Completed);
        sweep.GetProperty("cancelled").GetInt32().Should().Be(hasKnownOrder ? 1 : 0);
        sweep.GetProperty("brokerVerified").GetBoolean().Should().Be(book == "certified");
        sweep.GetProperty("localBookOnly").GetBoolean().Should().Be(book == "paper");
        sweep.GetProperty("brokerListingUncertified").GetBoolean().Should().Be(uncertified);
        sweep.GetProperty("requiresOperatorAction").GetBoolean().Should().Be(uncertified);

        // The public audit projection redacts sweep prose; read the retained entry itself.
        var retained = await app.Services.GetRequiredService<ExecutionAuditTrailService>().GetRecentAsync(10);
        var audit = retained.Single(entry => entry.Action == "CircuitBreakerCancelAll");
        audit.Outcome.Should().Be(nameof(KillSwitchSweepOutcome.Completed));
        if (uncertified)
            audit.Message.Should().ContainEquivalentOf("verify", "the audit must not read as an emptied broker book");
        else
            audit.Message.Should().NotContainEquivalentOf("verify");
    }

    [Fact]
    public async Task CancelAll_SweepsUnderKillSwitchAuthorityCorrelatedToTheAction()
    {
        OrderCancelAllCommand? command = null;
        var oms = Substitute.For<IOrderManager>();
        oms.GetOpenOrders().Returns(Array.Empty<OrderState>());
        oms.CancelAllAsync(Arg.Do<OrderCancelAllCommand>(received => command = received), Arg.Any<CancellationToken>())
            .Returns(KillSwitchSweepResult.Empty);
        await using var app = await CreateAppAsync(services => services.AddSingleton(oms),
            UserPermission.ViewTrades | UserPermission.ManageOrders | UserPermission.AdminMaintenance);

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/cancel-all", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        command.Should().NotBeNull("the operator's sweep carries kill-switch authority into the OMS");
        command!.Authority.Origin.Should().Be(OrderCommandOrigin.KillSwitch);
        command.Authority.Actor.Should().NotBeNullOrWhiteSpace();
        command.Authority.CorrelationId.Should().Be(body.RootElement.GetProperty("actionId").GetString(),
            "the sweep's records correlate to the action the operator was shown");
    }

    [Fact]
    public async Task ControlsEndpoints_UpdatePositionLimitsAndExposeAuditTrail()
    {
        var tempRoot = CreateTempRoot();

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
        });

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");

        var defaultResponse = await client.PostAsync(
            "/api/execution/controls/position-limits/default",
            JsonContent(new { maxPositionSize = 75m, reason = "desk risk cap" }));
        defaultResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var symbolResponse = await client.PostAsync(
            "/api/execution/controls/position-limits/aapl",
            JsonContent(new { maxPositionSize = 10m, reason = "event risk cap" }));
        symbolResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var controlsResponse = await client.GetAsync("/api/execution/controls");
        controlsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var controls = JsonSerializer.Deserialize<ExecutionControlSnapshot>(
            await controlsResponse.Content.ReadAsStringAsync(),
            JsonOptions());

        controls.Should().NotBeNull();
        controls!.DefaultMaxPositionSize.Should().Be(75m);
        controls.SymbolPositionLimits.Should().ContainKey("AAPL").WhoseValue.Should().Be(10m);

        var auditResponse = await client.GetAsync("/api/execution/audit?take=10");
        auditResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var auditEntries = JsonSerializer.Deserialize<ExecutionAuditEntry[]>(
            await auditResponse.Content.ReadAsStringAsync(),
            JsonOptions());

        auditEntries.Should().NotBeNull();
        auditEntries!.Should().Contain(entry =>
            entry.Action == "DefaultPositionLimitUpdated" &&
            entry.Actor == "ops-user" &&
            entry.Metadata != null &&
            entry.Metadata["limit"] == "75");
        auditEntries.Should().Contain(entry =>
            entry.Action == "SymbolPositionLimitUpdated" &&
            entry.Actor == "ops-user" &&
            entry.Symbol == "AAPL" &&
            entry.Metadata != null &&
            entry.Metadata["limit"] == "10");
    }

    [Fact]
    public async Task AuditSearchEndpoint_ReturnsSharedCrossObjectTimeline()
    {
        var tempRoot = CreateTempRoot();

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<AuditTrailExplorerService>();
        });

        await app.Services.GetRequiredService<ExecutionAuditTrailService>().RecordAsync(new ExecutionAuditEntry(
            AuditId: "audit-promotion-approved",
            Category: "Promotion",
            Action: "LivePromotionApproved",
            Outcome: "Approved",
            OccurredAt: DateTimeOffset.Parse("2026-05-28T18:00:00Z"),
            Actor: "approver",
            RunId: "run-live",
            CorrelationId: "corr-promotion",
            Message: "Approved for live route"));
        await app.Services.GetRequiredService<ExecutionAuditTrailService>().RecordAsync(new ExecutionAuditEntry(
            AuditId: "audit-order-submitted",
            Category: "Order",
            Action: "OrderSubmitted",
            Outcome: "Accepted",
            OccurredAt: DateTimeOffset.Parse("2026-05-28T18:05:00Z"),
            Actor: "trader",
            OrderId: "order-live-1",
            RunId: "run-live",
            Symbol: "AAPL",
            CorrelationId: "corr-order",
            Metadata: new Dictionary<string, string> { ["gateway"] = "alpaca" }));

        var response = await app.GetTestClient().GetAsync("/api/execution/audit/search?searchText=alpaca&runId=run-live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = JsonSerializer.Deserialize<AuditTrailExplorerResultDto>(
            await response.Content.ReadAsStringAsync(),
            JsonOptions());

        result.Should().NotBeNull();
        result!.TotalMatched.Should().Be(1);
        result.Entries.Should().ContainSingle(entry =>
            entry.AuditId == "audit-order-submitted" &&
            entry.ObjectKind == "Order" &&
            entry.ObjectId == "order-live-1" &&
            entry.RelatedObjectIds!.Contains("run-live") &&
            entry.ActionLedgerSource == "ExecutionAuditTrail" &&
            entry.ActionLedgerSequence == 2 &&
            entry.CurrentActionHash != null &&
            entry.CurrentActionHash.Length == 64 &&
            entry.ActionLedgerStatus == "WalRetained");
    }

    [Fact]
    public async Task ControlsEndpoints_CreateAndClearManualOverride_PreserveAuditMetadata()
    {
        var tempRoot = CreateTempRoot();

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
        });

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");

        var createResponse = await client.PostAsync(
            "/api/execution/controls/manual-overrides",
            JsonContent(new
            {
                kind = ExecutionManualOverrideKinds.AllowLivePromotion,
                reason = "Risk review completed",
                strategyId = "strategy-live",
                runId = "run-123",
                correlationId = "corr-override-create"
            }));

        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var createdOverride = JsonSerializer.Deserialize<ExecutionManualOverride>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOptions());
        createdOverride.Should().NotBeNull();

        var clearResponse = await client.PostAsync(
            $"/api/execution/controls/manual-overrides/{createdOverride!.OverrideId}/clear",
            JsonContent(new
            {
                reason = "Approval window closed",
                correlationId = "corr-override-clear"
            }));

        clearResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var controlsResponse = await client.GetAsync("/api/execution/controls");
        controlsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var controls = JsonSerializer.Deserialize<ExecutionControlSnapshot>(
            await controlsResponse.Content.ReadAsStringAsync(),
            JsonOptions());
        controls.Should().NotBeNull();
        controls!.ManualOverrides.Should().BeEmpty();
        var auditResponse = await client.GetAsync("/api/execution/audit?take=10");
        auditResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var auditEntries = JsonSerializer.Deserialize<ExecutionAuditEntry[]>(
            await auditResponse.Content.ReadAsStringAsync(),
            JsonOptions());

        auditEntries.Should().NotBeNull();
        auditEntries!.Should().Contain(entry =>
            entry.Action == "ManualOverrideCreated" &&
            entry.Actor == "ops-user" &&
            entry.RunId == "run-123" &&
            entry.CorrelationId == "corr-override-create");
        auditEntries.Should().Contain(entry =>
            entry.Action == "ManualOverrideCleared" &&
            entry.Actor == "ops-user" &&
            entry.RunId == "run-123" &&
            entry.CorrelationId == "corr-override-clear");
    }

    [Fact]
    public async Task ControlsEndpoints_ManualOverrideMutations_ForbidReadOnlyPermissions()
    {
        var tempRoot = CreateTempRoot();

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
        }, RolePermissions.For(UserRole.ReadOnly));

        var client = app.GetTestClient();
        var createResponse = await client.PostAsync(
            "/api/execution/controls/manual-overrides",
            JsonContent(new
            {
                kind = ExecutionManualOverrideKinds.AllowLivePromotion,
                reason = "Risk review completed",
                strategyId = "strategy-live",
                runId = "run-123"
            }));

        createResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AlpacaExecutionPath_SubmitsOrderThroughStableExecutionSeam()
    {
        const string clientOrderId = "client-order-1";
        var tempRoot = CreateTempRoot();
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildAccountResponse() },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildOrderResponse(clientOrderId) },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildAccountResponse() }
        });

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(new SequentialStubHandler(responses)));
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton<IPortfolioState, EmptyPortfolioState>();
            services.AddSingleton<ILiveOrderReadinessGate>(_ => new ApprovedLiveOrderReadinessGate(ApprovedLiveRunId));
            services.AddSingleton(LiveRuns.Source);
            services.AddSingleton<IOrderAccountPermissionSource>(LiveRuns);
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(sp => new AlpacaBrokerageGateway(
                sp.GetRequiredService<IHttpClientFactory>(),
                new Meridian.Core.Config.AlpacaOptions(KeyId: "test-key", SecretKey: "test-secret"),
                NullLogger<AlpacaBrokerageGateway>.Instance));
            services.AddBrokerageGateway("alpaca", sp => sp.GetRequiredService<AlpacaBrokerageGateway>());
            services.AddSingleton(new FileBrokerageOrderRecoveryStore(Path.Combine(tempRoot, "broker-orders.json"), "alpaca"));
            services.AddBrokerageExecution(config => ConfigureReadyBrokerage(config, "alpaca"));
        });

        await app.Services.GetRequiredService<AlpacaBrokerageGateway>().ConnectAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");

        // Live authority comes from a promoted strategy run, which only server-side callers may
        // stamp (clients are refused "runId" metadata), so submit the way LiveStrategyRunSession does.
        var submitResult = await SubmitAsPromotedLiveRunAsync(app, clientOrderId);

        submitResult.Success.Should().BeTrue("the broker accepted the order; error: {0}", submitResult.ErrorMessage);
        submitResult.OrderId.Should().Be(clientOrderId);

        var healthResponse = await client.GetAsync("/api/execution/health");
        healthResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var healthJson = JsonDocument.Parse(await healthResponse.Content.ReadAsStringAsync());
        healthJson.RootElement.GetProperty("brokerName").GetString().Should().Be("Alpaca Markets");
        healthJson.RootElement.GetProperty("selectedGatewayId").GetString().Should().Be("alpaca");

        var auditResponse = await client.GetAsync("/api/execution/audit?take=10");
        auditResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var auditEntries = JsonSerializer.Deserialize<ExecutionAuditEntry[]>(
            await auditResponse.Content.ReadAsStringAsync(),
            JsonOptions());

        auditEntries.Should().NotBeNull();
        auditEntries!.Should().Contain(entry =>
            entry.Action == "OrderSubmitted" &&
            entry.BrokerName == "alpaca" &&
            entry.Symbol == "AAPL");
    }

    [Fact]
    public async Task RobinhoodExecutionPath_SubmitsOrderThroughStableExecutionSeam()
    {
        var tempRoot = CreateTempRoot();
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildRobinhoodAccountListResponse() },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildRobinhoodInstrumentListResponse() },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildRobinhoodAccountListResponse() },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildRobinhoodOrderResponse() },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildRobinhoodAccountListResponse() }
        });

        await using var app = await CreateAppAsync(services =>
        {
            services.AddLogging();
            services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(new SequentialStubHandler(responses)));
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton<IPortfolioState, EmptyPortfolioState>();
            services.AddSingleton<ILiveOrderReadinessGate>(_ => new ApprovedLiveOrderReadinessGate(ApprovedLiveRunId));
            services.AddSingleton(LiveRuns.Source);
            services.AddSingleton<IOrderAccountPermissionSource>(LiveRuns);
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(sp => new RobinhoodBrokerageGateway(
                sp.GetRequiredService<IHttpClientFactory>(),
                NullLogger<RobinhoodBrokerageGateway>.Instance,
                accessToken: "test-token"));
            services.AddHostedBrokerageGateways();
            services.AddSingleton(new FileBrokerageOrderRecoveryStore(Path.Combine(tempRoot, "broker-orders.json"), "robinhood"));
            services.AddBrokerageExecution(config => ConfigureReadyBrokerage(config, "robinhood"));
        });

        await app.Services.GetRequiredService<RobinhoodBrokerageGateway>().ConnectAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");

        var submitResult = await SubmitAsPromotedLiveRunAsync(app, clientOrderId: null);

        submitResult.Success.Should().BeTrue("the broker accepted the order; error: {0}", submitResult.ErrorMessage);

        var healthResponse = await client.GetAsync("/api/execution/health");
        healthResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var healthJson = JsonDocument.Parse(await healthResponse.Content.ReadAsStringAsync());
        healthJson.RootElement.GetProperty("brokerName").GetString().Should().Be("Robinhood (unofficial)");
        healthJson.RootElement.GetProperty("selectedGatewayId").GetString().Should().Be("robinhood");

        var auditResponse = await client.GetAsync("/api/execution/audit?take=10");
        auditResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var auditEntries = JsonSerializer.Deserialize<ExecutionAuditEntry[]>(
            await auditResponse.Content.ReadAsStringAsync(),
            JsonOptions());

        auditEntries.Should().NotBeNull();
        auditEntries!.Should().Contain(entry =>
            entry.Action == "OrderSubmitted" &&
            entry.BrokerName == "robinhood" &&
            entry.Symbol == "AAPL");
    }

    [Fact]
    public async Task SubmitOrder_WithoutManageOrdersPermission_ReturnsForbidden()
    {
        var tempRoot = CreateTempRoot();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton<IPortfolioState, EmptyPortfolioState>();
            services.AddSingleton<IExecutionGateway, PaperTradingGateway>();
            services.AddSingleton<IOrderManager>(sp => new OrderManagementSystem(
                sp.GetRequiredService<IExecutionGateway>(),
                NullLogger<OrderManagementSystem>.Instance));
        }, permissions: UserPermission.ExecuteTrades);

        var client = app.GetTestClient();
        var response = await client.PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            symbol = "AAPL",
            side = 0,
            type = 0,
            timeInForce = 0,
            quantity = 1
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("runId")]
    [InlineData("RUNID")]
    [InlineData("run_id")]
    [InlineData("sessionId")]
    [InlineData("session_id")]
    [InlineData("orderOrigin")]
    public async Task SubmitOrder_ClientSuppliesRunOrSessionAuthorityMetadata_ReturnsForbiddenBeforeOms(string key)
    {
        // A manual ticket carrying the promoted run's id used to pass the live readiness gate,
        // which approves when the order's runId equals the promotion's target run. Run and session
        // identity is server-owned: the ticket is refused before the OMS sees it.
        var oms = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(oms));

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            symbol = "AAPL",
            side = 0,
            type = 0,
            quantity = 1,
            strategyId = "strategy-live",
            metadata = new Dictionary<string, string> { [key] = ApprovedLiveRunId }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var result = JsonSerializer.Deserialize<OrderResult>(await response.Content.ReadAsStringAsync(), JsonOptions());
        result.Should().NotBeNull();
        result!.Success.Should().BeFalse();
        await oms.DidNotReceive().PlaceOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PreviewOrder_ClientSuppliesRunIdMetadata_ReturnsForbiddenBeforePreview()
    {
        // Preview requires an accessible execution account before it reads metadata, so the
        // request names one; the refusal must then come from the server-owned run key.
        var preview = Substitute.For<IOrderPreviewService>();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(preview);
        });

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/preview", JsonContent(new
        {
            fundAccountId = LiveFundAccountId,
            symbol = "AAPL",
            side = 0,
            type = 0,
            quantity = 1,
            metadata = new Dictionary<string, string> { ["runId"] = ApprovedLiveRunId }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await preview.DidNotReceive().PreviewAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitOrder_RequiresFundAccountBeforeCallingOms()
    {
        var oms = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(oms));

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/submit",
            JsonContent(new { clientOrderId = "missing-account", symbol = "AAPL", side = 0, type = 0, quantity = 1 }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await oms.DidNotReceive().SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());
        await oms.DidNotReceive().PlaceOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitOrder_BrowserShapedTicket_ReachesOmsWithServerStampedIdentityOnly()
    {
        // The browser ticket (OrderSubmitRequest) sends no metadata; closing the run-authority path
        // must not change its route to the OMS.
        OrderRequest? forwarded = null;
        var oms = Substitute.For<IOrderManager>();
        oms.SubmitAsync(Arg.Do<OrderSubmitCommand>((OrderSubmitCommand command) => forwarded = command.Order), Arg.Any<CancellationToken>())
            .Returns(new OrderResult { Success = true, OrderId = "browser-ticket-1" });
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(oms);
        });

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            clientOrderId = "browser-ticket-1",
            symbol = "AAPL",
            side = 0,
            type = 1,
            quantity = 1,
            limitPrice = 190.25m,
            fundAccountId = LiveFundAccountId
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        forwarded.Should().NotBeNull();
        forwarded!.Metadata.Should().ContainKey("actor");
        forwarded.Metadata.Should().NotContainKeys("runId", "sessionId");
    }

    [Fact]
    public async Task SubmitOrder_WithVerifiedAccount_SubmitsUnderOperatorTicketAuthority()
    {
        // The account check verifies the operator for the named account; that verification is
        // the grant the typed authority carries into the OMS.
        OrderSubmitCommand? submitted = null;
        var oms = Substitute.For<IOrderManager>();
        oms.SubmitAsync(Arg.Do<OrderSubmitCommand>(command => submitted = command), Arg.Any<CancellationToken>())
            .Returns(new OrderResult { Success = true, OrderId = "ticket-1" });
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(oms);
        });
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");

        var response = await client.PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            clientOrderId = "ticket-1",
            symbol = "AAPL",
            side = 0,
            type = 1,
            quantity = 1,
            limitPrice = 190.25m,
            fundAccountId = LiveFundAccountId
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        submitted.Should().NotBeNull();
        submitted!.Authority.Origin.Should().Be(OrderCommandOrigin.OperatorTicket);
        submitted.Authority.AccountGrant!.FundAccountId.Should().Be(LiveFundAccountId);
        submitted.Authority.AccountGrant.Source.Should().Be(ExecutionAccountGrantSources.HttpPrincipal);
        submitted.Authority.RunId.Should().BeNull("a manual ticket never carries strategy-run authority");
        await oms.DidNotReceive().PlaceOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitPaperOrder_ExplicitSessionMustBelongToTheAuthorizedAccount(bool sameAccount)
    {
        var root = Path.Combine(Path.GetTempPath(), $"scoped-paper-ticket-{Guid.NewGuid():N}");
        try
        {
            var store = new JsonlFilePaperSessionStore(root, NullLogger<JsonlFilePaperSessionStore>.Instance);
            await using var persistence = new PaperSessionPersistenceService(
                NullLogger<PaperSessionPersistenceService>.Instance, store,
                resolveAccountCurrency: static (_, _) => Task.FromResult<string?>("USD"));
            var retained = await persistence.CreateSessionAsync(new("scoped", null)
            {
                FinancialAccountId = (sameAccount ? LiveFundAccountId : Guid.NewGuid()).ToString("D")
            });
            OrderSubmitCommand? submitted = null;
            var oms = Substitute.For<IOrderManager>();
            oms.SubmitAsync(Arg.Do<OrderSubmitCommand>(command => submitted = command), Arg.Any<CancellationToken>())
                .Returns(new OrderResult { Success = true, OrderId = "paper-ticket" });
            var gateway = Substitute.For<IExecutionGateway>();
            gateway.GatewayId.Returns("paper");
            await using var app = await CreateAppAsync(services =>
            {
                RegisterFundAccountScope(services, LiveFundAccountId);
                services.AddSingleton(oms);
                services.AddSingleton(gateway);
                services.AddSingleton(persistence);
            });

            var client = app.GetTestClient();
            client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");
            var response = await client.PostAsync($"/api/execution/orders/submit?paperSessionId={Uri.EscapeDataString(retained.SessionId)}",
                JsonContent(new { symbol = "AAPL", side = 0, type = 0, quantity = 1, fundAccountId = LiveFundAccountId }));

            response.StatusCode.Should().Be(sameAccount ? HttpStatusCode.Created : HttpStatusCode.Forbidden);
            if (sameAccount)
                submitted!.Authority.SessionId.Should().Be(retained.SessionId);
            else
                submitted.Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SubmitOrder_ClientCorrelationId_IsKeptAsClientTraceButNeverNamesTheOrder()
    {
        // A client-chosen correlation id would flow into the authority, journal, audit and any
        // escalation; one shaped like a governed release's would make the order's records look
        // like a release. The server mints the order's correlation and keeps the client's value
        // under its own key.
        OrderSubmitCommand? submitted = null;
        var oms = Substitute.For<IOrderManager>();
        oms.SubmitAsync(Arg.Do<OrderSubmitCommand>(command => submitted = command), Arg.Any<CancellationToken>())
            .Returns(new OrderResult { Success = true, OrderId = "ticket-corr" });
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(oms);
        });
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "ops");

        var response = await client.PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            clientOrderId = "ticket-corr",
            symbol = "AAPL",
            side = 0,
            type = 1,
            quantity = 1,
            limitPrice = 190.25m,
            fundAccountId = LiveFundAccountId,
            metadata = new Dictionary<string, string> { ["correlationId"] = "risk-escalation-forged" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        submitted.Should().NotBeNull();
        submitted!.Authority.CorrelationId.Should().NotBe("risk-escalation-forged");
        submitted.Order.Metadata!["correlationId"].Should().Be(submitted.Authority.CorrelationId);
        submitted.Order.Metadata["clientCorrelationId"].Should().Be("risk-escalation-forged");
    }

    [Fact]
    public async Task SubmitOrder_WithRestrictedBrokerRoutingMetadataAlias_ReturnsForbidden()
    {
        var tempRoot = CreateTempRoot();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton<IPortfolioState, EmptyPortfolioState>();
            services.AddSingleton<IExecutionGateway, PaperTradingGateway>();
            services.AddSingleton<IOrderManager>(sp => new OrderManagementSystem(
                sp.GetRequiredService<IExecutionGateway>(),
                NullLogger<OrderManagementSystem>.Instance));
        });

        var client = app.GetTestClient();
        var response = await client.PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            symbol = "AAPL",
            side = 0,
            type = 0,
            timeInForce = 0,
            quantity = 1,
            metadata = new Dictionary<string, string>
            {
                ["brokerAccountId"] = "acct-123"
            }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var result = JsonSerializer.Deserialize<OrderResult>(
            await response.Content.ReadAsStringAsync(),
            JsonOptions());
        result.Should().NotBeNull();
        result!.Success.Should().BeFalse();
    }

    [Fact]
    public async Task SubmitOrder_WithFixedIncomeRoutingMetadata_IsRejected()
    {
        var tempRoot = CreateTempRoot();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton<IPortfolioState, EmptyPortfolioState>();
            services.AddSingleton<IExecutionGateway, PaperTradingGateway>();
            services.AddSingleton<IOrderManager>(sp => new OrderManagementSystem(
                sp.GetRequiredService<IExecutionGateway>(),
                NullLogger<OrderManagementSystem>.Instance));
        });

        var client = app.GetTestClient();
        var response = await client.PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            symbol = "AAPL",
            side = 0,
            type = 0,
            timeInForce = 0,
            quantity = 1,
            metadata = new Dictionary<string, string>
            {
                ["asset_class"] = "treasury",
                ["broker_account_id"] = "acct-123"
            }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var result = JsonSerializer.Deserialize<OrderResult>(
            await response.Content.ReadAsStringAsync(),
            JsonOptions());
        result.Should().NotBeNull();
        result!.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, HttpStatusCode.BadRequest)]
    [InlineData(true, HttpStatusCode.BadGateway)]
    public async Task SubmitOrder_DistinguishesDefinitiveRefusalsFromReconciliation(bool requiresReconciliation, HttpStatusCode expectedStatus)
    {
        const string orderId = "client-order-1";
        var oms = Substitute.For<IOrderManager>();
        oms.SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>()).Returns(new OrderResult
        {
            Success = false,
            OrderId = orderId,
            RequiresOrderReconciliation = requiresReconciliation
        });
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(oms);
        });

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            clientOrderId = orderId,
            symbol = "AAPL",
            side = 0,
            type = 0,
            quantity = 1,
            fundAccountId = LiveFundAccountId
        }));

        response.StatusCode.Should().Be(expectedStatus);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("orderId").GetString().Should().Be(orderId);
        body.RootElement.TryGetProperty("requiresOrderReconciliation", out var flag).Should().Be(requiresReconciliation);
        if (requiresReconciliation)
            flag.GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task SubmitOrder_WhenOrderManagerThrows_ReturnsUnconfirmedOutcome()
    {
        var oms = Substitute.For<IOrderManager>();
        oms.SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<OrderResult>(new ArgumentException("Could not retain the acknowledgement.")));
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton(oms);
        });

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            symbol = "AAPL",
            side = 0,
            type = 0,
            quantity = 1,
            fundAccountId = LiveFundAccountId
        }));

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task SubmitOrder_WhenOrderManagerHasStopped_ReturnsDefinitiveUnavailability()
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, LiveFundAccountId);
            services.AddSingleton<IExecutionGateway, PaperTradingGateway>();
            services.AddSingleton<IOrderManager>(sp => new OrderManagementSystem(
                sp.GetRequiredService<IExecutionGateway>(), NullLogger<OrderManagementSystem>.Instance));
        });
        await ((IOrderManagementLifecycle)app.Services.GetRequiredService<IOrderManager>()).StopAsync();

        var response = await app.GetTestClient().PostAsync("/api/execution/orders/submit", JsonContent(new
        {
            symbol = "AAPL",
            side = 0,
            type = 0,
            quantity = 1,
            fundAccountId = LiveFundAccountId
        }));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("type").GetString().Should().Be("https://meridian.io/errors/execution-pre-dispatch-unavailable");
    }

    private static async Task<WebApplication> CreateAppAsync(
        Action<IServiceCollection> configureServices,
        UserPermission permissions = UserPermission.ViewTrades | UserPermission.ExecuteTrades | UserPermission.ManageOrders,
        bool abortAfterRequestBody = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        configureServices(builder.Services);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "ops-user";
            if (abortAfterRequestBody)
            {
                // The client goes away the moment the request body has been read: the handler
                // then runs with RequestAborted already signalled, as when a browser tab closes or
                // a proxy times out mid-request.
                var aborted = new CancellationTokenSource();
                context.RequestAborted = aborted.Token;
                context.Request.Body = new AbortAtEndOfBodyStream(context.Request.Body, aborted);
            }
            await next(context);
        });
        app.MapExecutionEndpoints(JsonOptions());
        await app.StartAsync();
        if (app.Services.GetService<IOrderManager>() is IOrderManagementLifecycle lifecycle)
        {
            await lifecycle.StartAsync();
        }
        return app;
    }

    /// <summary>
    /// Submits a live order the way LiveStrategyRunSession does: server-side, under typed
    /// strategy-run authority for the promoted run. Clients cannot supply run authority through
    /// the REST ticket, and live routing refuses untyped orders.
    /// </summary>
    private static Task<OrderResult> SubmitAsPromotedLiveRunAsync(WebApplication app, string? clientOrderId) =>
        app.Services.GetRequiredService<IOrderManager>().SubmitLiveRunAsync(new OrderRequest
        {
            ClientOrderId = clientOrderId,
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            TimeInForce = TimeInForce.Day,
            Quantity = 1,
            StrategyId = "strategy-live",
            FundAccountId = LiveFundAccountId,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["runId"] = ApprovedLiveRunId
            }
        }, LiveRuns);

    private static readonly LiveRunOrderAuthority LiveRuns = new(LiveFundAccountId);

    private static void ConfigureReadyBrokerage(BrokerageConfiguration config, string gatewayId)
    {
        config.Gateway = gatewayId;
        config.LiveExecutionEnabled = true;
        config.MaxPositionSize = 100m;
        config.ReadOnlyPhaseEnabled = true;
        config.PaperTradingPhaseEnabled = true;
        config.ProductionRoutingPhaseEnabled = true;
        config.ReadOnlyVerificationPassed = true;
        config.PaperLifecycleTestsPassed = true;
        config.ReplayEvidencePassed = true;
        config.BrokerFlows[gatewayId] = new BrokerFlowFlags
        {
            ReadOnlyDataEnabled = true,
            PaperOrderFlowEnabled = true,
            ProductionOrderRoutingEnabled = true
        };
        config.ValidationGates = new BrokerValidationGateOptions
        {
            RequireValidationArtifactsForOrderPlacement = false
        };
    }

    private static void RegisterFundAccountScope(IServiceCollection services, Guid fundAccountId)
    {
        services.AddSingleton<IAccountQueryService>(new StubAccountQueryService(fundAccountId));
        services.AddSingleton<IScopedAuthorizationService>(
            new StubScopedAuthorizationService(fundAccountId));
    }

    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static StringContent BuildAccountResponse() =>
        JsonContent(new
        {
            account_number = "ACC-123",
            equity = "100000.00",
            cash = "80000.00",
            buying_power = "160000.00",
            currency = "USD",
            status = "active"
        });

    private static StringContent BuildOrderResponse(string clientOrderId) =>
        JsonContent(new
        {
            id = "alpaca-order-1",
            client_order_id = clientOrderId,
            symbol = "AAPL",
            side = "buy",
            type = "market",
            qty = "1",
            filled_qty = "0",
            status = "accepted",
            created_at = "2026-04-05T14:30:00Z"
        });

    private static StringContent BuildRobinhoodAccountListResponse() =>
        JsonContent(new
        {
            results = new[]
            {
                new
                {
                    url = "https://api.robinhood.com/accounts/ACC-123/",
                    account_number = "ACC-123",
                    equity = "100000.00",
                    cash = "80000.00",
                    buying_power = "160000.00",
                    deactivated = false
                }
            }
        });

    private static StringContent BuildRobinhoodInstrumentListResponse() =>
        JsonContent(new
        {
            results = new[]
            {
                new
                {
                    url = "https://api.robinhood.com/instruments/AAPL/",
                    symbol = "AAPL"
                }
            }
        });

    private static StringContent BuildRobinhoodOrderResponse() =>
        JsonContent(new
        {
            id = "robinhood-order-1",
            ref_id = "client-order-1",
            symbol = "AAPL",
            side = "buy",
            type = "market",
            time_in_force = "gfd",
            quantity = "1",
            state = "confirmed",
            created_at = "2026-04-05T14:30:00Z"
        });

    private sealed class AbortAtEndOfBodyStream(Stream inner, CancellationTokenSource aborted) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Observe(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Observe(await inner.ReadAsync(buffer, CancellationToken.None));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Observe(await inner.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None));

        private int Observe(int read)
        {
            if (read == 0)
                aborted.Cancel();
            return read;
        }
    }

    private static async Task<(WebApplication App, IOrderManager Oms)> CreateBreakerAppAsync(
        string tempRoot,
        KillSwitchSweepResult? sweep = null,
        bool abortAfterRequestBody = false,
        bool blockControlsSnapshot = false)
    {
        var oms = Substitute.For<IOrderManager>();
        oms.GetOpenOrders().Returns(Array.Empty<OrderState>());
        oms.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                // Mirrors OrderManagementSystem: a sweep started on a cancelled token never runs.
                callInfo.ArgAt<CancellationToken>(1).ThrowIfCancellationRequested();
                return sweep ?? KillSwitchSweepResult.Empty;
            });
        var controlsRoot = Path.Combine(tempRoot, "controls");
        if (blockControlsSnapshot)
            Directory.CreateDirectory(Path.Combine(controlsRoot, "controls.json"));

        var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")));
            services.AddSingleton(new ExecutionOperatorControlOptions(controlsRoot));
            services.AddSingleton<ExecutionAuditTrailService>();
            services.AddSingleton<ExecutionOperatorControlService>();
            services.AddSingleton(oms);
        }, abortAfterRequestBody: abortAfterRequestBody);
        return (app, oms);
    }

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false);
    }

    private sealed class SequentialStubHandler(Queue<HttpResponseMessage> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                responses.Count > 0
                    ? responses.Dequeue()
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(new { }) });
        }
    }

    private sealed class EmptyPortfolioState : IPortfolioState
    {
        public decimal Cash => 100_000m;
        public decimal PortfolioValue => 100_000m;
        public decimal UnrealisedPnl => 0m;
        public decimal RealisedPnl => 0m;
        public IReadOnlyDictionary<string, IPosition> Positions { get; } =
            new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ApprovedLiveOrderReadinessGate(string approvedRunId) : ILiveOrderReadinessGate
    {
        public Task<LiveOrderReadinessDecision> EvaluateAsync(
            LiveOrderReadinessRequest request,
            CancellationToken ct = default)
        {
            var decision = string.Equals(request.RunId, approvedRunId, StringComparison.Ordinal)
                ? LiveOrderReadinessDecision.Approved($"audit://live/{request.RunId}")
                : LiveOrderReadinessDecision.Rejected($"Run {request.RunId} is not approved for live order routing.");

            return Task.FromResult(decision);
        }
    }

    private sealed class StubScopedAuthorizationService(Guid allowedAccountId) : IScopedAuthorizationService
    {
        public Task<ScopedAuthorizationDecisionDto> AuthorizeAsync(
            string actor,
            UserPermission requiredPermission,
            AccessScopeKindDto scopeKind,
            Guid? scopeId,
            UserPermission globalPermissions,
            CancellationToken ct = default)
        {
            var allowed = scopeKind == AccessScopeKindDto.Account
                && scopeId == allowedAccountId
                && globalPermissions.HasFlag(requiredPermission);

            return Task.FromResult(new ScopedAuthorizationDecisionDto(
                allowed,
                actor,
                requiredPermission,
                scopeKind,
                scopeId,
                allowed ? "Matched test account scope." : "No matching test account scope."));
        }
    }

    private sealed class StubAccountQueryService(Guid accountId) : IAccountQueryService
    {
        private readonly AccountSummaryDto _account = new(
            accountId,
            AccountTypeDto.Brokerage,
            EntityId: null,
            FundId: null,
            SleeveId: null,
            VehicleId: null,
            AccountCode: "TEST-BROKERAGE",
            DisplayName: "Test Brokerage Account",
            BaseCurrency: "USD",
            Institution: "Test Broker",
            IsActive: true,
            EffectiveFrom: DateTimeOffset.UtcNow,
            EffectiveTo: null,
            PortfolioId: null,
            LedgerReference: null,
            StrategyId: null,
            RunId: null);

        public Task<AccountSummaryDto?> GetAccountAsync(
            Guid requestedAccountId,
            CancellationToken ct = default)
            => Task.FromResult(requestedAccountId == _account.AccountId ? _account : null);

        public Task<IReadOnlyList<AccountSummaryDto>> ListAccountsAsync(
            AccountTypeDto? accountType,
            bool? isActive,
            string? currency,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccountSummaryDto>>([_account]);

        public Task<FundAccountsDto> GetFundAccountsAsync(Guid fundId, CancellationToken ct = default)
            => Task.FromResult(new FundAccountsDto(fundId, [], [], [_account], []));

        public Task<IReadOnlyList<AccountSettlementInstructionView>> ListSettlementInstructionsAsync(
            Guid? accountId = null,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccountSettlementInstructionView>>([]);

        public Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceTimelineAsync(
            Guid accountId,
            DateOnly? fromDate = null,
            DateOnly? toDate = null,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccountBalanceSnapshotDto>>([]);

        public Task<AccountBalanceSnapshotDto?> GetLatestBalanceSnapshotAsync(
            Guid accountId,
            CancellationToken ct = default)
            => Task.FromResult<AccountBalanceSnapshotDto?>(null);

        public Task<IReadOnlyList<AccountOpenBreakView>> ListOpenBreaksAsync(
            Guid? accountId = null,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccountOpenBreakView>>([]);

        public Task<IReadOnlyList<CustodianPositionLineDto>> GetCustodianPositionsAsync(
            Guid accountId,
            DateOnly asOfDate,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CustodianPositionLineDto>>([]);

        public Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesAsync(
            Guid accountId,
            DateOnly? fromDate = null,
            DateOnly? toDate = null,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<BankStatementLineDto>>([]);

        public Task<IReadOnlyList<AccountReconciliationRunDto>> GetReconciliationRunsAsync(
            Guid accountId,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccountReconciliationRunDto>>([]);

        public Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsAsync(
            Guid reconciliationRunId,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccountReconciliationResultDto>>([]);

        public Task<IReadOnlyList<AccountSyncHistoryEntryDto>> GetSyncHistoryAsync(
            Guid accountId,
            string? capability = null,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccountSyncHistoryEntryDto>>([]);

        public Task<AccountSyncHistoryEntryDto?> GetLatestSyncHistoryAsync(
            Guid accountId,
            string? capability = null,
            CancellationToken ct = default)
            => Task.FromResult<AccountSyncHistoryEntryDto?>(null);

        public Task<AccountReadinessSnapshotDto?> GetReadinessAsync(
            Guid accountId,
            CancellationToken ct = default)
            => Task.FromResult<AccountReadinessSnapshotDto?>(null);

        public Task<IReadOnlyList<MarginSnapshotDto>> GetMarginSnapshotsAsync(
            Guid accountId,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MarginSnapshotDto>>([]);

        public Task<MarginSnapshotDto?> GetLatestMarginSnapshotAsync(
            Guid accountId,
            CancellationToken ct = default)
            => Task.FromResult<MarginSnapshotDto?>(null);
    }
}
