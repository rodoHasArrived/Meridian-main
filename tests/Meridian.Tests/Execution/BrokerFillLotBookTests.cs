using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Execution.Enhancements;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// Broker fills arrive without lot evidence. These run them through the real durable handoff, lot
/// book and file ledger, and read the resulting balances back.
/// </summary>
public sealed class BrokerFillLotBookTests
{
    private const string Account = "fund-account";
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task BuysThenSell_PostWithFifoBasisAndRealizedGain()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());

        await host.PostAsync(
            Fill(OrderSide.Buy, 10m, 100m, 1),
            Fill(OrderSide.Buy, 10m, 120m, 2),
            Fill(OrderSide.Sell, 15m, 130m, 3, commission: 1m));

        (await host.PendingAsync()).Should().BeEmpty();
        var ledger = await host.LedgerAsync();
        ledger.GetBalance(LedgerAccounts.CashAccount(Account)).Should().Be(-1_000m - 1_200m + 1_950m - 1m);
        ledger.GetBalance(LedgerAccounts.Securities(host.SecurityKey, Account)).Should().Be(600m);
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(350m);
        ledger.GetBalance(LedgerAccounts.CommissionExpenseFor(Account)).Should().Be(1m);
        ledger.Journal.Should().OnlyContain(entry => entry.IsBalanced);
    }

    [Fact]
    public async Task DeclaredOpeningLots_SupplyTheBasisOfAPositionBoughtBeforeMeridian()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 900m)));

        await host.PostAsync(Fill(OrderSide.Sell, 4m, 80m, 1));

        (await host.PendingAsync()).Should().BeEmpty();
        var ledger = await host.LedgerAsync();
        ledger.GetBalance(LedgerAccounts.RealizedLossFor(Account)).Should().Be(40m);
        ledger.GetBalance(LedgerAccounts.CashAccount(Account)).Should().Be(320m);
    }

    [Fact]
    public async Task CrashAfterLotsWereRetained_ReplaysTheSameBasisAndPostsOnce()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        var sale = Fill(OrderSide.Sell, 4m, 110m, 1);

        // The lots are durable but the process stops before the journal is written.
        await using (var book = host.OpenBook())
            (await book.ResolveAsync(sale, host.SecurityId)).RealizedPnl.Should().Be(40m);
        await host.PostAsync(sale);
        await host.PostAsync(sale, Fill(OrderSide.Sell, 6m, 110m, 2));

        (await host.PendingAsync()).Should().BeEmpty();
        var ledger = await host.LedgerAsync();
        ledger.Journal.Should().HaveCount(2);
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(100m);
    }

    [Fact]
    public async Task JournalWrittenButNotAcknowledged_IsRecognizedInsteadOfPostedAgain()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());
        var buy = Fill(OrderSide.Buy, 10m, 100m, 1);
        await host.PostAsync(buy);

        host.ForgetHandoff();
        await host.PostAsync(buy);

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).Journal.Should().ContainSingle();
    }

    [Fact]
    public async Task UndeclaredHolding_BlocksTheSaleAndLaterFills_ThenDeclaringItClearsBoth()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());
        var sale = Fill(OrderSide.Sell, 4m, 110m, 1);
        var laterBuy = Fill(OrderSide.Buy, 1m, 110m, 2);

        await host.PostAsync(sale, laterBuy);

        var pending = await host.PendingAsync();
        pending.Should().HaveCount(2);
        pending[0].LastFailure.Should().Contain("more shares than the known lots hold");
        pending[1].LastFailure.Should().Contain($"earlier fill '{sale.FillId:D}'");
        (await host.LedgerAsync()).Journal.Should().BeEmpty();

        host.Options = Declare(Lot(10m, 1_000m));
        await host.PostAsync();

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(40m);
    }

    [Fact]
    public async Task FailedSecurityLookup_HoldsLaterSalesUntilTheFillIsRetried()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(4m, 400m), Lot(6m, 900m)));
        var first = Fill(OrderSide.Sell, 4m, 110m, 1);
        var second = Fill(OrderSide.Sell, 6m, 160m, 2);
        await using (var book = host.OpenBook())
        {
            host.LookupFailure = new IOException("Security Master unavailable");
            await book.Invoking(value => value.ResolveAsync(first, host.SecurityId)).Should().ThrowAsync<IOException>();
            host.LookupFailure = null;

            await book.Invoking(value => value.ResolveAsync(second, host.SecurityId))
                .Should().ThrowAsync<InvalidDataException>().WithMessage($"*earlier fill '{first.FillId:D}'*");
        }

        await host.PostAsync(first, second);

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(100m);
    }

    [Fact]
    public async Task SaleDeliveredBeforeItsEarlierPurchase_ResolvesOnceThePurchaseArrives()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 110m, 2), Fill(OrderSide.Buy, 10m, 100m, 1));
        await host.PostAsync();

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(100m);
    }

    [Fact]
    public async Task FillOlderThanAnAlreadyPostedSale_StaysPending()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));

        await host.PostAsync(Fill(OrderSide.Sell, 4m, 110m, 2), Fill(OrderSide.Sell, 2m, 110m, 1));

        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("a later sale");
    }

    [Fact]
    public async Task ChangedDeclaration_IsRefusedUnlessItRestatesTheAccountAfterItsLastFill()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        await host.PostAsync(Fill(OrderSide.Sell, 1m, 110m, 1));

        host.Options = Declare(Lot(10m, 500m));
        await host.PostAsync(Fill(OrderSide.Sell, 1m, 110m, 2));
        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("changed after fills used it");

        host.Options = Declare(Start.AddMinutes(90), Lot(8m, 400m));
        var next = Fill(OrderSide.Sell, 1m, 110m, 3);
        await host.PostAsync(next);
        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).Journal.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("undeclared-account", "no broker lot declaration")]
    [InlineData("before-declaration", "at or before the account's lot declaration")]
    [InlineData("option", "long equity fills only")]
    [InlineData("crypto", "USD equities only")]
    public async Task UnsupportedFill_PostsNothingAndSaysWhy(string defect, string reason)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(), assetClass: defect == "crypto" ? "CryptoCurrency" : "Equity");
        var fill = Fill(OrderSide.Buy, 1m, 100m, 1);
        fill = defect switch
        {
            "undeclared-account" => fill with { FinancialAccountId = "someone-else" },
            "before-declaration" => fill with { OccurredAt = Start.AddDays(-1) },
            "option" => fill with { ContractMultiplier = 100m },
            _ => fill
        };

        await host.PostAsync(fill);

        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain(reason);
        (await host.LedgerAsync()).Journal.Should().BeEmpty();
    }

    [Fact]
    public async Task ReverseSplit_RestatesLotsWithoutChangingTheirCost()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m), Lot(20m, 3_500m)));
        host.Actions.Add(Action(CorporateActionEventTypes.ReverseStockSplit, Start.AddDays(1), splitRatio: 1m / 3m));

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 500m, 48));

        (await host.PendingAsync()).Should().BeEmpty();
        var ledger = await host.LedgerAsync();
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(500m);
    }

    [Theory]
    [InlineData(CorporateActionEventTypes.SpinOff, false)]
    [InlineData(CorporateActionEventTypes.ReturnOfCapital, false)]
    [InlineData(CorporateActionEventTypes.Dividend, true)]
    public async Task OtherCorporateActions_BlockOnlyWhenTheyCouldChangeLots(string eventType, bool posts)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        host.Actions.Add(Action(eventType, Start.AddDays(1)));

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 110m, 48));

        (await host.PendingAsync()).Should().HaveCount(posts ? 0 : 1);
    }

    [Fact]
    public async Task FractionalShares_PostAtLedgerPrecisionAndConserveCost()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());

        await host.PostAsync(
            Fill(OrderSide.Buy, 0.123456789m, 187.6543m, 1),
            Fill(OrderSide.Sell, 0.041152263m, 190.1234m, 2),
            Fill(OrderSide.Sell, 0.082304526m, 190.1234m, 3));

        (await host.PendingAsync()).Should().BeEmpty();
        var ledger = await host.LedgerAsync();
        ledger.GetBalance(LedgerAccounts.Securities(host.SecurityKey, Account)).Should().Be(0m);
        ledger.Journal.SelectMany(static entry => entry.Lines).Should().OnlyContain(line =>
            decimal.Round(line.Debit, 10) == line.Debit && decimal.Round(line.Credit, 10) == line.Credit);
    }

    [Theory]
    [InlineData(0, 100, -1)]
    [InlineData(1, -1, -1)]
    [InlineData(1, 100, 1)]
    public void InvalidDeclaration_IsRefusedAtStartup(int quantity, int cost, int acquiredOffsetDays)
    {
        var options = Declare(new BrokerOpeningLot
        {
            Symbol = "AAPL",
            Quantity = quantity,
            CostBasis = cost,
            AcquiredAt = Start.AddDays(acquiredOffsetDays)
        });

        var open = () => new BrokerFillLotBook(Path.GetTempPath(), options, Substitute.For<ISecurityMasterQueryService>());

        open.Should().Throw<InvalidOperationException>().WithMessage("*invalid lot for 'AAPL'*");
    }

    internal static BrokerFillLotOptions Declare(params BrokerOpeningLot[] lots) => Declare(Start, lots);

    private static BrokerFillLotOptions Declare(DateTimeOffset asOf, params BrokerOpeningLot[] lots) => new()
    {
        Accounts = [new BrokerAccountOpeningLots { FinancialAccountId = Account, AsOf = asOf, Lots = [.. lots] }]
    };

    private static BrokerOpeningLot Lot(decimal quantity, decimal cost)
        => new() { Symbol = "AAPL", Quantity = quantity, CostBasis = cost, AcquiredAt = Start.AddYears(-1) };

    // What the order processor publishes for a live fill: evidence version one, no evidence.
    private static TradeExecutedEvent Fill(OrderSide side, decimal quantity, decimal price, int hours, decimal commission = 0m)
        => new(Guid.NewGuid(), $"order-{hours}", "AAPL", side, quantity, price, commission, 0m, 0m, Start.AddHours(hours), Account)
        {
            AccountingEvidenceVersion = 1
        };

    private static CorporateActionDto Action(string eventType, DateTimeOffset exDate, decimal? splitRatio = null)
        => new(Guid.NewGuid(), EventDrivenDecouplingTests.PassingSecurityValidationGate.SecurityId, eventType,
            DateOnly.FromDateTime(exDate.UtcDateTime), null, 1m, "USD", splitRatio, null, null, null, null, null, null);
}

