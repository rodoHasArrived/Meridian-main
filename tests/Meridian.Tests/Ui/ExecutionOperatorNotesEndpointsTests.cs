using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Remarks beside an action or an unresolved order are appended, attributed and scoped, and never act.
/// The order timeline reads the ledger only for a caller who may.
/// </summary>
public sealed class ExecutionOperatorNotesEndpointsTests : IAsyncLifetime
{
    private static readonly Guid Account = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OtherAccount = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private const UserPermission Trader = UserPermission.ViewTrades | UserPermission.ExecuteTrades | UserPermission.ManageOrders;
    private const string ReasonRoute = "/api/execution/audit/action-reasons";
    private const string NoteRoute = "/api/execution/recovery/broker-notes";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "operator-notes", Guid.NewGuid().ToString("N"));
    private ExecutionAuditTrailService _audit = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _audit = new ExecutionAuditTrailService(new ExecutionAuditTrailOptions(Path.Combine(_root, "audit")), NullLogger<ExecutionAuditTrailService>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _audit.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("CircuitBreakerOpened")]
    [InlineData("ClosePosition")]
    public async Task Reason_IsAppendedToTheOperatorsOwnAction(string action)
    {
        var taken = await _audit.RecordAsync("OperatorAction", action, "Accepted", actor: "ops-user", correlationId: "act-1", symbol: "SPY");
        await using var app = await StartAsync();

        using var response = await app.GetTestClient().PostAsJsonAsync(ReasonRoute, new { actionId = "act-1", reason = "  Prices looked wrong.  " });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var entries = await _audit.GetAllAsync();
        entries.Should().HaveCount(2);
        entries[0].Should().Be(taken, "the action's own entry is not rewritten");
        entries[1].Should().Match<ExecutionAuditEntry>(entry => entry.Action == "ActionReasonRecorded" && entry.Actor == "ops-user"
            && entry.Reason == "Prices looked wrong." && entry.CorrelationId == "act-1");
        entries[1].Metadata!["linkedAuditId"].Should().Be(taken.AuditId);
    }

    [Fact]
    public async Task Reason_CannotBeAttachedToAnotherPersonsActionOrToAnythingElse()
    {
        await _audit.RecordAsync("Control", "CircuitBreakerOpened", "Completed", actor: "someone-else", correlationId: "act-1");
        await _audit.RecordAsync("Order", "OrderRejected", "Rejected", actor: "ops-user", correlationId: "act-2");
        await using var app = await StartAsync();

        foreach (var actionId in new[] { "act-1", "act-2", "act-missing" })
        {
            using var response = await app.GetTestClient().PostAsJsonAsync(ReasonRoute, new { actionId, reason = "Mine." });
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await _audit.GetAllAsync()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Reason_MustSaySomething(string reason)
    {
        await _audit.RecordAsync("OperatorAction", "ClosePosition", "Accepted", actor: "ops-user", correlationId: "act-1");
        await using var app = await StartAsync();

        using var response = await app.GetTestClient().PostAsJsonAsync(ReasonRoute, new { actionId = "act-1", reason });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _audit.GetAllAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Reason_NeedsThePermissionTheActionNeeded()
    {
        await _audit.RecordAsync("Control", "CircuitBreakerOpened", "Completed", actor: "ops-user", correlationId: "act-1");
        await using var viewer = await StartAsync(UserPermission.ViewTrades);
        await using var closer = await StartAsync(UserPermission.ViewTrades | UserPermission.ExecuteTrades);

        foreach (var app in new[] { viewer, closer })
        {
            using var response = await app.GetTestClient().PostAsJsonAsync(ReasonRoute, new { actionId = "act-1", reason = "Why." });
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await _audit.GetAllAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task BrokerNote_IsKeptWithTheUnresolvedOrder_AndSettlesNothing()
    {
        await using var oms = await UnresolvedOrderAsync("lost-1");
        await using var app = await StartAsync(oms: oms);
        var before = oms.GetOrdersAwaitingBrokerEvidence(Account).Single();
        var recordBefore = await File.ReadAllBytesAsync(RecoveryPath);
        var at = DateTimeOffset.UtcNow;

        using var response = await app.GetTestClient().PostAsJsonAsync(NoteRoute,
            new { accountId = Account, orderId = "lost-1", source = "phone", observedAt = at, text = "The desk says it filled at 150." });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        oms.GetOrdersAwaitingBrokerEvidence(Account).Single().Should().Be(before, "a broker's word is not broker evidence");
        oms.GetOrder("lost-1")!.Should().Match<OrderState>(order => order.Status == OrderStatus.PendingNew && order.FilledQuantity == 0m);
        (await File.ReadAllBytesAsync(RecoveryPath)).Should().Equal(recordBefore);
        var entry = (await _audit.GetAllAsync()).Single(row => row.Action == "BrokerOutcomeNoteRecorded");
        entry.Outcome.Should().Be("Unresolved");
        entry.Actor.Should().Be("ops-user");
        entry.OrderId.Should().Be("lost-1");

        var notes = await app.GetTestClient().GetFromJsonAsync<BrokerOutcomeNotesDto>($"{NoteRoute}?accountId={Account:D}", Web);
        notes!.Notes.Should().ContainSingle().Which.Should().Match<BrokerOutcomeNoteDto>(note => note.Source == "Phone"
            && note.Text == "The desk says it filled at 150." && note.Actor == "ops-user" && note.ObservedAt == at.ToUniversalTime());
    }

    [Fact]
    public async Task BrokerNote_RefusesAnotherAccountASettledOrderAndABadTime()
    {
        await using var oms = await UnresolvedOrderAsync("lost-1");
        await using var app = await StartAsync(oms: oms);
        var client = app.GetTestClient();
        async Task<HttpStatusCode> PostAsync(Guid account, string order, DateTimeOffset at, string source = "Portal")
        {
            using var response = await client.PostAsJsonAsync(NoteRoute, new { accountId = account, orderId = order, source, observedAt = at, text = "Open." });
            return response.StatusCode;
        }

        (await PostAsync(OtherAccount, "lost-1", DateTimeOffset.UtcNow)).Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(Account, "never-sent", DateTimeOffset.UtcNow)).Should().Be(HttpStatusCode.NotFound);
        (await PostAsync(Account, "lost-1", DateTimeOffset.UtcNow.AddHours(1))).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync(Account, "lost-1", DateTimeOffset.UtcNow.AddDays(-1))).Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync(Account, "lost-1", DateTimeOffset.UtcNow, "Rumour")).Should().Be(HttpStatusCode.BadRequest);
        using var foreign = await client.GetAsync($"{NoteRoute}?accountId={OtherAccount:D}");
        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _audit.GetAllAsync()).Should().NotContain(entry => entry.Action == "BrokerOutcomeNoteRecorded");

        await using var viewer = await StartAsync(UserPermission.ViewTrades, oms);
        using var denied = await viewer.GetTestClient().PostAsJsonAsync(NoteRoute,
            new { accountId = Account, orderId = "lost-1", source = "Phone", observedAt = DateTimeOffset.UtcNow, text = "Open." });
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(false, "tenant-1", "permission to read the ledger")]
    [InlineData(true, null, "permission to read the ledger")]
    [InlineData(true, "another-tenant", "permission to read the ledger")]
    public async Task TimelineBooking_IsNotCheckedAndReadsNoPosting_WithoutLedgerAccess(bool ledgerPermission, string? tenant, string expected)
    {
        var ledger = Substitute.For<ILedgerJournalStore>();
        var handoff = Substitute.For<ITradeFillAccountingHandoffStatusSource>();
        await using var journal = await FilledJournalAsync();
        await using var app = await StartAsync(Trader | (ledgerPermission ? UserPermission.ViewLedgerReports : UserPermission.None),
            tenant: tenant, configure: services => ConfigureLedger(services, journal, ledger, handoff));

        var booking = await BookingStepAsync(app);

        booking.GetProperty("status").GetString().Should().Be("NotChecked");
        booking.GetProperty("detail").GetString().Should().Contain(expected);
        await ledger.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
        await handoff.DidNotReceive().GetStatusAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TimelineBooking_ReadsTheOwnedBook_ForACallerWhoMay()
    {
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<LedgerJournalEntryRecord>());
        var handoff = Substitute.For<ITradeFillAccountingHandoffStatusSource>();
        handoff.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(
            new TradeFillAccountingHandoffStatus(TradeFillAccountingHandoffState.Healthy, "", "scope", 0, []) { HeldFills = [] });
        await using var journal = await FilledJournalAsync();
        await using var app = await StartAsync(Trader | UserPermission.ViewLedgerReports, tenant: "tenant-1",
            configure: services => ConfigureLedger(services, journal, ledger, handoff));

        var booking = await BookingStepAsync(app);

        booking.GetProperty("status").GetString().Should().Be("NotRecorded");
        booking.GetProperty("detail").GetString().Should().Be("0 of 10 booked. 10 not booked.");
        await ledger.Received().QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query => query.LedgerBookId == Book), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TimelineBooking_IsNotChecked_WhenFillsPostToTheFileJournal_EvenBesideAnotherLedger()
    {
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<LedgerJournalEntryRecord>());
        await using var journal = await FilledJournalAsync();
        await using var app = await StartAsync(Trader | UserPermission.ViewLedgerReports, tenant: "tenant-1", configure: services =>
        {
            ConfigureLedger(services, journal, ledger, Substitute.For<ITradeFillAccountingHandoffStatusSource>());
            services.AddSingleton(_ => new FileTradeFillLedgerJournalStore(Path.Combine(_root, "file-ledger"), "scope", policy: null));
        });

        var booking = await BookingStepAsync(app);

        booking.GetProperty("status").GetString().Should().Be("NotChecked");
        booking.GetProperty("detail").GetString().Should().Contain("file journal");
        await ledger.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    private static readonly Guid Book = Guid.Parse("3d9b1f52-7f0e-4c6a-8d43-5b1f0c2a9e77");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private string RecoveryPath => Path.Combine(_root, "orders.json");

    private static async Task<JsonElement> BookingStepAsync(WebApplication app)
    {
        using var response = await app.GetTestClient().GetAsync($"/api/execution/journal/orders/filled-1/timeline?accountId={Account:D}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("steps").EnumerateArray().Single(step => step.GetProperty("stage").GetString() == "Booking").Clone();
    }

    private async Task<ExecutionJournal> FilledJournalAsync()
    {
        var journal = new ExecutionJournal(Path.Combine(_root, "journal"));
        var at = new DateTimeOffset(2026, 4, 6, 14, 30, 0, TimeSpan.Zero);
        await journal.AppendAsync(new(1, "dispatch:1", "local-paper:fixture", Account, "filled-1", "Dispatch", at, Request: Request("filled-1")));
        await journal.AppendAsync(new(1, "report:1", "local-paper:fixture", Account, "filled-1", "Fill", at.AddSeconds(1), Report: new()
        {
            OrderId = "filled-1",
            ExecutionId = "exec-1",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            ReportType = ExecutionReportType.Fill,
            OrderStatus = OrderStatus.Filled,
            OrderQuantity = 10m,
            FilledQuantity = 10m,
            FillPrice = 150m,
            Timestamp = at.AddSeconds(1)
        }));
        return journal;
    }

    private static void ConfigureLedger(IServiceCollection services, ExecutionJournal journal, ILedgerJournalStore ledger,
        ITradeFillAccountingHandoffStatusSource handoff)
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("fixture");
        services.AddSingleton(journal);
        services.AddSingleton<ExecutionWorkflowWorker>(_ => new(journal, new ExecutionAlertService(journal),
            new LiveBrokeragePortfolioSyncService(() => null, () => null,
                new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance)),
            Substitute.For<IHttpClientFactory>(), NullLogger<ExecutionWorkflowWorker>.Instance, TimeProvider.System, gateway));
        services.AddSingleton(new TradeFillLedgerPostingContext("scope", Guid.NewGuid(), Guid.NewGuid(), Book));
        services.AddSingleton(ledger);
        services.AddSingleton(handoff);
        LedgerBookOwnedBy(services, "tenant-1", "company-1");
    }

    private static void LedgerBookOwnedBy(IServiceCollection services, string tenant, string company)
    {
        const string fund = "fund-1";
        var books = Substitute.For<Meridian.Contracts.Ledger.ILedgerBookService>();
        books.GetBookAsync(Book, Arg.Any<CancellationToken>()).Returns(new Meridian.Contracts.Ledger.LedgerBookDto(Book, fund, Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Test book", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        services.AddSingleton(books);
        var tenancy = Substitute.For<Meridian.Contracts.Tenancy.IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(fund, Arg.Any<CancellationToken>()).Returns(new Meridian.Contracts.Tenancy.FundProfileOwnership(fund, tenant, company));
        services.AddSingleton(tenancy);
    }

    private async Task<OrderManagementSystem> UnresolvedOrderAsync(string orderId)
    {
        var gateway = new LostResponseGateway();
        var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            recoveryStore: new FileBrokerageOrderRecoveryStore(RecoveryPath, gateway.GatewayId));
        await oms.StartAsync();
        await oms.PlaceOrderAsync(Request(orderId));
        oms.GetOrdersAwaitingBrokerEvidence(Account).Should().ContainSingle();
        return oms;
    }

    private static OrderRequest Request(string orderId) => new()
    {
        ClientOrderId = orderId,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 10m,
        LimitPrice = 150m,
        FundAccountId = Account
    };

    private async Task<WebApplication> StartAsync(UserPermission permissions = Trader, OrderManagementSystem? oms = null,
        string? tenant = null, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_audit);
        var scopes = Substitute.For<IScopedAuthorizationService>();
        scopes.AuthorizeAsync(Arg.Any<string>(), Arg.Any<UserPermission>(), Arg.Any<AccessScopeKindDto>(), Arg.Any<Guid?>(),
            Arg.Any<UserPermission>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var required = call.ArgAt<UserPermission>(1);
                var allowed = call.ArgAt<Guid?>(3) == Account && call.ArgAt<UserPermission>(4).HasFlag(required);
                return new ScopedAuthorizationDecisionDto(allowed, call.ArgAt<string>(0), required, call.ArgAt<AccessScopeKindDto>(2), call.ArgAt<Guid?>(3), "test");
            });
        builder.Services.AddSingleton(scopes);
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => new AccountSummaryDto(call.Arg<Guid>(),
            AccountTypeDto.Brokerage, null, null, null, null, "TEST", "Test account", "USD", "Test", true, DateTimeOffset.UtcNow, null, null, null, null, null));
        builder.Services.AddSingleton(accounts);
        if (oms is not null)
        {
            // Owned by the test, which reads it after the host has gone.
            builder.Services.AddSingleton<IOrderManager>(oms);
        }
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "ops-user";
            if (tenant is not null)
            {
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-1";
            }
            await next(context);
        });
        app.MapExecutionEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }

    /// <summary>Accepts the order and loses the answer, so its outcome stays unknown.</summary>
    private sealed class LostResponseGateway : IExecutionGateway, IExecutionGatewayModeProvider
    {
        private readonly Channel<ExecutionReport> _reports = Channel.CreateUnbounded<ExecutionReport>();
        public string GatewayId => "alpaca";
        public bool IsConnected => true;
        public ExecutionMode ExecutionMode => ExecutionMode.Paper;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default) =>
            Task.FromException<ExecutionReport>(new IOException("The response was lost."));
        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default) => _reports.Reader.ReadAllAsync(ct);
    }
}
