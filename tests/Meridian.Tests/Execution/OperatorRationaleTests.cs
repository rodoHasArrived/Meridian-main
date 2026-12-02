using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The reason an operator gives with a manual order (#3885) is read from order metadata, retained
/// with the request and projected by the execution journal for approvers and audit. The failure
/// modes under guard: a reason lost because the client cased the key differently, whitespace
/// recorded as a reason, and a reason that does not survive a journal replay after restart.
/// </summary>
public sealed class OperatorRationaleTests
{
    private static readonly Guid Account = Guid.Parse("4b2e8f61-0c3d-4a97-b15e-9d7a2c6e0f38");
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-01T15:30:00Z");
    private const string PaperScope = "local-paper:paper";

    [Fact]
    public void ReadOperatorRationale_NullMetadata_ReturnsNull()
    {
        ExecutionOrderMetadataPolicy.ReadOperatorRationale(null).Should().BeNull();
    }

    [Theory]
    [InlineData("operatorRationale")]
    [InlineData("OperatorRationale")]
    [InlineData("OPERATORRATIONALE")]
    public void ReadOperatorRationale_MatchesTheKeyRegardlessOfCase(string key)
    {
        var metadata = new Dictionary<string, string>
        {
            ["tag"] = "rebalance",
            [key] = "Trim AAPL to the 5% single-name limit after the earnings gap."
        };

        ExecutionOrderMetadataPolicy.ReadOperatorRationale(metadata)
            .Should().Be("Trim AAPL to the 5% single-name limit after the earnings gap.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void ReadOperatorRationale_BlankReason_IsNotARationale(string value)
    {
        var metadata = new Dictionary<string, string> { [ExecutionOrderMetadataPolicy.OperatorRationaleKey] = value };

        ExecutionOrderMetadataPolicy.ReadOperatorRationale(metadata).Should().BeNull();
    }

    [Fact]
    public void ReadOperatorRationale_TrimsSurroundingWhitespace()
    {
        var metadata = new Dictionary<string, string>
        {
            [ExecutionOrderMetadataPolicy.OperatorRationaleKey] = "  Hedge delta after the 10:00 CPI print.\n"
        };

        ExecutionOrderMetadataPolicy.ReadOperatorRationale(metadata).Should().Be("Hedge delta after the 10:00 CPI print.");
    }

    [Fact]
    public void ReadOperatorRationale_WithoutTheKey_ReturnsNull()
    {
        var metadata = new Dictionary<string, string> { ["tag"] = "rebalance", ["rationale"] = "not the governed key" };

        ExecutionOrderMetadataPolicy.ReadOperatorRationale(metadata).Should().BeNull();
    }

    [Fact]
    public async Task Journal_ProjectsEachOrdersReason_AndKeepsItAcrossReplay()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "operator-rationale", Guid.NewGuid().ToString("N"));
        await using (var journal = new ExecutionJournal(root)
        { OpeningEvidenceSource = (_, _) => new(true, true, At, "test opening evidence") })
        {
            var gateway = Substitute.For<IExecutionGateway>();
            gateway.GatewayId.Returns("paper");
            gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(EmptyReports());
            gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => FillReport(callInfo.ArgAt<OrderRequest>(0)));
            await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, journal: journal);
            await oms.StartAsync();

            (await oms.PlaceOrderAsync(Request("with-reason", new Dictionary<string, string>
            {
                ["tag"] = "manual",
                ["OperatorRationale"] = "  Cover the short ahead of the ex-dividend date.  "
            }))).Success.Should().BeTrue();
            (await oms.PlaceOrderAsync(Request("blank-reason", new Dictionary<string, string>
            {
                ["tag"] = "manual",
                [ExecutionOrderMetadataPolicy.OperatorRationaleKey] = "   "
            }))).Success.Should().BeTrue();
            (await oms.PlaceOrderAsync(Request("no-reason", new Dictionary<string, string> { ["tag"] = "strategy" })))
                .Success.Should().BeTrue();
        }

        await using var replay = new ExecutionJournal(root);
        (await replay.OrdersAsync(Account, scope: PaperScope, orderId: "with-reason"))
            .Should().ContainSingle().Which.Rationale.Should().Be("Cover the short ahead of the ex-dividend date.");
        (await replay.OrdersAsync(Account, scope: PaperScope, orderId: "blank-reason"))
            .Should().ContainSingle().Which.Rationale.Should().BeNull();
        (await replay.OrdersAsync(Account, scope: PaperScope, orderId: "no-reason"))
            .Should().ContainSingle().Which.Rationale.Should().BeNull();
    }

    private static OrderRequest Request(string id, Dictionary<string, string> metadata) => new()
    {
        ClientOrderId = id,
        FundAccountId = Account,
        Symbol = "SPY",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 10m,
        LimitPrice = 600m,
        Metadata = metadata
    };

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

    private static async IAsyncEnumerable<ExecutionReport> EmptyReports()
    {
        await Task.CompletedTask;
        yield break;
    }
}
