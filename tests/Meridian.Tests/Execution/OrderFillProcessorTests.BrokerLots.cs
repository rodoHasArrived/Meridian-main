using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed partial class OrderFillProcessorTests
{
    [Fact]
    public async Task BrokerFillsThroughAReadOnlyPortfolio_ReachTheLedgerFromTheLotBook()
    {
        var buy = CreateOrder("broker-buy");
        var sell = CreateOrder("broker-sell") with { FundAccountId = buy.FundAccountId, Side = OrderSide.Sell };
        var account = buy.FundAccountId!.Value.ToString("D");
        var boughtAt = DateTimeOffset.UtcNow;
        await using var host = new BrokerFillLedgerHarness(new BrokerFillLotOptions
        {
            Accounts = [new BrokerAccountOpeningLots { FinancialAccountId = account, AsOf = boughtAt.AddDays(-1) }]
        });

        await host.RunAsync(async consumer =>
        {
            var publisher = new RecordingPublisher { OnPublishAsync = consumer.PublishAsync };
            await CreateProcessor(buy, new ReadOnlyAccountingPortfolio(), publisher, null, out _)
                .ProcessAsync(null, CreateReport(buy.OrderId) with { Timestamp = boughtAt }, 0m, buy);
            await CreateProcessor(sell, new ReadOnlyAccountingPortfolio(), publisher, null, out _)
                .ProcessAsync(null, CreateReport(sell.OrderId) with
                {
                    Side = OrderSide.Sell,
                    FillPrice = 160m,
                    Timestamp = boughtAt.AddSeconds(1)
                }, 0m, sell);
        });

        Assert.Empty(await host.PendingAsync());
        var ledger = await host.LedgerAsync();
        Assert.Equal(100m, ledger.GetBalance(LedgerAccounts.CashAccount(account)));
        Assert.Equal(100m, ledger.GetBalance(LedgerAccounts.RealizedGainFor(account)));
        Assert.Equal(0m, ledger.GetBalance(LedgerAccounts.Securities(host.SecurityKey, account)));
    }
}
