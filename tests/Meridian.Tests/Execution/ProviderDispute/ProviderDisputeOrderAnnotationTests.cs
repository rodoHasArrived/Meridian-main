using FluentAssertions;
using Meridian.Contracts.DataQuality;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution.ProviderDispute;

/// <summary>
/// The order path records (never enforces) live provider disagreement at dispatch: the annotation is
/// retained on the Dispatch journal entry, projected on the order read model and copied to the
/// submission audit, and the order's outcome is the same with or without it.
/// </summary>
public sealed class ProviderDisputeOrderAnnotationTests : IDisposable
{
    private static readonly Guid Account = Guid.Parse("6f1d2c3b-4a59-4e87-9a0b-1c2d3e4f5a6b");
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-01T15:30:00Z");
    private const string PaperScope = "local-paper:paper";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "provider-dispute-orders", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static ProviderDisagreementEvidence Dispute(string symbol) => new(
        symbol, "Price", "alpaca", "polygon", 125.5m, 0.5, "Equity", At.AddSeconds(-3), At, 60, 2);

    [Fact]
    public async Task SymbolInDispute_AnnotatesDispatchJournal_OrderReadModel_AndSubmissionAudit()
    {
        var source = new RecordingSource(symbol => Dispute(symbol));

        var (result, order, audit) = await PlaceAsync("dispute-1", source);

        result.Success.Should().BeTrue();
        source.Queries.Should().ContainSingle().Which.Should().Be("SPY");
        var dispatch = order.Events.Should().ContainSingle(entry => entry.Kind == "Dispatch").Subject;
        dispatch.ProviderDispute.Should().BeEquivalentTo(Dispute("SPY"));
        order.ProviderDispute.Should().BeEquivalentTo(Dispute("SPY"));
        order.Events.Where(entry => entry.Kind != "Dispatch").Should().OnlyContain(entry => entry.ProviderDispute == null);

        var submitted = audit.Should().ContainSingle(entry => entry.Action == "OrderSubmitted").Subject;
        submitted.Metadata.Should().NotBeNull();
        submitted.Metadata!["providerDispute.providers"].Should().Be("alpaca/polygon");
        submitted.Metadata["providerDispute.field"].Should().Be("Price");
        submitted.Metadata["providerDispute.magnitudeBps"].Should().Be("125.5");
        submitted.Metadata["providerDispute.tolerancePercent"].Should().Be("0.5");
        submitted.Metadata["providerDispute.observedAtUtc"].Should().Be("2026-12-01T15:29:57.0000000+00:00");
        submitted.Metadata["providerDispute.assetClass"].Should().Be("Equity");
    }

