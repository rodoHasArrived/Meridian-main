using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// What an inbox row says so an operator can decide on it: the problem, the money with its currency,
/// who must act, and nothing about integrations nobody set up.
/// </summary>
public sealed class OperatorInboxDecisionRowsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void BreakTitles_NameTheKindAndReason_SoTwoBreaksOfOneRunDiffer()
    {
        var cash = Break("a", ReconciliationBreakCategory.CashMismatch, "Custodian cash is above the ledger.");
        var fee = Break("b", ReconciliationBreakCategory.CashMismatch, "A custodian fee has no ledger entry.");

        ReconciliationBreakHeadline.Title(cash).Should().Be("Cash difference: Custodian cash is above the ledger");
        ReconciliationBreakHeadline.Title(fee).Should().NotBe(ReconciliationBreakHeadline.Title(cash));
        ReconciliationBreakHeadline.Title(cash with { Reason = " " }).Should().Be("Cash difference: case a");
        ReconciliationBreakHeadline.Title(cash with { Reason = string.Join(' ', Enumerable.Repeat("word", 80)) })
            .Length.Should().BeLessThan(150);
    }

    [Fact]
    public void KnownDifference_NeedsACompleteComparisonInADeclaredCurrency()
    {
        var item = Break("a", ReconciliationBreakCategory.CashMismatch, "Cash differs.");
        static ReconciliationBreakMeasureDto Value(decimal? expected, decimal? actual, decimal? variance, string unit, string? reason = null) =>
            new(ReconciliationBreakMeasureKindDto.Value, expected, actual, variance, null, unit, reason);

        // A bare number has no currency, so it is not an amount.
        ReconciliationBreakHeadline.KnownDifference(item).Should().BeNull();
        ReconciliationBreakHeadline.KnownDifference(item with { Measures = [Value(100m, 90m, -10m, "currency")] }).Should().BeNull();
        ReconciliationBreakHeadline.KnownDifference(item with { Measures = [Value(null, 90m, null, "USD")] }).Should().BeNull();
        ReconciliationBreakHeadline.KnownDifference(item with { Measures = [Value(100m, 90m, -10m, "USD", "Source incomplete.")] }).Should().BeNull();
        ReconciliationBreakHeadline.KnownDifference(item with { Measures = [Value(100m, 90m, -10m, "USD"), Value(1m, 2m, 1m, "EUR")] }).Should().BeNull();

        ReconciliationBreakHeadline.KnownDifference(item with { Measures = [Value(100m, 90m, -10m, "usd")] })
            .Should().Be(new OperatorWorkItemAmountDto(-10m, "USD"));
        ReconciliationBreakHeadline.KnownDifference(item with { Measures = [Value(100m, 100m, 0m, "USD")] })!.Value
            .Should().Be(0m, "a reported zero is a known amount");
    }

    [Fact]
    public void KnownDifference_ReadsTheMoneyRowOfAStatementComparison()
    {
        static StatementMatchResidual Row(string measure, string unit, string residual) => new(measure, unit, "1100", "1000", residual, "0");
        static ReconciliationBreakQueueItem Position(string? amountMeasure, params StatementMatchResidual[] residuals) =>
            Break("a", ReconciliationBreakCategory.ExternalStatementMismatch, "Position differs.") with
            {
                StatementEvidence = new RetainedStatementCaseEvidence("run", "sha", new("policy", 1, new DateOnly(2026, 12, 1), "version"),
                    new RetainedStatementMatchEvidence("Candidate", "Position differs.", null, amountMeasure, [], [], [], residuals))
            };
        var units = Row("Quantity", "units", "10");
        var value = Row("Market value", "USD", "100");

        ReconciliationBreakHeadline.KnownDifference(Position("Market value", units, value))
            .Should().Be(new OperatorWorkItemAmountDto(100m, "USD"));
        ReconciliationBreakHeadline.KnownDifference(Position("Market value", units)).Should().BeNull("units are not money");
        ReconciliationBreakHeadline.KnownDifference(Position("Market value", value, value with { Unit = "EUR" })).Should().BeNull();
        ReconciliationBreakHeadline.KnownDifference(Position(null, units, value)).Should().BeNull();
    }

    [Fact]
    public void ProviderSetupNotStarted_IsOnlyAProviderNobodyTouched()
    {
        var untouched = Connection();
        bool NotStarted(ProviderConnectionRowDto? row, bool metrics = false, bool? configured = false, bool trust = false) =>
            CrossScreenCountDefinitions.IsProviderSetupNotStarted(row, metrics, configured, trust);

        NotStarted(untouched).Should().BeTrue();
        NotStarted(untouched with { LastError = "Required credential fields are missing." }).Should().BeTrue();

        NotStarted(null).Should().BeFalse("an unreadable connection is not known to be new");
        NotStarted(untouched, metrics: true).Should().BeFalse();
        NotStarted(untouched, configured: true).Should().BeFalse("a configured provider without credentials is failing");
        NotStarted(untouched, configured: null).Should().BeFalse("an unread configuration does not show the provider is unused");
        NotStarted(untouched, trust: true).Should().BeFalse();
        NotStarted(untouched with { CredentialState = ProviderCredentialStateDto.Partial }).Should().BeFalse();
        NotStarted(untouched with { CredentialState = ProviderCredentialStateDto.Invalid, VerificationState = ProviderVerificationStateDto.Failed }).Should().BeFalse();
        NotStarted(untouched with { LastFailureAt = DateTimeOffset.UtcNow }).Should().BeFalse("a provider that worked or failed before is not new");
        NotStarted(untouched with { LastVerifiedAt = DateTimeOffset.UtcNow }).Should().BeFalse();
    }

    [Fact]
    public async Task FailingGates_AreTitledByTheProblem_AndKeepTheirIds()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var readiness = await new TradingOperatorReadinessService(provider, NullLogger<TradingOperatorReadinessService>.Instance).GetAsync();

        var labels = readiness.AcceptanceGates.Where(gate => gate.Status != TradingAcceptanceGateStatusDto.Ready)
            .ToDictionary(gate => gate.GateId, gate => gate.Label);
        labels.Should().Contain(new Dictionary<string, string>
        {
            ["session"] = "No active paper session",
            ["replay"] = "Replay not checked: no active session",
            ["audit-controls"] = "No execution audit evidence",
            ["risk-rules"] = "Risk rule status unavailable",
            ["promotion"] = "Promotion decision needed",
            ["reconciliation"] = "Reconciliation check unavailable"
        });
        labels.Values.Should().NotContain(["Session active", "Replay verified", "Risk state explainable", "Risk rules healthy",
            "Promotion trace complete", "DK1 trust gate", "Report pack lineage", "Reconciliation policy"]);
    }

    [Fact]
    public async Task ParkedOrder_ReachesAnOperatorWhoCanApproveIt_AndLinksToTheApprovalsPanel()
    {
        await using var harness = await EscalationHarness.CreateAsync(UserPermission.ViewTrades | UserPermission.ManageOrders);
        var entry = harness.Park("strategy-desk", harness.AccountId);

        var item = (await harness.EscalationsAsync()).Should().ContainSingle().Subject;

        item.WorkItemId.Should().Be($"risk-escalation-{entry.EscalationId}");
        item.Tone.Should().Be(OperatorWorkItemToneDto.Warning);
        item.Label.Should().Be("Order waiting for approval: Buy 500 AAPL");
        item.Detail.Should().Contain("Order is above the notional limit.").And.Contain("Submitted by strategy-desk.");
        item.TargetRoute.Should().Be("/trading/risk");
        item.FundAccountId.Should().Be(harness.AccountId);
        harness.Queue.TryGet(entry.EscalationId)!.Status.Should().Be(RiskEscalationStatus.PendingApproval, "listing an order decides nothing");

        harness.Queue.Deny(entry.EscalationId, "risk-desk", "Too large.");
        (await harness.EscalationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ParkedOrder_IsInformationForItsSubmitter()
    {
        await using var harness = await EscalationHarness.CreateAsync(UserPermission.ViewTrades | UserPermission.ManageOrders);
        harness.Park(EscalationHarness.Actor.ToUpperInvariant(), harness.AccountId);

        var item = (await harness.EscalationsAsync()).Should().ContainSingle().Subject;

        item.Tone.Should().Be(OperatorWorkItemToneDto.Info, "it is not something the submitter can act on");
        item.Label.Should().StartWith("Your order is waiting for another approver");
    }

    [Theory]
    [InlineData(UserPermission.ViewTrades, false, "tenant-inbox")]
    [InlineData(UserPermission.ViewTrades | UserPermission.ManageOrders, true, "tenant-inbox")]
    [InlineData(UserPermission.ViewTrades | UserPermission.ManageOrders, false, "another-tenant")]
    [InlineData(UserPermission.ViewTrades | UserPermission.ManageOrders | UserPermission.AdminMaintenance, false, "another-tenant")]
    public async Task ParkedOrder_IsWithheldWithoutPermissionAccountGrantOrTenant(UserPermission permissions, bool otherAccount, string ownerTenant)
    {
        await using var harness = await EscalationHarness.CreateAsync(permissions, ownerTenant);
        harness.Park("strategy-desk", otherAccount ? Guid.NewGuid() : harness.AccountId);

        (await harness.EscalationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ParkedOrders_BeyondTheLimit_AreCountedNotDropped()
    {
        await using var harness = await EscalationHarness.CreateAsync(UserPermission.ViewTrades | UserPermission.ManageOrders);
        for (var index = 0; index < WorkstationEndpoints.RiskEscalationInboxLimit + 2; index++)
            harness.Park("strategy-desk", harness.AccountId);

        var items = await harness.EscalationsAsync();

        items.Should().HaveCount(WorkstationEndpoints.RiskEscalationInboxLimit + 1);
        items.Should().ContainSingle(item => item.WorkItemId == "risk-escalation-more" && item.Label == "2 more orders waiting for approval");
    }

    private static ReconciliationBreakQueueItem Break(string id, ReconciliationBreakCategory category, string reason) => new(
        id, "run-1", "Synthetic strategy", category, ReconciliationBreakQueueStatus.Open, 10m, reason, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static ProviderConnectionRowDto Connection() => new(
        ProviderId: "synthetic", DisplayName: "Synthetic", Capability: ProviderConnectionCapabilityDto.AccountingSystem,
        CredentialState: ProviderCredentialStateDto.Missing, CredentialSource: ProviderCredentialSourceDto.None,
        VerificationState: ProviderVerificationStateDto.NotVerified, Health: ProviderContinuityHealthDto.Warning,
        FallbackActive: false, LastVerifiedAt: null, LastSuccessfulAt: null, LastFailureAt: null, LastError: null,
        MaskedKeyPreview: null, Environment: null, ExternalAccountId: null, AffectedWorkflows: [],
        RecommendedAction: "Add credentials.", ActionHref: "/settings");

    private sealed class EscalationHarness(WebApplication app, string root, Guid accountId, RiskEscalationQueueService queue) : IAsyncDisposable
    {
        public const string Actor = "inbox-operator";
        private const string Tenant = "tenant-inbox";
        private const string Company = "company-inbox";
        private readonly HttpClient _client = app.GetTestClient();

        public Guid AccountId => accountId;
        public RiskEscalationQueueService Queue => queue;

        public RiskEscalationEntry Park(string submitter, Guid? fundAccountId) => queue.Park(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 500m,
            FundAccountId = fundAccountId
        }, "Order is above the notional limit.", "MaxNotional", submitter);

        public async Task<IReadOnlyList<OperatorTriageItemDto>> EscalationsAsync()
        {
            var inbox = await _client.GetFromJsonAsync<OperatorInboxTriageDto>("/api/workstation/operator/triage", Json);
            return inbox!.Items.Where(item => item.Kind == OperatorWorkItemKindDto.RiskEscalationApproval).ToArray();
        }

        public static async Task<EscalationHarness> CreateAsync(UserPermission permissions, string ownerTenant = Tenant)
        {
            var root = Path.Combine(Path.GetTempPath(), "meridian-inbox-escalations-" + Guid.NewGuid().ToString("N"));
            var accountId = Guid.NewGuid();
            var fundId = Guid.NewGuid();
            var accounts = new InMemoryFundAccountService();
            await accounts.CreateAccountAsync(new CreateAccountRequest(accountId, AccountTypeDto.Brokerage,
                "SYNTHETIC-INBOX", "Synthetic inbox account", "USD", DateTimeOffset.UtcNow, Actor, FundId: fundId));
            var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
            tenancy.IsAccessibleAsync(fundId.ToString("D"), Tenant, Company, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(ownerTenant == Tenant));
            var grants = Substitute.For<IScopedAuthorizationService>();
            grants.AuthorizeAsync(Arg.Any<string>(), Arg.Any<UserPermission>(), Arg.Any<AccessScopeKindDto>(), Arg.Any<Guid?>(), Arg.Any<UserPermission>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(new ScopedAuthorizationDecisionDto(call.ArgAt<Guid?>(3) == accountId,
                    call.ArgAt<string>(0), call.ArgAt<UserPermission>(1), call.ArgAt<AccessScopeKindDto>(2), call.ArgAt<Guid?>(3), "Synthetic grant.")));
            var queue = new RiskEscalationQueueService(NullLogger<RiskEscalationQueueService>.Instance,
                options: new RiskEscalationQueueOptions(Path.Combine(root, "escalations.json")));

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IAccountQueryService>(accounts);
            builder.Services.AddSingleton(tenancy);
            builder.Services.AddSingleton(grants);
            builder.Services.AddSingleton(queue);
            builder.Services.AddRateLimiter(static options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
                static _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("inbox-escalations")));
            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = Actor;
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
                await next();
            });
            app.UseRouting();
            app.UseRateLimiter();
            typeof(WorkstationEndpoints).GetMethod("MapOperatorTriageEndpoints", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [app.MapGroup("/api/workstation"), Json]);
            await app.StartAsync();
            return new(app, root, accountId, queue);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
            await queue.DisposeAsync();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
