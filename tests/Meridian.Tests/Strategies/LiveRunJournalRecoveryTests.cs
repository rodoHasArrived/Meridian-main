using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Live;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A host restart must not change what a run's later fills earn. Reopening rebuilds the open lots
/// from the retained journal, so an error there surfaces only as a wrong gain, a position booked on
/// the wrong side, or a journal that can no longer be opened. Amounts are USD, worked by hand.
/// </summary>
public sealed class LiveRunJournalRecoveryTests : IDisposable
{
    private const string RunId = "recovery-run";
    private const string Account = "run-account";
    private const decimal Capital = 10_000m;
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-run-journal-recovery", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ShortPosition_ReopenedAfterEachFill_IsCoveredAtItsOriginalProceeds()
    {
        await ActivateAsync(journal =>
        {
            Post(journal, 1, ExecutionSdk.OrderSide.Sell, 4m, 50m, minute: 1);
            Post(journal, 2, ExecutionSdk.OrderSide.Sell, 6m, 60m, minute: 2);
        });
        // Covers the whole 50 lot and one share of the 60 lot: 5 x 45 = 225 against 200 + 60.
        await ActivateAsync(journal => Post(journal, 3, ExecutionSdk.OrderSide.Buy, 5m, 45m, minute: 3));
        // Covers the five shares left at 60 for 70 each.
        await ActivateAsync(journal => Post(journal, 4, ExecutionSdk.OrderSide.Buy, 5m, 70m, minute: 4));

        await using var final = await OpenAsync();
        Balance(final, LedgerAccountRole.RealizedGain).Should().Be(35m);
        Balance(final, LedgerAccountRole.RealizedLoss).Should().Be(50m);
        Balance(final, LedgerAccountRole.Cash).Should().Be(Capital + 200m + 360m - 225m - 350m);
        SecurityBalance(final, LedgerAccountRole.ShortSecuritiesPayable, "AAPL").Should().Be(0m);
        SecurityBalance(final, LedgerAccountRole.Securities, "AAPL").Should().Be(0m, "covering a short never opens a long");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FillThatReversesThePosition_KeepsOnlyTheNewSideAcrossARestart(bool startLong)
    {
        var (open, reverse) = startLong
            ? (ExecutionSdk.OrderSide.Buy, ExecutionSdk.OrderSide.Sell)
            : (ExecutionSdk.OrderSide.Sell, ExecutionSdk.OrderSide.Buy);
        // Every leg makes 10 per share in the position's favour, whichever side it starts on.
        var (first, second) = startLong ? (100m, 110m) : (110m, 100m);
        await ActivateAsync(journal =>
        {
            Post(journal, 1, open, 3m, first, minute: 1);
            Post(journal, 2, reverse, 5m, second, minute: 2);
        });

        var newSide = startLong ? LedgerAccountRole.ShortSecuritiesPayable : LedgerAccountRole.Securities;
        await ActivateAsync(journal =>
        {
            Balance(journal, LedgerAccountRole.RealizedGain).Should().Be(30m);
            SecurityBalance(journal, newSide, "AAPL").Should().Be(2m * second);
            Post(journal, 3, open, 2m, first, minute: 3);
        });

        await using var final = await OpenAsync();
        Balance(final, LedgerAccountRole.RealizedGain).Should().Be(30m + 20m);
        Balance(final, LedgerAccountRole.Cash).Should().Be(Capital + 50m);
        SecurityBalance(final, LedgerAccountRole.ShortSecuritiesPayable, "AAPL").Should().Be(0m);
        SecurityBalance(final, LedgerAccountRole.Securities, "AAPL").Should().Be(0m);
    }

    [Fact]
    public async Task EarlierBuyReportedAfterASale_DoesNotRewriteThatSaleOnRestart()
    {
        await ActivateAsync(journal =>
        {
            Post(journal, 1, ExecutionSdk.OrderSide.Buy, 3m, 100m, minute: 5);
            Post(journal, 2, ExecutionSdk.OrderSide.Sell, 2m, 110m, minute: 6);
            // Executed first, reported last. Rebuilding by execution time would charge the sale
            // above to this 90 lot, although its retained entry relieved the 100 lot.
            Post(journal, 3, ExecutionSdk.OrderSide.Buy, 3m, 90m, minute: 1);
        });
        // Left: 3 at 90, then 1 at 100. All four sell at 120.
        await ActivateAsync(journal => Post(journal, 4, ExecutionSdk.OrderSide.Sell, 4m, 120m, minute: 7));

        await using var final = await OpenAsync();
        Balance(final, LedgerAccountRole.RealizedGain).Should().Be(20m + (480m - 270m - 100m));
        SecurityBalance(final, LedgerAccountRole.Securities, "AAPL").Should().Be(0m);
    }

    [Fact]
    public async Task ContractsAndShares_KeepTheirOwnLotsAndMoneyAcrossARestart()
    {
        await ActivateAsync(journal =>
        {
            Post(journal, 1, ExecutionSdk.OrderSide.Buy, 2m, 2.50m, minute: 1, symbol: "AAPL-C", multiplier: 100m);
            Post(journal, 2, ExecutionSdk.OrderSide.Buy, 2m, 200m, minute: 2);
        });
        await ActivateAsync(journal =>
            Post(journal, 3, ExecutionSdk.OrderSide.Sell, 1m, 4m, minute: 3, symbol: "AAPL-C", multiplier: 100m));

        await using var final = await OpenAsync();
        Balance(final, LedgerAccountRole.RealizedGain).Should().Be(150m, "one contract is 100 shares: 400 less 250");
        SecurityBalance(final, LedgerAccountRole.Securities, "AAPL-C").Should().Be(250m);
        SecurityBalance(final, LedgerAccountRole.Securities, "AAPL").Should().Be(400m);
        Balance(final, LedgerAccountRole.Cash).Should().Be(Capital - 500m - 400m + 400m);
    }

    [Fact]
    public async Task FillNotStoredBeforeACrash_IsBookedOnceWhenRedelivered()
    {
        await ActivateAsync(journal => Post(journal, 1, ExecutionSdk.OrderSide.Buy, 10m, 100m, minute: 1, commission: 1m));
        await using (var crashed = await OpenAsync())
        {
            // The host stops between posting this sale and storing it.
            Post(crashed, 2, ExecutionSdk.OrderSide.Sell, 10m, 103m, minute: 2, commission: 1m).Should().BeTrue();
        }

        await ActivateAsync(journal =>
        {
            SecurityBalance(journal, LedgerAccountRole.Securities, "AAPL").Should().Be(1_000m, "the sale was never stored");
            Post(journal, 2, ExecutionSdk.OrderSide.Sell, 10m, 103m, minute: 2, commission: 1m).Should().BeTrue();
            Post(journal, 2, ExecutionSdk.OrderSide.Sell, 10m, 103m, minute: 2, commission: 1m).Should().BeFalse();
        });

        await using var final = await OpenAsync();
        Balance(final, LedgerAccountRole.RealizedGain).Should().Be(30m);
        Balance(final, LedgerAccountRole.Cash).Should().Be(Capital + 30m - 2m);
        var verification = await Journals().VerifyAsync(RunId);
        verification!.IsIntact.Should().BeTrue(verification.Reason);
        verification.EntryCount.Should().Be(3, "capital, one buy and one sale");
    }

    [Fact]
    public async Task RedeliveryAfterARestart_IsJudgedByFillIdentityAndEconomics()
    {
        await ActivateAsync(journal => Post(journal, 1, ExecutionSdk.OrderSide.Buy, 5m, 100m, minute: 1));

        await ActivateAsync(journal =>
        {
            Post(journal, 1, ExecutionSdk.OrderSide.Buy, 5m, 100m, minute: 9)
                .Should().BeFalse("a broker may restate the time of an execution it redelivers");
            var changed = () => Post(journal, 1, ExecutionSdk.OrderSide.Buy, 5m, 101m, minute: 1);
            changed.Should().Throw<InvalidDataException>().WithMessage("*different economics*");
            Post(journal, 2, ExecutionSdk.OrderSide.Buy, 5m, 100m, minute: 1)
                .Should().BeTrue("a second execution can have the same size, price and time as the first");
        });

        await using var final = await OpenAsync();
        final.Ledger.JournalEntryCount.Should().Be(3);
        SecurityBalance(final, LedgerAccountRole.Securities, "AAPL").Should().Be(1_000m);
        Balance(final, LedgerAccountRole.Cash).Should().Be(Capital - 1_000m);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private FileLedgerJournalLogFactory Journals() => new(_root);

    private Task<LiveRunJournal> OpenAsync()
        => LiveRunJournal.OpenAsync(Journals(), RunId, "strategy", Account, recovered: Directory.Exists(_root));

    /// <summary>One host activation: opens the retained journal, acts, stores the result and closes it.</summary>
    private async Task ActivateAsync(Action<LiveRunJournal> act)
    {
        await using var journal = await OpenAsync();
        journal.PostOpeningCapital(Capital, Start);
        act(journal);
        await journal.FlushAsync();
    }

    private static bool Post(LiveRunJournal journal, int fill, ExecutionSdk.OrderSide side, decimal quantity, decimal price,
        int minute, decimal commission = 0m, string symbol = "AAPL", decimal multiplier = 1m)
        => journal.PostFill(new Guid(fill, 0, 0, new byte[8]), orderId: null, new ExecutionSdk.ExecutionReport
        {
            OrderId = $"order-{fill}",
            ClientOrderId = $"order-{fill}",
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            Symbol = symbol,
            Side = side,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            OrderQuantity = quantity,
            FilledQuantity = quantity,
            FillPrice = price,
            Commission = commission,
            LotMultiplier = multiplier,
            Timestamp = Start.AddMinutes(minute)
        }, multiplier);

    private static decimal Balance(LiveRunJournal journal, LedgerAccountRole role)
        => journal.Ledger.GetBalance(StandardChartOfAccounts.Instance.Resolve(role, Account));

    private static decimal SecurityBalance(LiveRunJournal journal, LedgerAccountRole role, string symbol)
        => journal.Ledger.GetBalance(StandardChartOfAccounts.Instance.Resolve(role, Account, LedgerSecurityKey.Unresolved(symbol)));
}