    [Fact]
    public async Task SymbolNotInDispute_RecordsNoAnnotation()
    {
        var (result, order, audit) = await PlaceAsync("calm-1", new RecordingSource(_ => null));

        result.Success.Should().BeTrue();
        order.ProviderDispute.Should().BeNull();
        order.ProviderDisputeMonitored.Should().BeTrue("a source was consulted, so no annotation means no dispute recorded");
        order.Events.Should().OnlyContain(entry => entry.ProviderDispute == null);
        audit.Single(entry => entry.Action == "OrderSubmitted").Metadata!.Keys
            .Should().NotContain(key => key.StartsWith("providerDispute.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoConfiguredSource_RecordsTheDispatchAsNotMonitored()
    {
        var (result, order, _) = await PlaceAsync("unmonitored-1", source: null);

        result.Success.Should().BeTrue();
        order.ProviderDispute.Should().BeNull();
        order.ProviderDisputeMonitored.Should().BeFalse("without a source, a missing annotation is not evidence of calm data");
        order.Events.Single(entry => entry.Kind == "Dispatch").ProviderDisputeMonitored.Should().BeFalse();
        order.Events.Where(entry => entry.Kind != "Dispatch").Should().OnlyContain(entry => entry.ProviderDisputeMonitored == null);
    }

    [Fact]
    public async Task ReplacementSend_IsAnnotatedOnItsReplaceIntent_AndOnTheModificationAudit()
    {
        var source = new RecordingSource(symbol => Dispute(symbol));
        var root = Path.Combine(_root, "replace-1");
        await using var journal = new ExecutionJournal(Path.Combine(root, "journal"))
        { OpeningEvidenceSource = (_, _) => new(true, true, At, "test opening evidence") };
        await using var audit = new ExecutionAuditTrailService(Path.Combine(root, "audit"), NullLogger<ExecutionAuditTrailService>.Instance);
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("paper");
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(EmptyReports());
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => WorkingReport(callInfo.ArgAt<OrderRequest>(0).ClientOrderId!, ExecutionReportType.New));
        gateway.ModifyOrderAsync(Arg.Any<string>(), Arg.Any<OrderModification>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => WorkingReport(callInfo.ArgAt<string>(0), ExecutionReportType.Modified));
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            auditTrail: audit, journal: journal, providerDisagreements: source))
        {
            await oms.StartAsync();
            (await oms.PlaceOrderAsync(new OrderRequest
            {
                ClientOrderId = "replace-1",
                FundAccountId = Account,
                Symbol = "SPY",
                Side = OrderSide.Buy,
                Type = OrderType.Limit,
                Quantity = 10m,
                LimitPrice = 600m
            })).Success.Should().BeTrue();

            var modified = await oms.ModifyOrderAsync("replace-1", new OrderModification { NewLimitPrice = 599m });
            modified.Success.Should().BeTrue(modified.ErrorMessage);
        }

        source.Queries.Should().Equal("SPY", "SPY");
        var order = (await journal.OrdersAsync(Account, scope: PaperScope, orderId: "replace-1")).Should().ContainSingle().Subject;
        var replace = order.Events.Should().ContainSingle(entry => entry.Kind == "ReplaceIntent").Subject;
        replace.ProviderDispute.Should().BeEquivalentTo(Dispute("SPY"));
        replace.ProviderDisputeMonitored.Should().BeTrue();
        var modifiedAudit = (await audit.GetAllAsync()).Should().ContainSingle(entry => entry.Action == "OrderModified").Subject;
        modifiedAudit.Metadata!["providerDispute.providers"].Should().Be("alpaca/polygon");
        modifiedAudit.Metadata["providerDispute.magnitudeBps"].Should().Be("125.5");
    }

    [Fact]
    public async Task FailingSource_NeverAffectsTheOrder()
    {
        var (result, order, _) = await PlaceAsync("failing-1",
            new RecordingSource(_ => throw new InvalidOperationException("quality monitor unavailable")));

        result.Success.Should().BeTrue();
        result.OrderState!.Status.Should().Be(OrderStatus.Filled);
        order.ProviderDispute.Should().BeNull();
        order.ProviderDisputeMonitored.Should().BeFalse("a lookup that threw is not a calm answer");
        order.Events.Single(entry => entry.Kind == "Dispatch").ProviderDisputeMonitored.Should().BeFalse();
    }

