using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// What is on disk at each boundary of a submission. A crash is simulated by copying the log files as
/// they are at that moment, without the writer's buffers, and replaying the copy.
/// </summary>
public sealed partial class OrderJournalDurabilityTests : IAsyncLifetime
{
    private static readonly string[] PreDispatchKinds = ["Intent", "OpeningCheckpoint", "Dispatch"];
    private static readonly Guid Account = Guid.Parse("4a1f5b7e-0c4d-4a57-9f0e-6d1b2c3d4e5f");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "order-journal-durability", Guid.NewGuid().ToString("N"));
    private readonly SnapshotGateway _gateway = new();
    private readonly HookValidator _risk = new();
    private readonly SnapshotPublisher _publisher = new();
    private readonly HookCoverage _coverage = new();
    private ExecutionJournal _journal = null!;
    private ExecutionAuditTrailService _audit = null!;
    private OrderManagementSystem _oms = null!;
    private int _journalFlushes;
    private int _auditFlushes;

    public async Task InitializeAsync()
    {
        _journal = new ExecutionJournal(JournalRoot)
        {
            // Read once, while the opening checkpoint is appended.
            OpeningEvidenceSource = (_, _) =>
            {
                _coverage.CheckpointReached = true;
                return new(true, true, DateTimeOffset.UtcNow, "test");
            }
        };
        _audit = new ExecutionAuditTrailService(Path.Combine(_root, "audit"), NullLogger<ExecutionAuditTrailService>.Instance);
        // The WAL's I/O seam runs once per device flush of a segment.
        Wal(_journal).FlushFault = () => Interlocked.Increment(ref _journalFlushes);
        Wal(_audit).FlushFault = () => Interlocked.Increment(ref _auditFlushes);
        _oms = CreateOms(_gateway, coverage: _coverage);
        await _oms.StartAsync();
    }

    public async Task DisposeAsync()
    {
        Wal(_journal).FlushFault = null;
        await _oms.DisposeAsync();
        await _audit.DisposeAsync();
        await _journal.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AcceptedPaperFill_CostsFourFlushes_OneOfThemBeforeTheBrokerCall()
    {
        var beforeBroker = new List<int>();
        _gateway.OnSubmit = _ => beforeBroker.Add(_journalFlushes + _auditFlushes);

        for (var index = 0; index < 3; index++)
        {
            _journalFlushes = _auditFlushes = 0;
            (await _oms.PlaceOrderAsync(Order($"order-{index}"))).Success.Should().BeTrue();

            _journalFlushes.Should().Be(3, "dispatch, the fill report, and the final state");
            _auditFlushes.Should().Be(1);
        }

        beforeBroker.Should().Equal(1, 1, 1);
    }

    [Fact]
    public async Task EveryOrderTheGatewaySees_HasItsPreDispatchRecordsOnDiskAtThatMoment()
    {
        var onDisk = new ConcurrentDictionary<string, string[]>();
        _gateway.OnSubmitAsync = async request =>
            onDisk[request.ClientOrderId!] = (await ReplayAsync())
                .Where(entry => entry.OrderId == request.ClientOrderId).Select(entry => entry.Kind).ToArray();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => _oms.PlaceOrderAsync(Order($"order-{index}"))));

        results.Should().OnlyContain(result => result.Success);
        onDisk.Should().HaveCount(12);
        foreach (var kinds in onDisk.Values)
            kinds.Should().Equal(PreDispatchKinds);
        (await ReplayAsync()).Should().Contain(entry => entry.Kind == "OpeningEvidence");
    }

    [Fact]
    public async Task BeforeDispatch_WaitingRecordsAreNeitherOnDiskNorReadable()
    {
        IReadOnlyList<ExecutionJournalEntry>? onDisk = null, readable = null;
        _risk.OnValidate = async _ =>
        {
            onDisk = await ReplayAsync();
            readable = await _journal.ReadAsync();
            return RiskValidationResult.Approved();
        };

        (await _oms.PlaceOrderAsync(Order("order"))).Success.Should().BeTrue();

        onDisk.Should().BeEmpty("a crash here loses an order nobody has been told about and no broker has seen");
        readable.Should().BeEmpty("a reader must not act on a record a crash can still take back");
        (await _journal.ReadAsync()).Select(entry => entry.Kind).Should().ContainInOrder(PreDispatchKinds);
    }

    [Fact]
    public async Task AfterAcknowledgement_ReportIsOnDiskBeforeHandoff_AndStateAndAuditBeforeReturn()
    {
        IReadOnlyList<ExecutionJournalEntry>? atHandoff = null;
        _publisher.OnPublish = () => atHandoff = ReplayAsync().GetAwaiter().GetResult();

        var result = await _oms.PlaceOrderAsync(Order("order"));

        result.Success.Should().BeTrue();
        atHandoff.Should().Contain(entry => entry.Report != null && entry.OrderId == "order");
        atHandoff.Should().NotContain(entry => entry.State != null);
        (await ReplayAsync()).Should().Contain(entry => entry.State != null && entry.State.Status == OrderStatus.Filled);
        await using var audit = new ExecutionAuditTrailService(await CopyAsync(Path.Combine(_root, "audit", "wal"), "wal"),
            NullLogger<ExecutionAuditTrailService>.Instance);
        (await audit.GetAllAsync()).Should().ContainSingle(entry => entry.Action == "OrderSubmitted" && entry.OrderId == "order");
    }

    [Fact]
    public async Task FlushFailureAtDispatch_StopsTheOrderBeforeTheGateway_AndKeepsTheJournalConsistent()
    {
        FailJournalFlushes(1);

        var failed = await _oms.PlaceOrderAsync(Order("failed"));

        failed.Success.Should().BeFalse();
        failed.RequiresOrderReconciliation.Should().BeFalse("nothing was sent");
        _gateway.Seen.Should().BeEmpty();
        (await ReplayAsync()).Where(entry => entry.OrderId == "failed").Select(entry => entry.Kind)
            .Should().Equal("Intent", "OpeningCheckpoint");

        (await _oms.PlaceOrderAsync(Order("next"))).Success.Should().BeTrue();
        _gateway.Seen.Should().Equal("next");
        // The rebuilt segment may repeat a record; replay removes the duplicate, memory never had one.
        (await ReplayAsync()).Select(entry => entry.EventId).Should().Equal((await _journal.ReadAsync()).Select(entry => entry.EventId));
    }

    [Fact]
    public async Task FlushFailureThatPersists_KeepsTheCallersOutcomeAndClosesAdmission()
    {
        _risk.OnValidate = _ => throw new InvalidOperationException("risk is down");
        FailJournalFlushes(int.MaxValue);

        await FluentActions.Awaiting(() => _oms.PlaceOrderAsync(Order("failed")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("risk is down");
        Wal(_journal).FlushFault = null;
        _risk.OnValidate = null;

        await FluentActions.Awaiting(() => _oms.PlaceOrderAsync(Order("next"))).Should().ThrowAsync<InvalidOperationException>();
        _gateway.Seen.Should().BeEmpty();
        // Shutdown reports the failure again, as it does for every retained-evidence failure.
        await FluentActions.Awaiting(async () => await _oms.DisposeAsync()).Should().ThrowAsync<IOException>();
        _oms = CreateOms(_gateway, coverage: _coverage);
    }

    public enum Exit
    {
        PreflightRefusal,
        RiskRefusal,
        RiskException,
        CancelledDuringRisk,
        CancelledBeforeDispatch,
        Duplicate
    }

    [Theory]
    [InlineData(Exit.PreflightRefusal)]
    [InlineData(Exit.RiskRefusal)]
    [InlineData(Exit.RiskException)]
    [InlineData(Exit.CancelledDuringRisk)]
    [InlineData(Exit.CancelledBeforeDispatch)]
    [InlineData(Exit.Duplicate)]
    public async Task EveryOtherExit_LeavesItsRecordsOnDisk(Exit exit)
    {
        using var cancellation = new CancellationTokenSource();
        var order = Order("order");
        var expected = "Rejected";
        switch (exit)
        {
            case Exit.PreflightRefusal:
                order = order with { LimitPrice = null };
                break;
            case Exit.RiskRefusal:
                _risk.OnValidate = _ => Task.FromResult(RiskValidationResult.Rejected("too big"));
                break;
            case Exit.RiskException:
                _risk.OnValidate = _ => throw new IOException("risk is down");
                expected = "Intent";
                break;
            case Exit.CancelledDuringRisk:
                _risk.OnValidate = _ =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                };
                expected = "Intent";
                break;
            case Exit.CancelledBeforeDispatch:
                // The dispatch record looks up coverage before it is appended, with the other two waiting.
                _coverage.OnLookupAfterCheckpoint = () =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                };
                expected = "OpeningCheckpoint";
                break;
            case Exit.Duplicate:
                _gateway.Working = true;
                (await _oms.PlaceOrderAsync(order)).Success.Should().BeTrue();
                expected = "DuplicateSubmission";
                break;
        }

        var before = (await ReplayAsync()).Count;
        try
        { (await _oms.PlaceOrderAsync(order, cancellation.Token)).Success.Should().BeFalse(); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }

        (await ReplayAsync()).Skip(before).Select(entry => entry.Kind).Should().Contain(expected);
        _gateway.Seen.Should().HaveCount(exit == Exit.Duplicate ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IntentThatClaimsAnOrder_IsOnDiskBeforeRiskValidation(bool operatorTicket)
    {
        await _oms.DisposeAsync();
        await using var paper = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        _oms = CreateOms(paper, coverage: null);
        await _oms.StartAsync();
        string[]? onDisk = null;
        _risk.OnValidate = async _ =>
        {
            onDisk = (await ReplayAsync()).Select(entry => entry.Kind).ToArray();
            return RiskValidationResult.Rejected("stop here");
        };

        if (operatorTicket)
            await _oms.SubmitAsync(Ticket(Order("ticket")));
        else
            await _oms.PlaceOrderAsync(Order("release") with
            {
                Metadata = new Dictionary<string, string> { [RiskEscalationQueueService.ApprovalMetadataKey] = "approval" }
            });

        onDisk.Should().Equal("Intent");
    }

    [Fact]
    public async Task PaperRestart_OnlyLocalSimulatorCanInterruptAndAWriteFailureBlocksNewOrders()
    {
        await _oms.DisposeAsync();
        await using var paper = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        _oms = CreateOms(paper, coverage: null);
        await _oms.StartAsync();
        (await _oms.PlaceOrderAsync(Order("resting"))).OrderState!.Status.Should().Be(OrderStatus.Accepted);

        var root = await CopyAsync(JournalRoot);
        await using (var journal = new ExecutionJournal(root))
        {
            // The same gateway ID or execution mode is insufficient evidence of an in-process book.
            await using (var other = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance, journal: journal))
                await other.StartAsync();
            (await journal.ReadAsync(Account)).Should().NotContain(e => e.Kind == "PaperOrderInterrupted");

            await using var next = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
            await using var restarted = new OrderManagementSystem(next, NullLogger<OrderManagementSystem>.Instance, journal: journal);
            Wal(journal).FlushFault = () => throw new IOException("Injected interruption retention failure");
            try
            {
                await FluentActions.Awaiting(() => restarted.StartAsync()).Should().ThrowAsync<IOException>();
                await FluentActions.Awaiting(() => restarted.PlaceOrderAsync(Order("next"))).Should().ThrowAsync<InvalidOperationException>();
            }
            finally
            {
                Wal(journal).FlushFault = null;
            }
        }

        await using var recovered = new ExecutionJournal(root);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await using var retry = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, journal: recovered);
        await retry.StartAsync();
        var evidence = await recovered.ReadAsync(Account);
        evidence.Should().ContainSingle(e => e.Kind == "PaperOrderInterrupted");
        evidence.Should().ContainSingle(e => e.Kind == "Dispatch");
        evidence.Should().NotContain(e => e.OrderId == "next");
    }

    private string JournalRoot => Path.Combine(_root, "journal");

    private OrderManagementSystem CreateOms(IExecutionGateway gateway, IOrderInstrumentCoverageSource? coverage) =>
        new(gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: _risk, auditTrail: _audit,
            tradeEventPublisher: _publisher, journal: _journal, instrumentCoverage: coverage);

    private void FailJournalFlushes(int count) => Wal(_journal).FlushFault = () =>
    {
        if (count-- > 0)
            throw new IOException("Injected: no space left on device");
    };

    private static WriteAheadLog Wal(object owner) =>
        (WriteAheadLog)owner.GetType().GetField("_wal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private async Task<IReadOnlyList<ExecutionJournalEntry>> ReplayAsync()
    {
        await using var replay = new ExecutionJournal(await CopyAsync(JournalRoot).ConfigureAwait(false));
        return await replay.ReadAsync().ConfigureAwait(false);
    }

    private async Task<string> CopyAsync(string source, string? subdirectory = null)
    {
        var copy = Path.Combine(_root, "crash", Guid.NewGuid().ToString("N"));
        var target = subdirectory is null ? copy : Path.Combine(copy, subdirectory);
        Directory.CreateDirectory(target);
        foreach (var segment in Directory.GetFiles(source, "*.wal"))
        {
            await using var input = new FileStream(segment, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await using var output = File.Create(Path.Combine(target, Path.GetFileName(segment)));
            await input.CopyToAsync(output).ConfigureAwait(false);
        }

        return copy;
    }

    private static OrderRequest Order(string id) => new()
    {
        ClientOrderId = id,
        FundAccountId = Account,
        Symbol = "SPY",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 1m,
        LimitPrice = 100m
    };

    // Stands in for a validator that writes nothing durable, so it never asks for the flush.
    private sealed class HookValidator : ISubmissionRetainingRiskValidator
    {
        public Func<OrderRequest, Task<RiskValidationResult>>? OnValidate { get; set; }

        public Task<RiskValidationResult> ValidateResolvedOrderAsync(
            GatewayResolvedOrder order, Func<CancellationToken, Task> retainSubmission, CancellationToken ct = default) =>
            ValidateOrderAsync(order.ToRiskRequest(), ct);

        public Task<RiskValidationResult> ValidateOrderAsync(OrderRequest request, CancellationToken ct = default) =>
            OnValidate?.Invoke(request) ?? Task.FromResult(RiskValidationResult.Approved());
    }

    private sealed class HookCoverage : IOrderInstrumentCoverageSource
    {
        public bool CheckpointReached { get; set; }
        public Action? OnLookupAfterCheckpoint { get; set; }

        public Task<bool> IsUsdEquityAsync(OrderRequest request, CancellationToken ct)
        {
            if (CheckpointReached)
                OnLookupAfterCheckpoint?.Invoke();
            return Task.FromResult(false);
        }
    }

    private sealed class SnapshotPublisher : ITradeEventPublisher
    {
        public Action? OnPublish { get; set; }
        public void Publish(TradeExecutedEvent tradeEvent) => OnPublish?.Invoke();
    }

    private sealed class SnapshotGateway : IExecutionGateway
    {
        public Action<OrderRequest>? OnSubmit { get; set; }
        public Func<OrderRequest, Task>? OnSubmitAsync { get; set; }
        public bool Working { get; set; }
        public ConcurrentQueue<string> Seen { get; } = new();
        public string GatewayId => "paper";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            Seen.Enqueue(request.ClientOrderId!);
            OnSubmit?.Invoke(request);
            if (OnSubmitAsync is { } hook)
                await hook(request);
            return new ExecutionReport
            {
                OrderId = request.ClientOrderId!,
                ClientOrderId = request.ClientOrderId,
                Symbol = request.Symbol,
                Side = request.Side,
                ReportType = Working ? ExecutionReportType.New : ExecutionReportType.Fill,
                OrderStatus = Working ? OrderStatus.Accepted : OrderStatus.Filled,
                OrderQuantity = request.Quantity,
                FilledQuantity = Working ? 0m : request.Quantity,
                FillPrice = Working ? null : 100m,
                Commission = 0m,
                Fees = 0m,
                Timestamp = DateTimeOffset.UtcNow
            };
        }

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
