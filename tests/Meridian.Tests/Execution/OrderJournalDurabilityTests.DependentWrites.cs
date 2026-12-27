using System.Reflection;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// Other durable stores that name an order: each write has to find the order's own records on disk, or a
/// crash in between leaves evidence about an order the journal has never heard of.
/// </summary>
public sealed partial class OrderJournalDurabilityTests
{
    private string ControlsPath => Path.Combine(_root, "controls", "controls.json");
    private string QueuePath => Path.Combine(_root, "escalations.json");
    private string RecoveryPath => Path.Combine(_root, "recovery.json");
    private string SessionsPath => Path.Combine(_root, "sessions");

    [Fact]
    public async Task CriticalBreach_OrderIsOnDiskBeforeTheBreakerOpensAndTheBookIsSwept()
    {
        var controls = CreateControls();
        IReadOnlyList<ExecutionJournalEntry>? atSweep = null;
        var sweep = new HookTripHandler(async () => atSweep = await ReplayAsync());
        await ReplaceOmsAsync(() => CreateOms(new CompositeRiskValidator([new BreachedRule(RiskRuleSeverity.Critical)],
            NullLogger<CompositeRiskValidator>.Instance, controls, tripHandler: sweep), controls: controls));
        var flushes = WatchJournalFlushes(() => Holds(ControlsPath, "breached"));

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeFalse();

        ((IRiskCircuitBreakerControl)controls).IsCircuitBreakerOpen.Should().BeTrue();
        Holds(ControlsPath, "breached").Should().BeTrue();
        flushes[0].Should().BeFalse("the order goes to disk before the halt that its breach caused");
        atSweep.Should().ContainSingle(entry => entry.OrderId == "order" && entry.Kind == "Intent");
    }

    [Fact]
    public async Task CriticalBreach_StillHaltsWhenTheJournalCannotBeWritten()
    {
        var controls = CreateControls();
        await ReplaceOmsAsync(() => CreateOms(new CompositeRiskValidator([new BreachedRule(RiskRuleSeverity.Critical)],
            NullLogger<CompositeRiskValidator>.Instance, controls), controls: controls));
        FailJournalFlushes(1);

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeFalse();

        Holds(ControlsPath, "breached").Should().BeTrue("a failing journal must not hold back a halt");
        (await ReplayAsync()).Should().Contain(entry => entry.OrderId == "order" && entry.Kind == "Intent");
    }

    [Fact]
    public async Task ParkedOrder_IsOnDiskBeforeItsApprovalRequest()
    {
        await using var queue = CreateQueue();
        await ReplaceOmsAsync(() => CreateOms(new CompositeRiskValidator([new BreachedRule(RiskRuleSeverity.Escalate)],
            NullLogger<CompositeRiskValidator>.Instance, escalationQueue: queue), queue: queue));
        var flushes = WatchJournalFlushes(() => Holds(QueuePath, "parked"));

        (await _oms.PlaceOrderAsync(Order("parked"))).RequiresApproval.Should().BeTrue();

        Holds(QueuePath, "parked").Should().BeTrue();
        flushes[0].Should().BeFalse("an operator could release the request after a crash");
        (await ReplayAsync()).Should().ContainSingle(entry => entry.OrderId == "parked" && entry.Kind == "Intent");
    }

    [Fact]
    public async Task OrderWhoseRecordsCannotBeWritten_IsNotParked()
    {
        await using var queue = CreateQueue();
        await ReplaceOmsAsync(() => CreateOms(new CompositeRiskValidator([new BreachedRule(RiskRuleSeverity.Escalate)],
            NullLogger<CompositeRiskValidator>.Instance, escalationQueue: queue), queue: queue));
        FailJournalFlushes(1);

        await FluentActions.Awaiting(() => _oms.PlaceOrderAsync(Order("parked"))).Should().ThrowAsync<IOException>();

        queue.GetUnresolved().Should().BeEmpty();
        Holds(QueuePath, "parked").Should().BeFalse();
        (await ReplayAsync()).Should().ContainSingle(entry => entry.OrderId == "parked" && entry.Kind == "Intent");
    }