    [Fact]
    public async Task SourceThatSwallowsItsOwnFailure_IsRecordedAsNotMonitored_NotAsNoDispute()
    {
        // The real monitor returns null from GetDisagreement when its resolver throws; only the lookup
        // result can say the null was not an answer.
        var storeRoot = Path.Combine(_root, "swallowing-store");
        await using var store = new Meridian.DataIntegration.Monitoring.DataQuality.JsonlProviderDiscrepancyStore(
            storeRoot, new() { Enabled = false });
        store.Record(ProviderDiscrepancyRetentionTests.Record(DateTimeOffset.UtcNow, 3m));
        var monitor = new Meridian.DataIntegration.Monitoring.DataQuality.ProviderDisagreementMonitor(
            store, _ => throw new InvalidOperationException("symbol registry down"));

        var (result, order, audit) = await PlaceAsync("swallowed-1", monitor);

        result.Success.Should().BeTrue();
        order.ProviderDispute.Should().BeNull();
        order.ProviderDisputeMonitored.Should().BeFalse();
        audit.Single(entry => entry.Action == "OrderSubmitted").Metadata!.Keys
            .Should().NotContain(key => key.StartsWith("providerDispute.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplacementSentAndRejectedByTheBroker_CarriesTheDisputeOnItsRejectionAudit()
    {
        var source = new RecordingSource(symbol => Dispute(symbol));
        var root = Path.Combine(_root, "replace-rejected-1");
        await using var journal = new ExecutionJournal(Path.Combine(root, "journal"))
        { OpeningEvidenceSource = (_, _) => new(true, true, At, "test opening evidence") };
        await using var audit = new ExecutionAuditTrailService(Path.Combine(root, "audit"), NullLogger<ExecutionAuditTrailService>.Instance);
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("paper");
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(EmptyReports());
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => WorkingReport(callInfo.ArgAt<OrderRequest>(0).ClientOrderId!, ExecutionReportType.New));
        gateway.ModifyOrderAsync(Arg.Any<string>(), Arg.Any<OrderModification>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => WorkingReport(callInfo.ArgAt<string>(0), ExecutionReportType.ModificationRejected) with
            {
                RejectReason = "price outside band"
            });
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            auditTrail: audit, journal: journal, providerDisagreements: source))
        {
            await oms.StartAsync();
            (await oms.PlaceOrderAsync(new OrderRequest
            {
                ClientOrderId = "replace-rejected-1",
                FundAccountId = Account,
                Symbol = "SPY",
                Side = OrderSide.Buy,
                Type = OrderType.Limit,
                Quantity = 10m,
                LimitPrice = 600m
            })).Success.Should().BeTrue();

            (await oms.ModifyOrderAsync("replace-rejected-1", new OrderModification { NewLimitPrice = 599m })).Success.Should().BeFalse();
        }

        var rejected = (await audit.GetAllAsync()).Should().ContainSingle(entry => entry.Action == "OrderModifyRejected").Subject;
        rejected.Metadata!["providerDispute.providers"].Should().Be("alpaca/polygon");
        rejected.Metadata["providerDispute.magnitudeBps"].Should().Be("125.5");
    }

    [Fact]
    public async Task OrderOutcome_IsIdenticalWithAndWithoutADispute()
    {
        var (plain, plainOrder, _) = await PlaceAsync("regression-a", source: null);
        var (annotated, annotatedOrder, _) = await PlaceAsync("regression-b", new RecordingSource(symbol => Dispute(symbol)));

        annotated.Success.Should().Be(plain.Success);
        annotated.RequiresApproval.Should().Be(plain.RequiresApproval);
        annotated.ErrorMessage.Should().Be(plain.ErrorMessage);
        annotated.OrderState!.Status.Should().Be(plain.OrderState!.Status);
        annotated.OrderState.FilledQuantity.Should().Be(plain.OrderState.FilledQuantity);
        annotated.OrderState.AverageFillPrice.Should().Be(plain.OrderState.AverageFillPrice);
        annotatedOrder.Status.Should().Be(plainOrder.Status);
        annotatedOrder.Events.Select(entry => entry.Kind).Should().Equal(plainOrder.Events.Select(entry => entry.Kind));
        plainOrder.ProviderDispute.Should().BeNull();
        annotatedOrder.ProviderDispute.Should().NotBeNull();
    }

