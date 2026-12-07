using FluentAssertions;
using Meridian.Execution.Adapters;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Execution;

/// <summary>
/// <see cref="BaseBrokerageGateway.CheckHealthAsync"/> reports a broker failure as unhealthy, but
/// a caller that cancels the check has learned nothing about the broker.
/// </summary>
public sealed class BaseBrokerageGatewayHealthCancellationTests
{
    [Fact]
    public async Task CheckHealthAsync_WhenCallerCancelsTheAccountRead_ThrowsInsteadOfReportingUnhealthy()
    {
        using var cts = new CancellationTokenSource();
        await using var gateway = new AccountReadGateway(ct =>
        {
            cts.Cancel();
            return Task.FromCanceled<AccountInfo>(ct);
        });
        await gateway.ConnectAsync();

        var check = () => gateway.CheckHealthAsync(cts.Token);

        await check.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task CheckHealthAsync_WhenTheAccountReadFails_StillReportsUnhealthy()
    {
        await using var gateway = new AccountReadGateway(
            _ => Task.FromException<AccountInfo>(new InvalidOperationException("broker rejected the request")));
        await gateway.ConnectAsync();

        var health = await gateway.CheckHealthAsync(CancellationToken.None);

        health.IsHealthy.Should().BeFalse();
        health.Message.Should().Be("broker rejected the request");
    }

    [Fact]
    public async Task CheckHealthAsync_WhenTheBrokerTimesOutOnItsOwn_StillReportsUnhealthy()
    {
        // An OperationCanceledException the caller did not ask for is a broker-side timeout.
        await using var gateway = new AccountReadGateway(
            _ => Task.FromException<AccountInfo>(new TaskCanceledException("broker request timed out")));
        await gateway.ConnectAsync();

        var health = await gateway.CheckHealthAsync(CancellationToken.None);

        health.IsHealthy.Should().BeFalse();
    }

    private sealed class AccountReadGateway(Func<CancellationToken, Task<AccountInfo>> readAccount)
        : BaseBrokerageGateway(NullLogger.Instance)
    {
        public override string GatewayId => "account-read";
        public override string BrokerDisplayName => "Account read gateway";
        public override BrokerageCapabilities BrokerageCapabilities => BrokerageCapabilities.UsEquity();
        public override Task<AccountInfo> GetAccountInfoAsync(CancellationToken ct = default) => readAccount(ct);
        public override Task<IReadOnlyList<BrokerPosition>> GetPositionsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public override Task<IReadOnlyList<BrokerOrder>> GetOpenOrdersAsync(CancellationToken ct = default) => throw new NotSupportedException();
        protected override Task ConnectCoreAsync(CancellationToken ct) => Task.CompletedTask;
        protected override Task DisconnectCoreAsync(CancellationToken ct) => Task.CompletedTask;
        protected override Task<ExecutionReport> SubmitOrderCoreAsync(OrderRequest request, CancellationToken ct) => throw new NotSupportedException();
        protected override Task<ExecutionReport> CancelOrderCoreAsync(string orderId, CancellationToken ct) => throw new NotSupportedException();
    }
}