/// <summary>One data directory whose posting consumer is started, drained and stopped per call.</summary>
internal sealed class BrokerFillLedgerHarness : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "broker-lots", Guid.NewGuid().ToString("N"));
    private readonly TradeFillLedgerPostingContext _context = new("broker-lots", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private readonly ISecurityMasterQueryService _securities = Substitute.For<ISecurityMasterQueryService>();
    private string _handoff = "handoff";

    public BrokerFillLedgerHarness(BrokerFillLotOptions options, string assetClass = "Equity")
    {
        Options = options;
        using var empty = JsonDocument.Parse("{}");
        var terms = empty.RootElement.Clone();
        _securities.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(SecurityId, assetClass,
            SecurityStatusDto.Active, "Apple", "USD", terms, terms, [], [], 1, DateTimeOffset.MinValue, null));
        _securities.GetCorporateActionsAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(
            _ => LookupFailure is null ? Actions.ToArray() : throw LookupFailure);
    }

    public Guid SecurityId => EventDrivenDecouplingTests.PassingSecurityValidationGate.SecurityId;
    public LedgerSecurityKey SecurityKey => LedgerSecurityKey.Resolved(SecurityId, "AAPL");
    public BrokerFillLotOptions Options { get; set; }
    public List<CorporateActionDto> Actions { get; } = [];
    public Exception? LookupFailure { get; set; }

    public BrokerFillLotBook OpenBook()
        => new(BrokerFillLotBook.DirectoryFor(_root, _context.LedgerBookId), Options, _securities);

    /// <summary>Simulates losing the acknowledgement while the ledger and lot book survive.</summary>
    public void ForgetHandoff() => _handoff = Guid.NewGuid().ToString("N");

    public Task PostAsync(params TradeExecutedEvent[] fills) => RunAsync(async consumer =>
    {
        foreach (var fill in fills)
            await consumer.PublishAsync(fill);
    });

    /// <summary>Starts the consumer, which first replays pending fills, and drains it on return.</summary>
    public async Task RunAsync(Func<LedgerPostingConsumer, Task> publish)
    {
        await using var handoff = OpenHandoff();
        await using var journal = OpenJournal();
        await using var book = OpenBook();
        await using var consumer = LedgerPostingConsumer.CreateWithAccountingAdapter(
            FileTradeFillLedger.CreatePostingTarget(journal), NullLogger<LedgerPostingConsumer>.Instance, handoff, _context,
            automatedAccounting: null, requireCurrentAccountingEvidence: true,
            securityValidationGate: new EventDrivenDecouplingTests.PassingSecurityValidationGate(),
            drainTimeout: TimeSpan.FromSeconds(30), lotEvidence: book);
        await publish(consumer);
    }

    public async Task<IReadOnlyList<PendingTradeFillPosting>> PendingAsync()
    {
        await using var handoff = OpenHandoff();
        return await handoff.LoadPendingAsync();
    }

    public async Task<Meridian.Ledger.Ledger> LedgerAsync()
    {
        await using var journal = OpenJournal();
        return await journal.LoadLedgerAsync();
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }

    private WalTradeFillPostingStore OpenHandoff()
        => new(new TradeFillPostingStoreOptions(Path.Combine(_root, _handoff), _context), NullLogger<WalTradeFillPostingStore>.Instance);

    private FileTradeFillLedgerJournalStore OpenJournal()
        => new(Path.Combine(_root, "journal"), _context.PostingScope, policy: null);
}