    [Fact]
    public async Task OrderRefusedBeforeDispatch_IsNeverQueried_OrAnnotated()
    {
        var source = new RecordingSource(symbol => Dispute(symbol));
        var risk = Substitute.For<IRiskValidator>();
        var rejection = RiskValidationResult.Rejected("limit breached");
        risk.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(rejection);
        risk.ValidateResolvedOrderAsync(Arg.Any<GatewayResolvedOrder>(), Arg.Any<CancellationToken>()).Returns(rejection);

        var (result, order, audit) = await PlaceAsync("refused-1", source, risk);

        result.Success.Should().BeFalse();
        source.Queries.Should().BeEmpty("the annotation is recorded at dispatch only");
        order.Events.Should().NotContain(entry => entry.Kind == "Dispatch");
        order.ProviderDispute.Should().BeNull();
        audit.SelectMany(entry => entry.Metadata?.Keys ?? [])
            .Should().NotContain(key => key.StartsWith("providerDispute.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Annotation_SurvivesJournalReplay()
    {
        await PlaceAsync("replay-1", new RecordingSource(symbol => Dispute(symbol)));

        await using var replay = new ExecutionJournal(Path.Combine(_root, "replay-1", "journal"));
        var order = (await replay.OrdersAsync(Account, scope: PaperScope, orderId: "replay-1")).Should().ContainSingle().Subject;

        order.ProviderDispute.Should().BeEquivalentTo(Dispute("SPY"));
    }

    private async Task<(OrderResult Result, JournalOrder Order, IReadOnlyList<ExecutionAuditEntry> Audit)> PlaceAsync(
        string orderId, IProviderDisagreementSource? source, IRiskValidator? risk = null)
    {
        var root = Path.Combine(_root, orderId);
        OrderResult result;
        await using (var journal = new ExecutionJournal(Path.Combine(root, "journal"))
        { OpeningEvidenceSource = (_, _) => new(true, true, At, "test opening evidence") })
        await using (var audit = new ExecutionAuditTrailService(Path.Combine(root, "audit"), NullLogger<ExecutionAuditTrailService>.Instance))
        {
            var gateway = Substitute.For<IExecutionGateway>();
            gateway.GatewayId.Returns("paper");
            gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(EmptyReports());
            gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => FillReport(callInfo.ArgAt<OrderRequest>(0)));
            await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                riskValidator: risk, auditTrail: audit, journal: journal, providerDisagreements: source))
            {
                await oms.StartAsync();
                result = await oms.PlaceOrderAsync(new OrderRequest
                {
                    ClientOrderId = orderId,
                    FundAccountId = Account,
                    Symbol = "SPY",
                    Side = OrderSide.Buy,
                    Type = OrderType.Limit,
                    Quantity = 10m,
                    LimitPrice = 600m
                });
            }

            var order = (await journal.OrdersAsync(Account, scope: PaperScope, orderId: orderId)).Should().ContainSingle().Subject;
            return (result, order, await audit.GetAllAsync());
        }
    }

    private static ExecutionReport FillReport(OrderRequest request) => new()
    {
        OrderId = request.ClientOrderId!,
        ClientOrderId = request.ClientOrderId,
        Symbol = request.Symbol,
        Side = request.Side,
        ReportType = ExecutionReportType.Fill,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = request.Quantity,
        FilledQuantity = request.Quantity,
        FillPrice = 600m,
        Commission = 0m,
        Fees = 0m,
        Timestamp = At
    };

    private static ExecutionReport WorkingReport(string orderId, ExecutionReportType type) => new()
    {
        OrderId = orderId,
        ClientOrderId = orderId,
        Symbol = "SPY",
        Side = OrderSide.Buy,
        ReportType = type,
        OrderStatus = OrderStatus.Accepted,
        OrderQuantity = 10m,
        Timestamp = At
    };

    private static async IAsyncEnumerable<ExecutionReport> EmptyReports()
    {
        await Task.CompletedTask;
        yield break;
    }

    private sealed class RecordingSource(Func<string, ProviderDisagreementEvidence?> answer) : IProviderDisagreementSource
    {
        public List<string> Queries { get; } = [];

        public ProviderDisagreementEvidence? GetDisagreement(string symbol, DateTimeOffset asOf)
        {
            Queries.Add(symbol);
            return answer(symbol);
        }
    }
}
