using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Platform.Scheduling;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Operations;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;
using LiveCache = Meridian.Execution.Adapters.LiveMarketDataCache;
using PaperOrderGateway = Meridian.Execution.Adapters.OmsGovernedExecutionOrderGateway;

namespace Meridian.Tests.Ui;

/// <summary>Protects a saved equity design's reviewed paper identity and accounting effects through replay.</summary>
public sealed class DesignerPaperRehearsalTests
{
    private const string Tenant = "rehearsal-tenant";
    private const string Company = "rehearsal-company";
    private const string Symbol = "TESTX";
    private static readonly Guid AccountId = Guid.Parse("da6b82e6-2dd9-4733-8e77-a079e25be637");
    private static readonly StrategyRunReadScope ReadScope = new(Tenant, Company);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task ScopedDesigner_ReplaysRealEngineAndRetainsReviewedSimulatedPaperEvidence()
    {
        var root = Directory.CreateTempSubdirectory("meridian-designer-rehearsal-");
        try
        {
            await RehearseAsync(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Unknown, false)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted, null)]
    [InlineData(HistoricalPriceBasis.DividendAdjusted, null)]
    [InlineData(HistoricalPriceBasis.FullyAdjusted, null)]
    public async Task DesignerReplay_RequiresExplicitRawPricesBeforeStartingTheEngine(
        HistoricalPriceBasis priceBasis, bool? legacyAdjusted)
    {
        var root = Directory.CreateTempSubdirectory("meridian-designer-price-basis-");
        try
        {
            var from = new DateOnly(2024, 1, 2);
            await WriteBarsAsync(root.FullName, from, priceBasis, legacyAdjusted);
            var engineInvocations = 0;

            var run = () => RunReplayCaptureAsync(root.FullName, from, from.AddDays(3), () => engineInvocations++);

            await run.Should().ThrowAsync<DesignerBacktestBlockedException>().WithMessage("*unadjusted daily bar*");
            engineInvocations.Should().Be(0, "a legacy false adjustment flag cannot establish raw replay prices");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DesignerReplay_AcceptsCompleteBarsAcrossAnUnscheduledExchangeClosure()
    {
        // The exchange closed on Wednesday 2018-12-05, so these three bars are the complete history.
        DateOnly[] sessions = [new(2018, 12, 4), new(2018, 12, 6), new(2018, 12, 7)];
        var root = Directory.CreateTempSubdirectory("meridian-designer-closure-");
        try
        {
            await WriteBarsAsync(root.FullName, sessions[0], dates: sessions);
            var engineInvocations = 0;

            var run = () => RunReplayCaptureAsync(root.FullName, sessions[0], sessions[^1], () => engineInvocations++);

            (await run.Should().ThrowAsync<DesignerBacktestBlockedException>())
                .WithInnerException<InvalidOperationException>().WithMessage(EngineReached);
            engineInvocations.Should().Be(1, "a day the exchange was closed is not a missing bar");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AuthoredCosts_ReplaceThePresetAndLowerEquity_AndAuthoredLimitsRefuseEntries()
    {
        var root = Directory.CreateTempSubdirectory("meridian-designer-authored-costs-");
        try
        {
            var from = new DateOnly(2024, 1, 2);
            await WriteBarsAsync(root.FullName, from);
            var history = new FileOperationalCaseHistoryStore(root.FullName);
            var repository = new StrategyRunStore(history);
            var designService = new StrategyDesignService();
            var document = designService.GetTemplates().Single(item => item.TemplateId == "equity-price-filter")
                .Document with
            { Universe = [Symbol], Revision = "saved-revision" };
            var evidence = new FileEvidenceArtifactStore(root.FullName, NullLogger<FileEvidenceArtifactStore>.Instance);
            var sourceEvidence = await evidence.WriteManifestAsync(
                new EvidencePacketDto(new EvidenceSubjectDto(document.DocumentId, "strategy", document.Name, "Strategy", null, "Strategy"),
                    DateTimeOffset.UtcNow, [], [],
                    new EvidenceCompletenessDto(100, EvidenceStatusDto.Ready, [], [], [], [], []), [], []),
                new EvidencePacketExportRequest("fixture-author", "Retained synthetic replay input")
                {
                    TenantId = Tenant,
                    Scope = Company
                });
            var reference = EvidenceVaultReference.CanonicalPrefix + sourceEvidence.VaultIdentity!.VaultId;
            var actions = Substitute.For<ISecurityCorporateActionsQueryService>();
            actions.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<CorporateActionDto>>([]));
            var securities = BuildSecurities();
            using var provider = new ServiceCollection().AddLogging()
                .AddSingleton(securities).AddMeridianBacktesting().BuildServiceProvider();
            var artifacts = new StrategyArtifactRegistry(root.FullName);
            var service = new DesignerBacktestService(root.FullName,
                provider.GetRequiredService<Func<BacktestRequest, BacktestEngine>>(), repository, evidence, designService,
                new TradingCalendar(), securities, actions, artifacts, new CostAndFillPresetStore(root.FullName));
            var loop = new StrategyRunEvidenceLoop(["Buy ten shares after price exceeds 100."], [reference], [], [], [], []);
            Task<StrategyRunEntry> Run(StrategyDesignDocument design, string? preset = null) =>
                service.RunAsync(designService.Normalize(design), ReadScope, "fixture-operator", AccountId, from, from.AddDays(3),
                    loop, default, preset);

            var preset = await Run(document);
            var expensive = document with
            {
                CostAssumptions = new CostAndFillSettingsDto("PerShare", 1m, 1m, null, 500m, 0.1m, 0.1m, "NextBar", "Conservative")
            };
            var authored = await Run(expensive);

            preset.RetainedFillCount.Should().BeGreaterThan(0);
            authored.RetainedFillCount.Should().Be(preset.RetainedFillCount, "the same decisions are priced differently");
            authored.Metrics!.Request.SlippageBasisPoints.Should().Be(500m);
            authored.Metrics.Request.CommissionRate.Should().Be(1m);
            authored.Metrics.Metrics.FinalEquity.Should().BeLessThan(preset.Metrics!.Metrics.FinalEquity,
                "500 bps of slippage and a dollar a share cost more than the default preset");
            authored.ParameterSet![DesignerAuthoredInputs.CostSourceParameterKey].Should().Be(DesignerAuthoredInputs.AuthoredCostSource);
            authored.ParameterSet.Should().NotContainKey(CostAndFillPresetParameterKeys.PresetId);
            preset.ParameterSet!.Should().NotContainKey(DesignerAuthoredInputs.CostSourceParameterKey);
            authored.StrategyArtifactId.Should().NotBe(preset.StrategyArtifactId);
            DesignerStrategyVersion.Read(authored).Should().NotBe(DesignerStrategyVersion.Read(preset));
            (await artifacts.GetAsync(authored.StrategyArtifactId!))!.ExecutionRealism.Should().Contain("SlippageBasisPoints=500|");

            var limited = await Run(document with { RiskLimits = new StrategyDesignRiskLimits(MaxPositionNotional: 500m) });
            limited.RetainedFillCount.Should().Be(0, "ten shares above 100 is more than the 500 position limit");
            limited.Metrics!.Metrics.FinalEquity.Should().Be(limited.Metrics.Request.InitialCash);
            (await artifacts.GetAsync(limited.StrategyArtifactId!))!.RiskLimits.Should()
                .ContainKey(DesignerAuthoredInputs.MaxPositionNotionalKey).WhoseValue.Should().Be("500");

            await FluentActions.Awaiting(() => Run(expensive, CostAndFillPresetStore.BuiltInPresetId))
                .Should().ThrowAsync<DesignerBacktestBlockedException>().WithMessage("*authors its own cost assumptions*");
            await FluentActions.Awaiting(() => Run(expensive with { CostAssumptions = expensive.CostAssumptions! with { SlippageBasisPoints = -1m } }))
                .Should().ThrowAsync<DesignerBacktestBlockedException>().WithMessage("*Slippage cannot be negative*");
            await FluentActions.Awaiting(() => Run(expensive with
            {
                CostAssumptions = expensive.CostAssumptions! with
                {
                    CommissionKind = "BrokerSchedule",
                    CommissionScheduleId = "no-such-schedule",
                    CommissionScheduleVersion = "1"
                }
            }))
                .Should().ThrowAsync<DesignerBacktestBlockedException>().WithMessage("*broker fee schedule this host carries*");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private const string EngineReached = "The replay input was accepted and the engine was requested.";

    /// <summary>Runs a replay whose engine only reports that the captured bars were accepted.</summary>
    private static async Task RunReplayCaptureAsync(string root, DateOnly from, DateOnly to, Action engineRequested)
    {
        var history = new FileOperationalCaseHistoryStore(root);
        var designService = new StrategyDesignService();
        var document = designService.GetTemplates().Single(item => item.TemplateId == "equity-price-filter")
            .Document with
        { Universe = [Symbol] };
        var evidence = new FileEvidenceArtifactStore(root, NullLogger<FileEvidenceArtifactStore>.Instance);
        var sourceEvidence = await evidence.WriteManifestAsync(
            new EvidencePacketDto(new EvidenceSubjectDto(document.DocumentId, "strategy", document.Name, "Strategy", null, "Strategy"),
                DateTimeOffset.UtcNow, [], [],
                new EvidenceCompletenessDto(100, EvidenceStatusDto.Ready, [], [], [], [], []), [], []),
            new EvidencePacketExportRequest("fixture-author", "Retained synthetic replay input")
            {
                TenantId = Tenant,
                Scope = Company
            });
        var reference = EvidenceVaultReference.CanonicalPrefix + sourceEvidence.VaultIdentity!.VaultId;
        var actions = Substitute.For<ISecurityCorporateActionsQueryService>();
        actions.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CorporateActionDto>>([]));
        var service = new DesignerBacktestService(root, _ =>
        {
            engineRequested();
            throw new InvalidOperationException(EngineReached);
        }, new StrategyRunStore(history), evidence, designService, new TradingCalendar(), BuildSecurities(), actions, new StrategyArtifactRegistry(root));

        await service.RunAsync(document, new StrategyRunReadScope(Tenant, Company),
            "fixture-operator", AccountId, from, to,
            new StrategyRunEvidenceLoop(["Use explicitly raw historical prices."], [reference], [], [], [], []), default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedPaperIntent_RetryAfterRestartPreservesArtifactAndRefusesChangedAuthority(bool hasArtifact)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("meridian-designer-intent-retry-");
        try
        {
            await RehearseIntentRetryAsync(root.FullName, hasArtifact, timeout.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task RehearseIntentRetryAsync(string root, bool hasArtifact, CancellationToken ct)
    {
        const string runId = "synthetic-reviewed-run";
        const string strategyId = "synthetic-reviewed-strategy";
        var history = new FileOperationalCaseHistoryStore(root);
        await using var audit = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(root, "audit")), NullLogger<ExecutionAuditTrailService>.Instance);
        await using var sessions = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance,
            new JsonlFilePaperSessionStore(Path.Combine(root, "paper"), NullLogger<JsonlFilePaperSessionStore>.Instance), audit,
            resolveAccountCurrency: static (id, _) => Task.FromResult<string?>(id == AccountId ? "USD" : null));
        var session = await sessions.EnsureStrategyRunSessionAsync(runId, DateTimeOffset.UtcNow,
            new CreatePaperSessionDto(strategyId, "Synthetic reviewed strategy", 100_000m, [Symbol])
            { FinancialAccountId = AccountId.ToString("D") }, ct);
        var authority = new ExecutionSdk.StrategyOrderAuthority(strategyId, runId, new string('a', 64),
            "synthetic-review", session.SessionId)
        { StrategyArtifactId = hasArtifact ? "sa1-" + new string('b', 64) : null };
        if (!hasArtifact)
        {
            // Null omission retains the exact serialized authority used by historic intent hashes.
            JsonSerializer.Serialize(authority).Should().Be(JsonSerializer.Serialize(new
            {
                authority.StrategyId,
                authority.RunId,
                authority.StrategyVersionSha256,
                authority.ApprovalReference,
                authority.PaperSessionId
            }));
        }
        var decision = ExecutionSdk.StrategyDecision.Create(runId, Guid.NewGuid(), 1,
            ExecutionSdk.StrategyDecisionTriggers.Trade, DateTimeOffset.UtcNow) with
        { Data = new ExecutionSdk.StrategyDecisionData("synthetic", 7, new string('d', 64)) };
        var intent = new ExecutionSdk.OrderIntent(Guid.NewGuid(), Tenant, Company, AccountId, "live-trading-engine",
            new ExecutionSdk.OrderRequest
            {
                ClientOrderId = "synthetic-intent-order",
                FundAccountId = AccountId,
                StrategyId = strategyId,
                Symbol = Symbol,
                Side = ExecutionSdk.OrderSide.Buy,
                Quantity = 10m,
                Type = ExecutionSdk.OrderType.Market,
                TimeInForce = ExecutionSdk.TimeInForce.Day,
                StrategyDecision = decision
            }, authority);
        // An intent retained before decisions were recorded must still hash to the same input.
        JsonSerializer.Serialize(intent.Terms with { StrategyDecision = null }).Should().NotContain("StrategyDecision");
        var cache = new LiveCache();
        cache.RecordTrade(Symbol, new Trade(DateTimeOffset.UtcNow, Symbol, 102m, 1000, AggressorSide.Buy, 1));
        var options = new OrderManagementSystemOptions
        {
            PaperIntentScope = new PaperOrderIntentScope { TenantId = Tenant, CompanyId = Company, FundAccountId = AccountId }
        };
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, liveFeed: cache);
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(100_000m), auditTrail: audit, sessionPersistence: sessions,
            orderIntentHistory: history, options: options)
        { BindNativePaperSessions = true };
        await oms.StartAsync(ct);
        var admitted = await oms.SubmitIntentAsync(intent, ct);
        admitted.Success.Should().BeTrue(admitted.ErrorMessage);
        admitted.OrderState!.StrategyArtifactId.Should().Be(authority.StrategyArtifactId);
        (await oms.SubmitIntentAsync(intent, ct)).OrderId.Should().Be(admitted.OrderId);
        await oms.StopAsync(ct);

        await using var restartedGateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, liveFeed: cache);
        await using var restarted = new OrderManagementSystem(restartedGateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(100_000m), auditTrail: audit, sessionPersistence: sessions,
            orderIntentHistory: new FileOperationalCaseHistoryStore(root), options: options)
        { BindNativePaperSessions = true };
        await restarted.StartAsync(ct);
        var replayed = await restarted.SubmitIntentAsync(intent, ct);
        replayed.Success.Should().BeTrue(replayed.ErrorMessage);
        replayed.OrderId.Should().Be(admitted.OrderId);
        replayed.OrderState!.StrategyArtifactId.Should().Be(authority.StrategyArtifactId);
        var conflict = await restarted.SubmitIntentAsync(intent with
        {
            StrategyAuthority = authority with { StrategyArtifactId = "sa1-" + new string('c', 64) }
        }, ct);
        conflict.IntentStatus.Should().Be(ExecutionSdk.OrderIntentStatus.Conflict);
        var claims = await history.ReadAsync(new OperationalCaseHistoryQuery { CaseType = "paper-order-intent" }, ct);
        var claim = claims.Should().ContainSingle(record => record.EventType == "IntentClaimed").Subject;
        claim.Data["decisionId"].Should().Be(decision.DecisionId);
        claim.Data["decisionDataSha256"].Should().Be(new string('d', 64));
        sessions.GetSession(session.SessionId)!.FillCount.Should().Be(1);
        sessions.GetSession(session.SessionId)!.Portfolio!.Cash.Should().Be(100_000m - 10m * 102m - 1m);
    }

    private static async Task RehearseAsync(string root)
    {
        var from = new DateOnly(2024, 1, 2);
        await WriteBarsAsync(root, from);
        var history = new FileOperationalCaseHistoryStore(root);
        var repository = new StrategyRunStore(history);
        var designs = new ScopedStrategyDesignStore(history);
        var artifacts = new StrategyArtifactRegistry(root);
        var decisionTraces = new JsonlStrategyDecisionTraceStore(root);
        var designService = new StrategyDesignService();
        var template = designService.GetTemplates().Single(item => item.TemplateId == "equity-price-filter");
        var document = template.Document with { Universe = [Symbol] };
        var evidence = new FileEvidenceArtifactStore(root, NullLogger<FileEvidenceArtifactStore>.Instance);
        var sourceEvidence = await evidence.WriteManifestAsync(
            new EvidencePacketDto(new EvidenceSubjectDto(document.DocumentId, "strategy", document.Name, "Strategy", null, "Strategy"),
                DateTimeOffset.UtcNow, [], [],
                new EvidenceCompletenessDto(100, EvidenceStatusDto.Ready, [], [], [], [], []), [], []),
            new EvidencePacketExportRequest("fixture-author", "Retained synthetic replay input")
            {
                TenantId = Tenant,
                Scope = Company
            });
        var reference = EvidenceVaultReference.CanonicalPrefix + sourceEvidence.VaultIdentity!.VaultId;
        var reviews = new JsonlPromotionRecordStore(
            new PromotionRecordStoreOptions(Path.Combine(root, "reviews")), NullLogger<JsonlPromotionRecordStore>.Instance);
        var promoter = new BacktestToLivePromoter();
        var promotion = new PromotionService(repository, promoter, reviews, NullLogger<PromotionService>.Instance,
            scopedDesigns: designs);
        var securities = BuildSecurities();
        var actions = Substitute.For<ISecurityCorporateActionsQueryService>();
        actions.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CorporateActionDto>>([]));

        await using var audit = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(root, "audit")), NullLogger<ExecutionAuditTrailService>.Instance);
        await using var sessions = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance,
            new JsonlFilePaperSessionStore(Path.Combine(root, "paper"), NullLogger<JsonlFilePaperSessionStore>.Instance), audit,
            resolveAccountCurrency: static (id, _) => Task.FromResult<string?>(id == AccountId ? "USD" : null));
        var cache = new LiveCache();
        var hub = new LiveMarketEventHub();
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, liveFeed: cache);
        // The OMS book is deliberately unrelated to the prepared per-run paper session.
        var portfolio = new PaperTradingPortfolio(250_000m);
        portfolio.ApplyFill(new ExecutionSdk.ExecutionReport
        {
            OrderId = "unrelated-global-holding",
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            Symbol = "FOREIGN",
            Side = ExecutionSdk.OrderSide.Buy,
            OrderQuantity = 7m,
            FilledQuantity = 7m,
            FillPrice = 3m,
            Timestamp = DateTimeOffset.UtcNow
        });
        var canonicalPublisher = Substitute.For<ITradeEventPublisher>();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio, auditTrail: audit, sessionPersistence: sessions,
            tradeEventPublisher: canonicalPublisher, orderIntentHistory: history, options: new OrderManagementSystemOptions
            {
                PaperIntentScope = new PaperOrderIntentScope { TenantId = Tenant, CompanyId = Company, FundAccountId = AccountId }
            })
        {
            BindNativePaperSessions = true
        };
        await oms.StartAsync();

        // The rehearsal makes more mutating calls from one client than the production limiter's
        // 10-per-minute window allows, so the last call used to queue about a minute for the window
        // to reset. Like EndpointTestFixture, the Test host opts out through its own configuration
        // (not process state); throttling itself is covered by the endpoint rate-limit tests.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMutationRateLimiter(configuration: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MDC_DISABLE_RATE_LIMIT"] = "true" })
            .Build());
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton<IWorkstationTenantContextAccessor, HttpContextWorkstationTenantContextAccessor>();
        builder.Services.AddSingleton<IOperationalCaseHistoryStore>(history);
        builder.Services.AddSingleton<IStrategyRepository>(repository);
        builder.Services.AddSingleton<IPromotionRecordStore>(reviews);
        builder.Services.AddSingleton<ISecurityIdentityQueryService>(securities);
        builder.Services.AddSingleton(evidence);
        builder.Services.AddSingleton<IEvidenceArtifactStore>(evidence);
        builder.Services.AddSingleton(audit);
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton<ExecutionSdk.IOrderManager>(oms);
        builder.Services.AddSingleton<IAccountQueryService>(BuildAccountQuery());
        builder.Services.AddSingleton<IScopedAuthorizationService, RehearsalAccountAuthorization>();
        builder.Services.AddSingleton(designs);
        builder.Services.AddSingleton(artifacts);
        builder.Services.AddSingleton<IStrategyDecisionTraceStore>(decisionTraces);
        builder.Services.AddSingleton(designService);
        builder.Services.AddSingleton(promotion);
        builder.Services.AddSingleton<PortfolioReadService>();
        builder.Services.AddSingleton<LedgerReadService>();
        builder.Services.AddSingleton<StrategyRunReadService>();
        builder.Services.AddSingleton<CashFlowProjectionService>();
        builder.Services.AddSingleton<ReconciliationProjectionService>();
        builder.Services.AddSingleton<IReconciliationRunRepository>(new FileReconciliationRunRepository(
            Path.Combine(root, "reconciliation"), NullLogger<FileReconciliationRunRepository>.Instance));
        builder.Services.AddSingleton<IReconciliationRunService, ReconciliationRunService>();
        builder.Services.AddSingleton<StrategyRunContinuityService>();
        builder.Services.AddSingleton<StrategyRunReviewPacketService>();
        builder.Services.AddSingleton<StrategyVersionDiffService>();
        builder.Services.AddEvidenceWorkflowFabric();
        builder.Services.AddMeridianBacktesting();
        builder.Services.AddSingleton(sp => new DesignerBacktestService(root,
            sp.GetRequiredService<Func<BacktestRequest, BacktestEngine>>(), repository, evidence, designService,
            new TradingCalendar(), securities, actions, artifacts, new CostAndFillPresetStore(root), decisionTraces));

        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = context.Request.Headers.ContainsKey("Rehearsal-Report-Only")
                ? "rehearsal-reporter" : "rehearsal-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] =
                UserPermission.ManageStrategies | UserPermission.ViewStrategies | UserPermission.ManageOrders | UserPermission.ViewTrades |
                UserPermission.ViewReporting | UserPermission.ManageReporting;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] =
                context.Request.Headers.ContainsKey("Rehearsal-Other-Company") ? "other-company" : Company;
            await next();
        });
        app.UseRateLimiter();
        app.MapWorkstationEndpoints(Json);
        app.MapExecutionEndpoints(Json);
        app.MapEvidenceEndpoints(Json);
        app.MapRiskEndpoints(Json);
        app.MapPromotionEndpoints(Json);
        await app.StartAsync();

        using var client = app.GetTestClient();
        const string designer = "/api/workstation/strategy/designer";
        var draftResponse = await client.PostAsJsonAsync($"{designer}/drafts", new StrategyDesignDraftSaveRequest(document), Json);
        await AssertSuccessAsync(draftResponse);
        var receipt = (await draftResponse.Content.ReadFromJsonAsync<StrategyDesignDraftSaveResponse>(Json))!;
        var saved = receipt.Document;
        var draftList = await client.GetFromJsonAsync<StrategyDesignDraftSummary[]>($"{designer}/drafts", Json);
        var listed = draftList!.Single(draft => draft.DocumentId == saved.DocumentId);
        listed.RetainedStrategyId.Should().NotBeNullOrWhiteSpace().And.NotBe(saved.DocumentId);
        listed.RetainedStrategyId.Should().Be(receipt.Summary.RetainedStrategyId);
        saved.Revision.Should().NotBeNullOrWhiteSpace();
        var reopened = await client.GetFromJsonAsync<StrategyDesignDocument>($"{designer}/drafts/{saved.DocumentId}", Json);
        reopened!.Revision.Should().Be(saved.Revision);
        (await client.PostAsJsonAsync($"{designer}/drafts", new StrategyDesignDraftSaveRequest(document), Json))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var otherCompany = app.GetTestClient();
        otherCompany.DefaultRequestHeaders.Add("Rehearsal-Other-Company", "1");
        (await otherCompany.GetAsync($"{designer}/drafts/{saved.DocumentId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await otherCompany.GetAsync("/api/risk/rules")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var request = new StrategyDesignRunBacktestRequest(saved)
        {
            FundAccountId = AccountId,
            From = from,
            To = from.AddDays(3),
            OperatorAcceptanceCriteria = ["Buy ten shares at the next available bar after price exceeds 100."],
            RetainedEvidenceReferences = [reference]
        };
        (await client.PostAsJsonAsync($"{designer}/run-backtest", request with { To = from.AddDays(6) }, Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var runResponse = await client.PostAsJsonAsync($"{designer}/run-backtest", request, Json);
        await AssertSuccessAsync(runResponse);
        await securities.Received().FindTickerOwnersAsync(Symbol,
            new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
            new DateTimeOffset(from.AddDays(3).ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)),
            Arg.Any<CancellationToken>());
        var outcome = (await runResponse.Content.ReadFromJsonAsync<StrategyDesignRunBacktestResponse>(Json))!;
        outcome.Success.Should().BeTrue();
        outcome.DataProvenanceToken.Should().Be("simulated");
        var sourceRun = (await repository.GetRunByIdAsync(outcome.RunId!))!;
        sourceRun.StrategyId.Should().Be(listed.RetainedStrategyId);
        // Designer runs use the host default preset and record which version they used.
        sourceRun.ParameterSet![CostAndFillPresetParameterKeys.PresetId].Should().Be(CostAndFillPresetStore.BuiltInPresetId);
        sourceRun.ParameterSet[CostAndFillPresetParameterKeys.PresetName].Should().Be(CostAndFillPresetStore.BuiltInPresetName);
        sourceRun.ParameterSet[CostAndFillPresetParameterKeys.PresetVersion].Should().Be("1");
        sourceRun.Metrics!.Request.SlippageBasisPoints.Should().Be(5m);
        sourceRun.Metrics.Request.DefaultExecutionModel.Should().Be(ExecutionModel.BarMidpoint);
        StrategyArtifact.IsValidId(sourceRun.StrategyArtifactId).Should().BeTrue();
        var retainedArtifact = await artifacts.GetAsync(sourceRun.StrategyArtifactId!);
        retainedArtifact!.StrategyId.Should().Be(sourceRun.StrategyId);
        retainedArtifact.Parameters[DesignerStrategyVersion.VersionKey].Should().Be(outcome.StrategyVersionSha256);
        outcome.ProviderProvenance.Should().NotBeNull();
        outcome.ProviderProvenance!.ReceiptId.Should().Be(sourceRun.ProviderProvenance!.ReceiptId);
        var fill = sourceRun.Metrics!.Fills.Should().ContainSingle().Subject;
        // The default preset adds 5 bps adverse slippage to the 102 bar-midpoint fill.
        const decimal slippedFill = 102m * (1m + 5m / 10_000m);
        fill.FillPrice.Should().Be(slippedFill);
        fill.FilledQuantity.Should().Be(10);
        fill.Commission.Should().Be(1m);

        // The replay retained why it traded: the entry decision names the simulated order that filled.
        var backtestTrace = await decisionTraces.LoadAsync(sourceRun.RunId);
        var backtestEntry = backtestTrace.Decisions.Should().ContainSingle(line => line.Decision!.OrderId == fill.OrderId).Subject;
        backtestEntry.Decision!.Decision.Score.Should().Be(Meridian.Contracts.RuleEvaluation.StrategyDecisionOutcome.Enter);
        backtestTrace.Decisions.Should().OnlyContain(line => line.ClientOrderId == null && line.IntentId == null,
            "a replay's orders never reach an OMS");
        sourceRun.Metrics.Metrics.NetPnl.Should().Be(10m * (104m - slippedFill) - 1m);

        // The reviewer can ask what changed since this backtest; an unedited design answers "nothing".
        var versionDiffRoute = $"/api/workstation/runs/{sourceRun.RunId}/strategy-version-diff";
        var versionDiff = (await client.GetFromJsonAsync<StrategyVersionDiffDto>(versionDiffRoute, Json))!;
        versionDiff.BaseArtifactId.Should().Be(sourceRun.StrategyArtifactId);
        versionDiff.TargetArtifactId.Should().Be(sourceRun.StrategyArtifactId);
        versionDiff.ApprovalReusable.Should().BeTrue();
        (await otherCompany.GetAsync(versionDiffRoute)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The same synthetic evidence is explicitly refused by ordinary promotion.
        var denied = await promotion.EvaluateAsync(sourceRun.RunId, ReadScope);
        denied.IsEligible.Should().BeFalse();
        denied.Reason.Should().Contain("Simulated");
        var paper = await RetainSyntheticReviewAsync(sourceRun, repository, reviews, promoter, reference);
        paper.StrategyArtifactId.Should().Be(sourceRun.StrategyArtifactId);
        var source = new DesignerDocumentLiveSource(null, designService, artifacts: artifacts, scopedDesigns: designs);
        var catalog = LiveStrategyCatalog.CreateDefault();
        catalog.RegisterFallback(source.SelectorParameterKey,
            (LiveStrategyCreationContext context, out ILiveStrategy? runtime, out string? reason) =>
            {
                var found = source.TryCreate(context, out var strategy, out reason);
                runtime = found ? new BacktestStrategyLiveAdapter(context.StrategyId, strategy!) : null;
                return found;
            });
        var lifecycle = new StrategyLifecycleManager(repository, NullLogger<StrategyLifecycleManager>.Instance);
        var runPortfolios = new PortfolioRegistry();
        await using var engine = new LiveTradingEngine(catalog, hub, cache, new PaperOrderGateway(
                new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, liveFeed: cache)), oms, portfolio, repository,
            new LiveTradingEngineOptions { Enabled = true },
            lifecycleManager: lifecycle, auditTrail: audit, portfolioRegistry: runPortfolios, artifacts: artifacts,
            designerPaper: new DesignerPaperExecution(repository, new SyntheticReviewAuthority(reviews), sessions),
            decisionTraces: decisionTraces);
        var interventions = new StrategyInterventionPreviewService(lifecycle, oms, runPortfolios,
            paperRunBook: StrategyInterventionPreviewService.PaperRunBookFrom(sessions));

        var launch = await engine.TryLaunchAsync(paper);
        launch.Launched.Should().BeTrue(launch.Reason);
        var sessionId = PaperSessionPersistenceService.GetStrategyRunSessionId(paper.RunId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var orderEvidence = new PaperOrderEvidenceReader(history);
        long tick = 0;
        while (true)
        {
            var trade = new Trade(DateTimeOffset.UtcNow, Symbol, 102m, 1000, AggressorSide.Buy, ++tick);
            cache.RecordTrade(Symbol, trade);
            hub.Publish(new LiveMarketEvent(trade.Timestamp, Symbol, trade));
            var receipts = await orderEvidence.ReadForRunAsync(paper.RunId, AccountId, outcome.StrategyVersionSha256!, timeout.Token);
            if (sessions.GetSession(sessionId)?.FillCount == 1 &&
                receipts.Any(receipt => receipt.Admission?.OrderState?.Status == ExecutionSdk.OrderStatus.Filled))
                break;
            await Task.Delay(20, timeout.Token);
        }

        var nativeReceipt = sessions.GetActivePortfolio(sessionId)!.CapturePositionAccountingEvidence();
        nativeReceipt.CoveredFinancialAccountIds.Should().Equal(AccountId.ToString("D"));
        var nativeAccount = nativeReceipt.Accounts.Should().ContainSingle().Subject;
        nativeAccount.AccountId.Should().Be(AccountId.ToString("D"));
        nativeAccount.FunctionalCurrency.Should().Be("USD");
        nativeAccount.Cash.Should().Be(100_000m - 10m * 102m - 1m);
        nativeAccount.Positions.Should().ContainSingle().Which.Symbol.Should().Be(Symbol);
        nativeReceipt.Positions.Should().ContainSingle().Which.StrategyRunId.Should().Be(paper.RunId);

        var paperObservationContext = new PaperRunOrderContext(Tenant, Company, AccountId,
            new ExecutionSdk.StrategyOrderAuthority(paper.StrategyId, paper.RunId, outcome.StrategyVersionSha256!,
                paper.AuditReference!, sessionId), sessions);
        var quoteCache = new LiveCache();
        var quoteSource = new DesignerPaperPortfolioState(paperObservationContext, quoteCache);
        foreach (var (bid, ask) in new[] { (0m, 206m), (104m, 102m) })
        {
            quoteCache.RecordQuote(Symbol, new BboQuotePayload(DateTimeOffset.UtcNow, Symbol, bid, 1, ask, 1, null, null, ++tick));
            quoteSource.CapturePositionAccountingEvidence().Accounts.Single().AccountingEquity.Should()
                .Be(nativeAccount.AccountingEquity, "an incomplete or crossed quote cannot invent a positive midpoint mark");
        }
        quoteCache.RecordQuote(Symbol, new BboQuotePayload(DateTimeOffset.UtcNow, Symbol, 102m, 1, 104m, 1, null, null, ++tick));
        quoteSource.CapturePositionAccountingEvidence().Accounts.Single().AccountingEquity.Should()
            .Be(100_000m - 10m * 102m - 1m + 10m * 103m);

        // A current accepted price marks the run's defensive projection, never the durable fill.
        cache.RecordTrade(Symbol, new Trade(DateTimeOffset.UtcNow, Symbol, 103m, 1000, AggressorSide.Buy, ++tick));

        // Before the operator stops the run: nothing is working, so the preview raises no block,
        // and it names the position that stopping will leave open.
        var stopPreview = (await interventions.PreviewAsync(
            paper.StrategyId, StrategyInterventionTokens.ActionStop, StrategyInterventionReadAccess.Full, timeout.Token))!;
        stopPreview.Status.Should().Be("Running");
        stopPreview.RunId.Should().Be(paper.RunId);
        stopPreview.RunMode.Should().Be("Paper");
        stopPreview.CommandAccepted.Should().BeTrue();
        stopPreview.WorkingOrders.State.Should().Be(StrategyInterventionTokens.ObservedEmpty, "the market order filled");
        stopPreview.Effects.Should().NotContain(effect => effect.Applies == StrategyInterventionTokens.EffectBlocks);
        stopPreview.Positions.State.Should().Be(StrategyInterventionTokens.Observed,
            "a governed paper run's positions are read from the paper session it owns");
        stopPreview.Positions.Positions.Should().Equal(new StrategyInterventionPositionDto(Symbol, 10));

        // A financing charge on the run's own session is the run's, so its metrics measure it.
        (await sessions.RecordFinancingAsync(new PaperFinancingCharge(sessionId, PaperTradingPortfolio.DefaultAccountId,
            DateOnly.FromDateTime(DateTime.UtcNow), 2.50m, "run-session-financing", "Assessed run charge", "operator"),
            timeout.Token)).Should().BeTrue();
        var stopped = await engine.StopRunWithOutcomeAsync(paper.RunId, timeout.Token);
        stopped.Should().NotBeNull();
        stopped!.State.Should().Be(OperationTerminalState.Succeeded,
            string.Join(" ", stopped.Issues.Select(static issue => issue.Message)));
        var session = sessions.GetSession(sessionId)!;
        session.Summary.FundAccountId.Should().Be(AccountId);
        session.Summary.JournalCurrency.Should().Be("USD");
        session.Portfolio!.Cash.Should().Be(100_000m - 10m * 102m - 1m - 2.50m);
        (await interventions.PreviewAsync(
            paper.StrategyId, StrategyInterventionTokens.ActionStop, StrategyInterventionReadAccess.Full, timeout.Token))
            ?.RunId.Should().BeNull("the ended run is no longer something a command can act on");

        // After the run ends, its trading is read beside the backtest it was promoted from.
        // One fill of 10 at 102 with 1.00 commission: 1 / 1,020 x 10,000 = 9.803922 bps observed,
        // against 1 / (10 x 102.051) x 10,000 = 9.799022 bps in the backtest.
        var researchComparison = (await client.GetFromJsonAsync<StrategyRunResearchComparisonDto>(
            $"/api/workstation/runs/{paper.RunId}/research-comparison", Json))!;
        researchComparison.Status.Should().Be(StrategyRunResearchComparisonTokens.StatusCompared);
        researchComparison.ResearchRunId.Should().Be(sourceRun.RunId);
        researchComparison.SameStrategyVersion.Should().BeTrue();
        researchComparison.Observed!.FillCount.Should().Be(1);
        researchComparison.Observed.TradedNotional.Should().Be(1_020m);
        researchComparison.Research!.FillCount.Should().Be(1);
        researchComparison.Research.TradedNotional.Should().Be(10m * slippedFill);
        var commission = researchComparison.Measures.Single(measure => measure.Code == "commission-bps");
        commission.Observed.Should().Be(9.803922m);
        commission.Research.Should().Be(9.799022m);
        commission.Reading.Should().Be(StrategyRunResearchComparisonTokens.ReadingNotJudged);
        commission.Detail.Should().Contain("1 of 1 fills");
        (await otherCompany.GetAsync($"/api/workstation/runs/{paper.RunId}/research-comparison")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);

        var paperMetrics = (await repository.GetRunByIdAsync(paper.RunId))!.Metrics!;
        paperMetrics.Metrics.InitialCapital.Should().Be(100_000m, "the run is funded by its own session");
        paperMetrics.Metrics.TotalMarginInterest.Should().Be(2.50m);
        paperMetrics.EngineMetadata!.FinancingCoverageStatus.Should().Be(BacktestFinancingCoverageStatuses.Available);
        paperMetrics.EngineMetadata.RunAttributedMarginInterest.Should().Be(2.50m);
        session.Portfolio.Positions.Should().ContainSingle().Which.Quantity.Should().Be(10);
        session.OrderHistory.Should().Contain(order => order.IntentId.HasValue && order.FilledQuantity == 10m);
        sessions.GetLedger(sessionId)!.Journal.Should().Contain(entry =>
            entry.Metadata.FillId.HasValue && entry.Metadata.FinancialAccountId == AccountId.ToString("D") &&
            entry.Metadata.Tags != null && entry.Metadata.Tags.ContainsKey("runId") && entry.Metadata.Tags["runId"] == paper.RunId);
        var retainedOrders = await orderEvidence.ReadForRunAsync(paper.RunId, AccountId, outcome.StrategyVersionSha256!, timeout.Token);
        var retainedOrder = retainedOrders.Should().ContainSingle().Which.Admission!;
        retainedOrder.AuthorityDecision!.Origin.Should().Be(ExecutionSdk.OrderCommandOrigin.StrategyRun);
        retainedOrder.OrderState!.StrategyArtifactId.Should().Be(sourceRun.StrategyArtifactId);
        retainedOrder.OrderState.AccountingRunId.Should().Be(paper.RunId);
        var handoff = retainedOrders.Single().Handoffs.Should().ContainSingle().Subject.Fill;
        handoff.RunId.Should().Be(paper.RunId);
        handoff.AccountingRunId.Should().Be(paper.RunId);
        var completedPaper = (await repository.GetRunByIdAsync(paper.RunId, timeout.Token))!;
        completedPaper.Metrics!.Request.InitialCash.Should().Be(sourceRun.Metrics.Request.InitialCash);
        completedPaper.Metrics.Metrics.InitialCapital.Should().Be(100_000m);
        completedPaper.Metrics.Metrics.FinalEquity.Should().Be(100_000m - 10m * 102m - 1m - 2.50m + 10m * 103m,
            "bought at 102 and marked at 103, less commission and the session's financing charge");
        completedPaper.Metrics.Fills.Should().ContainSingle().Which.FillId.Should().Be(handoff.FillId);

        // The paper run's decision trace joins end to end: decision -> governed intent and client
        // order -> fill -> session posting, each carrying the identity the next one is keyed by.
        var paperTrace = (await decisionTraces.LoadAsync(paper.RunId)).Decisions
            .Should().ContainSingle(line => line.Decision!.OrderId != null).Subject;
        var strategyOrderId = paperTrace.Decision!.OrderId!.Value;
        paperTrace.IntentId.Should().Be(strategyOrderId, "a run with its own paper session submits the strategy order id as the intent id");
        paperTrace.ClientOrderId.Should().Be($"mlt-{paper.RunId}-{strategyOrderId:N}");
        session.OrderHistory.Should().Contain(order => order.IntentId == strategyOrderId && order.FilledQuantity == 10m);
        completedPaper.Metrics.Fills.Single().OrderId.Should().Be(strategyOrderId);

        var timelineRoute = $"/api/workstation/runs/{paper.RunId}/decision-timeline";
        var timeline = (await client.GetFromJsonAsync<StrategyDecisionTimelineDto>(timelineRoute, Json))!;
        timeline.Mode.Should().Be(StrategyRunMode.Paper);
        var traced = timeline.Decisions.Should().ContainSingle(item => item.OrderId == strategyOrderId).Subject;
        traced.ClientOrderId.Should().Be(paperTrace.ClientOrderId);
        traced.IntentId.Should().Be(strategyOrderId);
        traced.Steps.Select(static step => step.Stage).Should().ContainInOrder(
            StrategyDecisionTimelineStages.Signal, StrategyDecisionTimelineStages.Intent, StrategyDecisionTimelineStages.Risk,
            StrategyDecisionTimelineStages.Broker, StrategyDecisionTimelineStages.Fill, StrategyDecisionTimelineStages.Posting);
        traced.Steps.Should().Contain(step => step.Stage == StrategyDecisionTimelineStages.Broker
            && step.Status == StrategyDecisionTimelineStepStatuses.Retained,
            "the OMS audited the order under the client order id the trace names");
        traced.Steps.Should().Contain(step => step.Stage == StrategyDecisionTimelineStages.Fill
            && step.Status == StrategyDecisionTimelineStepStatuses.Retained
            && step.References!["fillId"] == handoff.FillId.ToString("D"));
        traced.Steps.Should().Contain(step => step.Stage == StrategyDecisionTimelineStages.Posting
            && step.Status == StrategyDecisionTimelineStepStatuses.Retained
            && step.References!["fillId"] == handoff.FillId.ToString("D"));
        (await otherCompany.GetAsync(timelineRoute)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var paperSnapshot = completedPaper.Metrics.Snapshots.Should().ContainSingle().Subject;
        paperSnapshot.Cash.Should().Be(nativeAccount.Cash - 2.50m, "the session paid the financing charge from its cash");
        paperSnapshot.TotalEquity.Should().Be(completedPaper.Metrics.Metrics.FinalEquity);
        paperSnapshot.FunctionalCurrency.Should().Be("USD");
        paperSnapshot.Positions.Keys.Should().Equal(Symbol);
        paperSnapshot.Accounts.Keys.Should().Equal(AccountId.ToString("D"));
        var positionEvidence = paperSnapshot.AccountingPositions.Should().ContainSingle().Subject;
        positionEvidence.StrategyRunId.Should().Be(paper.RunId);
        positionEvidence.FinancialAccountId.Should().Be(AccountId.ToString("D"));
        positionEvidence.Currency.Should().Be("USD");
        positionEvidence.SecurityId.Should().BeNull("this fixture has no canonical security-admission gate");
        positionEvidence.Quantity.Should().BeNull();
        positionEvidence.MonetaryBasis.Should().BeNull();
        positionEvidence.CoverageFailure.Should().Contain("identity");
        Action observeClosedSession = () => quoteSource.CapturePositionAccountingEvidence();
        observeClosedSession.Should().Throw<InvalidOperationException>();
        var claims = await history.ReadAsync(new OperationalCaseHistoryQuery { CaseType = "paper-order-intent" });
        claims.Should().Contain(record => record.EventType == "IntentClaimed" &&
            record.Data.GetValueOrDefault("runId") == paper.RunId &&
            record.Data.GetValueOrDefault("strategyArtifactId") == sourceRun.StrategyArtifactId);
        var restartedRuns = new StrategyRunStore(new FileOperationalCaseHistoryStore(root));
        (await restartedRuns.GetRunByIdAsync(sourceRun.RunId))!.StrategyArtifactId.Should().Be(sourceRun.StrategyArtifactId);
        (await restartedRuns.GetRunByIdAsync(paper.RunId))!.StrategyArtifactId.Should().Be(sourceRun.StrategyArtifactId);
        (await new StrategyArtifactRegistry(root).GetAsync(sourceRun.StrategyArtifactId!))!.ComputeId()
            .Should().Be(sourceRun.StrategyArtifactId);
        await canonicalPublisher.DidNotReceive().PublishAsync(Arg.Any<TradeExecutedEvent>());
        (await client.GetAsync($"/api/execution/sessions/{sessionId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/execution/sessions/{sessionId}/reconciliation")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var packetRoute = $"/api/workstation/evidence/subjects/strategy-run/{sourceRun.RunId}";
        using var reporter = app.GetTestClient();
        reporter.DefaultRequestHeaders.Add("Rehearsal-Report-Only", "1");
        (await reporter.GetAsync($"{packetRoute}/packet")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var packetResponse = await client.GetAsync($"{packetRoute}/packet");
        await AssertSuccessAsync(packetResponse);
        var packet = (await packetResponse.Content.ReadFromJsonAsync<EvidencePacketDto>(Json))!;
        packet.Nodes.Should().Contain(node => node.Kind == "strategy-version" &&
            node.Summary.Contains(outcome.StrategyVersionSha256!, StringComparison.Ordinal));
        packet.Nodes.Should().Contain(node => node.Kind == "paper-review" &&
            node.Summary.Contains("fixture-reviewer", StringComparison.Ordinal));
        packet.Nodes.Should().ContainSingle(node => node.Kind == "simulated-accounting-handoff");
        packet.Nodes.Should().Contain(node => node.Kind == "paper-reconciliation" && node.Status == EvidenceStatusDto.Ready);
        var exported = await client.PostAsJsonAsync($"{packetRoute}/export-manifest",
            new EvidencePacketExportRequest(null, "Simulated Designer paper rehearsal"), Json);
        await AssertSuccessAsync(exported);
        var retainedPacket = (await exported.Content.ReadFromJsonAsync<EvidencePacketExportResponse>(Json))!;
        var vaultRoute = $"/workstation/evidence/vault/{retainedPacket.VaultIdentity!.VaultId}";
        (await reporter.GetAsync(vaultRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reporter.GetAsync(retainedPacket.ManifestRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertSuccessAsync(await client.GetAsync(retainedPacket.ManifestRoute));
        var openedPacket = await client.GetAsync(vaultRoute);
        await AssertSuccessAsync(openedPacket);
        if (Environment.GetEnvironmentVariable("MERIDIAN_DESIGNER_REHEARSAL_PACKET") is { Length: > 0 } outputPath)
        {
            await using var destination = File.Create(outputPath);
            await openedPacket.Content.CopyToAsync(destination);
        }

        var manual = new ExecutionSdk.OrderRequest
        {
            IntentId = Guid.NewGuid(),
            FundAccountId = AccountId,
            Symbol = Symbol,
            Side = ExecutionSdk.OrderSide.Buy,
            Quantity = 1,
            Type = ExecutionSdk.OrderType.Market
        };
        (await client.PostAsJsonAsync($"/api/execution/orders/submit?paperSessionId={sessionId}", manual, Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/execution/orders/submit?paperSessionId=selected-session", manual, Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // An unverified revision cannot claim a fresh intent. A later replay may recover
        // that intent's retained receipt without re-evaluating stale price evidence.
        using var staleReview = app.GetTestClient();
        staleReview.DefaultRequestHeaders.Add("X-Meridian-Preview-Revision", new string('0', 64));
        var expired = await staleReview.PostAsJsonAsync("/api/execution/orders/submit", manual, Json);
        expired.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await expired.Content.ReadAsStringAsync()).Should().Contain("execution-preview-changed");
        portfolio.Positions[Symbol].Quantity.Should().Be(10);
        var concurrent = await Task.WhenAll(
            client.PostAsJsonAsync("/api/execution/orders/submit", manual, Json),
            client.PostAsJsonAsync("/api/execution/orders/submit", manual, Json));
        foreach (var response in concurrent)
            await AssertSuccessAsync(response);
        var submitted = (await concurrent[0].Content.ReadFromJsonAsync<ExecutionSdk.OrderResult>(Json))!;
        var replayResponse = await client.PostAsJsonAsync("/api/execution/orders/submit", manual, Json);
        await AssertSuccessAsync(replayResponse);
        var retainedManual = (await replayResponse.Content.ReadFromJsonAsync<ExecutionSdk.OrderResult>(Json))!;
        retainedManual.OrderId.Should().Be(submitted.OrderId);
        var recovered = await staleReview.PostAsJsonAsync("/api/execution/orders/submit", manual, Json);
        await AssertSuccessAsync(recovered);
        (await recovered.Content.ReadFromJsonAsync<ExecutionSdk.OrderResult>(Json))!.OrderId.Should().Be(submitted.OrderId);
        retainedManual.AuthorityDecision!.Origin.Should().Be(ExecutionSdk.OrderCommandOrigin.OperatorTicket);
        (await client.PostAsJsonAsync("/api/execution/orders/submit", manual with { Quantity = 2 }, Json))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await otherCompany.PostAsJsonAsync("/api/execution/orders/submit", manual, Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        portfolio.Positions[Symbol].Quantity.Should().Be(11);
    }

    private static async Task AssertSuccessAsync(HttpResponseMessage response) =>
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

    private static async Task WriteBarsAsync(string root, DateOnly from,
        HistoricalPriceBasis priceBasis = HistoricalPriceBasis.Raw, bool? legacyAdjusted = null,
        IReadOnlyList<DateOnly>? dates = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, Symbol));
        var prices = new[] { 99m, 101m, 102m, 104m };
        dates ??= prices.Select((_, index) => from.AddDays(index)).ToArray();
        var lines = prices.Take(dates.Count).Select((price, index) =>
        {
            var bar = new HistoricalBar(Symbol, dates[index], price, price, price, price,
                1_000_000, "synthetic-fixture", index + 1, IsAdjusted: legacyAdjusted, PriceBasis: priceBasis);
            return JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), Symbol, bar,
                "synthetic-fixture", index + 1), MarketDataJsonContext.HighPerformanceOptions);
        });
        await File.WriteAllLinesAsync(Path.Combine(directory.FullName, $"{Symbol}_bars_{from:yyyy-MM-dd}.jsonl"), lines);
    }

    private static ISecurityIdentityQueryService BuildSecurities()
    {
        var securities = Substitute.For<ISecurityIdentityQueryService>();
        var securityId = Guid.Parse("8d3dce19-5a0f-4e97-a6db-50b9f46fb71c");
        securities.FindTickerOwnersAsync(Symbol, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SecurityIdentityClaim>?>([new(securityId, true)]));
        securities.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, Symbol, Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(Task.FromResult<SecurityDetailDto?>(new SecurityDetailDto(
                securityId, "Equity", SecurityStatusDto.Active,
                "Synthetic equity", "USD", JsonSerializer.SerializeToElement(new { }),
                JsonSerializer.SerializeToElement(new { }), [], [], 1, DateTimeOffset.UnixEpoch, null)));
        return securities;
    }

    private static IAccountQueryService BuildAccountQuery()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<AccountSummaryDto?>(new AccountSummaryDto(AccountId, AccountTypeDto.Brokerage,
                null, null, null, null, "SIM", "Synthetic account", "USD", null, true,
                DateTimeOffset.UnixEpoch, null, null, null, null, null)));
        return accounts;
    }

    private static async Task<StrategyRunEntry> RetainSyntheticReviewAsync(
        StrategyRunEntry source, IStrategyRepository runs, IPromotionRecordStore reviews,
        BacktestToLivePromoter promoter, string evidence)
    {
        source.DataProvenanceToken.Should().Be("simulated");
        var checklist = PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper);
        var decision = promoter.CreatePromotionRecord(source.Metrics!, source.StrategyId, source.StrategyName,
            RunType.Backtest, RunType.Paper, source.RunId, Guid.NewGuid().ToString("N"),
            PromotionDecisionKinds.Approved, approvedBy: "fixture-reviewer",
            approvalReason: "Approved for this isolated synthetic rehearsal.",
            approvalChecklist: checklist, evidenceReferences: checklist.Select(key => $"{key}:{evidence}").ToArray(),
            auditReference: "synthetic-paper-review-" + source.RunId) with
        {
            StrategyVersionSha256 = DesignerStrategyVersion.Read(source),
            StrategyArtifactId = source.StrategyArtifactId,
            SourceInputHashSha256 = source.InputHashSha256
        };
        await using var reservation = await reviews.ReserveFirstDecisionAsync(decision);
        var target = PromotionService.CreatePromotedRun(source, reservation.Record);
        target = target.StrategyArtifactId is { } artifactId
            ? target.WithStrategyArtifact(artifactId)
            : target with { InputHashSha256 = StrategyRunEntry.ComputeAccountBoundInputHash(target) };
        await runs.RecordRunAsync(target);
        return target;
    }

    private sealed class SyntheticReviewAuthority(IPromotionRecordStore reviews) : IDesignerPaperReviewAuthority
    {
        public async Task<StrategyPromotionRecord?> FindAsync(StrategyRunEntry source, string targetRunId, CancellationToken ct) =>
            (await reviews.LoadAllAsync(ct)).SingleOrDefault(review => review.SourceRunId == source.RunId
                && review.TargetRunId == targetRunId && review.ApprovedBy == "fixture-reviewer");
    }

    private sealed class RehearsalAccountAuthorization : IScopedAuthorizationService
    {
        public Task<ScopedAuthorizationDecisionDto> AuthorizeAsync(string actor, UserPermission requiredPermission,
            AccessScopeKindDto scopeKind, Guid? scopeId, UserPermission globalPermissions, CancellationToken ct = default) =>
            Task.FromResult(new ScopedAuthorizationDecisionDto(
                actor == "rehearsal-operator" && requiredPermission != UserPermission.ExecuteTrades &&
                scopeKind == AccessScopeKindDto.Account && scopeId == AccountId,
                actor, requiredPermission, scopeKind, scopeId, "Synthetic fixture account authority."));
    }
}