    [Fact]
    public async Task AdmittedOrder_CostsNoExtraFlushWhenRiskCouldHaveHaltedOrParkedIt()
    {
        var controls = CreateControls();
        await using var queue = CreateQueue();
        await ReplaceOmsAsync(() => CreateOms(new CompositeRiskValidator([new BreachedRule(RiskRuleSeverity.Critical, breached: false)],
            NullLogger<CompositeRiskValidator>.Instance, controls, queue), queue: queue, controls: controls));
        var beforeBroker = -1;
        _gateway.OnSubmit = _ => beforeBroker = _journalFlushes + _auditFlushes;
        _journalFlushes = _auditFlushes = 0;

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeTrue();

        beforeBroker.Should().Be(1);
        (_journalFlushes + _auditFlushes).Should().Be(4);
    }

    [Fact]
    public async Task ValidatorThatCannotAskForTheFlush_FindsTheIntentOnDisk()
    {
        IReadOnlyList<ExecutionJournalEntry>? onDisk = null;
        var validator = RiskValidatorSubstitute.Create();
        validator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            onDisk = await ReplayAsync();
            return RiskValidationResult.Approved();
        });
        await ReplaceOmsAsync(() => CreateOms(validator));

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeTrue();

        onDisk.Should().ContainSingle(entry => entry.OrderId == "order" && entry.Kind == "Intent");
    }

    [Fact]
    public async Task RiskWarningAudit_IsWrittenAfterTheIntent()
    {
        _risk.OnValidate = _ => Task.FromResult(RiskValidationResult.ApprovedWithWarnings("large order"));
        IReadOnlyList<ExecutionJournalEntry>? atFirstAudit = null;
        Wal(_audit).FlushFault = () => atFirstAudit ??= ReplayAsync().GetAwaiter().GetResult();

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeTrue();

        atFirstAudit.Should().ContainSingle(entry => entry.OrderId == "order").Which.Kind.Should().Be("Intent");
    }

    [Fact]
    public async Task PermissionApprovalRequest_IsWrittenAfterTheIntent()
    {
        var runs = new LiveRunOrderAuthority(Account);
        var gateway = Substitute.For<IExecutionGateway, IBrokerageConnectionState>();
        gateway.GatewayId.Returns("test");
        gateway.IsConnected.Returns(true);
        ((IBrokerageConnectionState)gateway).ScopeIdentity.Returns("live:broker");
        var permissions = Substitute.For<IOrderAccountPermissionSource>();
        permissions.GetOverrideScope(Account, gateway).Returns(new AccountPermissionOverrideScope("test", "broker", "live:broker", 1, 1, Account));
        permissions.GetPermissions(Account, "SPY").Returns(new OrderAccountPermissions(DateTimeOffset.UtcNow.AddMinutes(-5), false, false, true, 2, 0m));
        var readiness = Substitute.For<ILiveOrderReadinessGate>();
        readiness.EvaluateAsync(Arg.Any<LiveOrderReadinessRequest>(), Arg.Any<CancellationToken>())
            .Returns(LiveOrderReadinessDecision.Approved("audit://ready"));
        await using var queue = CreateQueue();
        await ReplaceOmsAsync(() => new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: _risk,
            brokerageConfiguration: new BrokerageConfiguration
            {
                Gateway = "test",
                LiveExecutionEnabled = true,
                ReadOnlyVerificationPassed = true,
                PaperLifecycleTestsPassed = true,
                ReplayEvidencePassed = true,
                ProductionRoutingPhaseEnabled = true,
                ValidationGates = new BrokerValidationGateOptions { RequireValidationArtifactsForOrderPlacement = false },
                BrokerFlows = new Dictionary<string, BrokerFlowFlags>(StringComparer.OrdinalIgnoreCase)
                {
                    ["test"] = new() { ReadOnlyDataEnabled = true, PaperOrderFlowEnabled = true, ProductionOrderRoutingEnabled = true }
                }
            },
            liveOrderReadinessGate: readiness, strategyRunAuthority: runs.Source, escalationQueue: queue,
            accountPermissions: permissions, journal: _journal));
        var flushes = WatchJournalFlushes(() => Holds(QueuePath, "unverified"));

        var result = await _oms.SubmitAsync(runs.Command(Order("unverified")));

        result.RequiresApproval.Should().BeTrue(result.ErrorMessage);
        Holds(QueuePath, "unverified").Should().BeTrue();
        flushes[0].Should().BeFalse();
        (await ReplayAsync()).Should().ContainSingle(entry => entry.OrderId == "unverified" && entry.Kind == "Intent");
    }

    [Fact]
    public async Task BrokerRecoveryRecord_IsWrittenAfterTheOpeningCheckpoint()
    {
        var recovery = new FileBrokerageOrderRecoveryStore(RecoveryPath, _gateway.GatewayId);
        await ReplaceOmsAsync(() => new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: _risk,
            recoveryStore: recovery, journal: _journal, instrumentCoverage: _coverage));
        IReadOnlyList<ExecutionJournalEntry>? atDispatchLookup = null;
        // The dispatch record looks up coverage after the recovery record is written and before it is appended.
        _coverage.OnLookupAfterCheckpoint = () =>
        {
            Holds(RecoveryPath, "order").Should().BeTrue();
            // Only the first lookup is before the dispatch record; the market checks look again after it.
            atDispatchLookup ??= ReplayAsync().GetAwaiter().GetResult();
        };

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeTrue();

        atDispatchLookup.Should().NotBeNull();
        atDispatchLookup!.Where(entry => entry.OrderId == "order").Select(entry => entry.Kind).Should().Equal("Intent", "OpeningCheckpoint");
    }

    [Fact]
    public async Task RefusedAmendmentOfAnOrderStillBeingDispatched_IsAuditedAfterTheOrdersRecords()
    {
        IReadOnlyList<ExecutionJournalEntry>? atFirstAudit = null;
        Wal(_audit).FlushFault = () => atFirstAudit ??= ReplayAsync().GetAwaiter().GetResult();
        // The order is listed here, and its dispatch record is not appended yet.
        _coverage.OnLookupAfterCheckpoint = () =>
        {
            _coverage.OnLookupAfterCheckpoint = null;
            _oms.ModifyOrderAsync("order", new OrderModification { NewQuantity = 0m }).GetAwaiter().GetResult()
                .Success.Should().BeFalse();
        };

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeTrue();

        atFirstAudit.Should().NotBeNull();
        atFirstAudit!.Where(entry => entry.OrderId == "order").Select(entry => entry.Kind).Should().Equal("Intent", "OpeningCheckpoint");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAllIncident_NamesAnOrderStillBeingDispatchedOnlyAfterTheOrdersRecords(bool listed)
    {
        await ReplaceOmsAsync(CreateSweepingOms);
        List<bool>? flushes = null;
        KillSwitchSweepResult? sweep = null;
        async Task SweepAsync()
        {
            flushes = WatchJournalFlushes(IncidentNamesTheOrder);
            sweep = await _oms.CancelAllAsync();
            IncidentNamesTheOrder().Should().BeTrue();
        }

        if (listed)
        {
            // The order is in the book here, and its dispatch record is not appended yet.
            _coverage.OnLookupAfterCheckpoint = () =>
            {
                _coverage.OnLookupAfterCheckpoint = null;
                SweepAsync().GetAwaiter().GetResult();
            };
        }
        else
        {
            _risk.OnValidate = _ => WhileDispatchIsUnlistedAsync(SweepAsync);
        }

        await _oms.PlaceOrderAsync(Order("order"));

        sweep!.StillWorking.Should().Contain(failure => failure.OrderId == "order");
        flushes![0].Should().BeFalse("a crash would leave an incident about an order the journal has never heard of");
        (await ReplayAsync()).Should().Contain(entry => entry.OrderId == "order" && entry.Kind == "Intent");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAll_StillFinishesAndKeepsItsIncidentWhenTheJournalCannotBeWritten(bool stalls)
    {
        await ReplaceOmsAsync(CreateSweepingOms);
        using var diskAnswers = new ManualResetEventSlim();
        _risk.OnValidate = _ => WhileDispatchIsUnlistedAsync(async () =>
        {
            FailJournalFlushes(1);
            if (stalls)
                Wal(_journal).FlushFault = () => diskAnswers.Wait(TimeSpan.FromSeconds(30));
            try
            {
                var sweep = await _oms.CancelAllAsync().WaitAsync(TimeSpan.FromSeconds(15));
                sweep.EvidenceRetained.Should().BeTrue();
                IncidentNamesTheOrder().Should().BeTrue();
            }
            finally { diskAnswers.Set(); }
        });

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeTrue("the dispatch flush writes the waiting records again");

        (await ReplayAsync()).Where(entry => entry.OrderId == "order").Select(entry => entry.Kind).Should().ContainInOrder(PreDispatchKinds);
    }

    [Fact]
    public async Task OrderRefusedAfterItsDispatchRecord_HasTheRefusalOnDiskBeforeItsRecoveryRecordSettles()
    {
        var recovery = new FileBrokerageOrderRecoveryStore(RecoveryPath, _gateway.GatewayId);
        await ReplaceOmsAsync(() => new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: _risk,
            recoveryStore: recovery, auditTrail: _audit, journal: _journal, instrumentCoverage: _coverage));
        _gateway.OnSubmit = _ => throw new BrokerageRequestNotSentException("The broker connection is disabled.");
        var settledAtFlush = WatchJournalFlushes(() => recovery.Load().Any(order => order.State.Status == OrderStatus.Rejected));
        IReadOnlyList<ExecutionJournalEntry>? atAudit = null;
        Wal(_audit).FlushFault = () => atAudit ??= ReplayAsync().GetAwaiter().GetResult();

        var result = await _oms.PlaceOrderAsync(Order("order"));

        result.Success.Should().BeFalse();
        result.RequiresOrderReconciliation.Should().BeFalse("nothing was sent");
        settledAtFlush.Should().NotBeEmpty().And.OnlyContain(settled => !settled);
        recovery.Load().Should().ContainSingle(order => order.State.Status == OrderStatus.Rejected);
        atAudit!.Where(entry => entry.OrderId == "order").Select(entry => entry.Kind)
            .Should().Equal("Intent", "OpeningCheckpoint", "Dispatch", "Rejected", "OrderState");
    }

    [Fact]
    public async Task RejectedSessionOrder_IsWrittenAfterTheIntent()
    {
        await using var sessions = CreateSessions(static () => { });
        _risk.OnValidate = _ => Task.FromResult(RiskValidationResult.Rejected("too big"));
        await ReplaceOmsAsync(() => new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: _risk,
            sessionPersistence: sessions, journal: _journal));
        var flushes = WatchJournalFlushes(SessionHoldsTheOrder);

        (await _oms.PlaceOrderAsync(Order("order") with { Metadata = new Dictionary<string, string> { ["sessionId"] = "session" } }))
            .Success.Should().BeFalse();

        SessionHoldsTheOrder().Should().BeTrue();
        flushes[0].Should().BeFalse();
    }

    [Fact]
    public async Task OrderThatChangedWhileItsSessionWasBound_HasItsCheckpointOnDiskBeforeTheSessionRecordsIt()
    {
        await using var paper = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await using var sessions = CreateSessions(() => Orders(_oms).AddOrUpdate("order",
            _ => throw new InvalidOperationException("The order is registered before its session is reserved."),
            (_, state) => state with { Status = OrderStatus.Rejected }));
        await ReplaceOmsAsync(() => new OrderManagementSystem(paper, NullLogger<OrderManagementSystem>.Instance, riskValidator: _risk,
            portfolioState: new PaperTradingPortfolio(1_000m), sessionPersistence: sessions, journal: _journal)
        {
            BindNativePaperSessions = true
        });
        var flushes = WatchJournalFlushes(SessionHoldsTheOrder);

        (await _oms.SubmitAsync(Ticket(Order("order")))).Success.Should().BeFalse();

        SessionHoldsTheOrder().Should().BeTrue();
        flushes.Take(2).Should().Equal([false, false], "the ticket's intent and then its opening checkpoint come first");
        (await ReplayAsync()).Where(entry => entry.OrderId == "order").Select(entry => entry.Kind)
            .Should().StartWith(["Intent", "OpeningCheckpoint"]);
    }

    [Fact]
    public async Task OperatorTicketThatFillsAtOnce_CostsFiveFlushes_TwoOfThemBeforeTheBrokerCall()
    {
        await using var paper = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance,
            options: new PaperTradingGatewayOptions { AllowScaffoldMarketFills = true });
        await ReplaceOmsAsync(() => CreateOms(paper, coverage: null));
        var onDiskAtFlush = new List<string>();
        Wal(_journal).FlushFault = () => onDiskAtFlush.Add(string.Join(",", ReplayAsync().GetAwaiter().GetResult()
            .Where(entry => entry.OrderId == "ticket").Select(entry => entry.Kind)));
        _auditFlushes = 0;

        var result = await _oms.SubmitAsync(Ticket(Order("ticket") with { Type = OrderType.Market, LimitPrice = null }));

        result.OrderState!.Status.Should().Be(OrderStatus.Filled, result.ErrorMessage);
        // What is on disk as each flush starts. The gateway is called between the second and the third.
        onDiskAtFlush.Should().Equal("", "Intent", "Intent,OpeningCheckpoint,Dispatch", "Intent,OpeningCheckpoint,Dispatch,Fill");
        _auditFlushes.Should().Be(1);
    }

    private async Task ReplaceOmsAsync(Func<OrderManagementSystem> create)
    {
        await _oms.DisposeAsync();
        _oms = create();
        await _oms.StartAsync();
    }

    private OrderManagementSystem CreateOms(IRiskValidator risk, RiskEscalationQueueService? queue = null,
        ExecutionOperatorControlService? controls = null) =>
        new(_gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: risk, operatorControls: controls,
            auditTrail: _audit, escalationQueue: queue, journal: _journal, instrumentCoverage: _coverage);

    private OrderManagementSystem CreateSweepingOms() =>
        new(_gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: _risk, auditTrail: _audit, journal: _journal,
            instrumentCoverage: _coverage, options: new OrderManagementSystemOptions { CancelAllInFlightSettleTimeout = TimeSpan.FromMilliseconds(50) });

    // A dispatch is announced to sweeps just before its order joins the book. Nothing can be hooked in
    // between, so this announces it during risk validation, when the same records are waiting.
    private async Task<RiskValidationResult> WhileDispatchIsUnlistedAsync(Func<Task> action)
    {
        var registry = (OrderDispatchRegistry)typeof(OrderManagementSystem)
            .GetField("_dispatchRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_oms)!;
        using var dispatch = registry.CreateLease();
        dispatch.Begin("order");
        await action();
        return RiskValidationResult.Approved();
    }

    private bool IncidentNamesTheOrder() =>
        Directory.EnumerateFiles(Path.Combine(_root, "audit", "wal"), "*.wal").Any(path => Holds(path, "local:order"));

    private ExecutionOperatorControlService CreateControls() =>
        new(new ExecutionOperatorControlOptions(Path.GetDirectoryName(ControlsPath)!), NullLogger<ExecutionOperatorControlService>.Instance);

    private RiskEscalationQueueService CreateQueue() =>
        new(NullLogger<RiskEscalationQueueService>.Instance, options: new RiskEscalationQueueOptions(QueuePath));

    private PaperSessionPersistenceService CreateSessions(Action onAccountLookup) =>
        new(NullLogger<PaperSessionPersistenceService>.Instance,
            new JsonlFilePaperSessionStore(SessionsPath, NullLogger<JsonlFilePaperSessionStore>.Instance),
            resolveAccountCurrency: (_, _) =>
            {
                onAccountLookup();
                return Task.FromResult<string?>("USD");
            });

    private bool SessionHoldsTheOrder() => Directory.Exists(SessionsPath)
        && Directory.EnumerateFiles(SessionsPath, "*", SearchOption.AllDirectories).Any(path => Holds(path, "\"order\""));

    // As each journal flush starts: whether the other store already names the order.
    private List<bool> WatchJournalFlushes(Func<bool> otherStoreHoldsTheOrder)
    {
        var flushes = new List<bool>();
        Wal(_journal).FlushFault = () => flushes.Add(otherStoreHoldsTheOrder());
        return flushes;
    }

    // Not a substitute: that would intercept every overload, and the risk engine may call any of them.
    private sealed class HookTripHandler(Func<Task> onTrip) : ICircuitBreakerTripHandler
    {
        public Task OnCircuitBreakerTrippedAsync(string reason, string trippedBy, CancellationToken ct) => onTrip();
    }

    private static bool Holds(string path, string text)
    {
        if (!File.Exists(path))
            return false;
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd().Contains(text, StringComparison.Ordinal);
    }

    private static OrderStateTable Orders(OrderManagementSystem oms) =>
        (OrderStateTable)typeof(OrderManagementSystem).GetField("_orders", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(oms)!;

    private static OrderSubmitCommand Ticket(OrderRequest order) => new(order, OrderSubmissionAuthority.ForOperatorTicket("ops",
        new ExecutionAccountGrant(Account, "ops", ExecutionAccountGrantSources.HttpPrincipal, DateTimeOffset.UtcNow), "corr"));

    private sealed class BreachedRule(RiskRuleSeverity severity, bool breached = true) : IRiskRule
    {
        public string RuleName => "test-limit";
        public RiskRuleSeverity Severity => severity;

        public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default) =>
            Task.FromResult(breached ? RiskValidationResult.Rejected($"order {request.ClientOrderId} breached the limit") : RiskValidationResult.Approved());
    }
}
