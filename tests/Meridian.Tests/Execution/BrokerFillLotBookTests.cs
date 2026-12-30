using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamedSecurity_KeepsTheLotsDeclaredUnderItsOldTicker(bool oldTickerFillFirst)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "FB")));
        host.Rename("FB", "META", Start.AddDays(1), oldTickerFrom: Start.AddYears(-10));

        if (oldTickerFillFirst)
            await host.PostAsync(Fill(OrderSide.Buy, 5m, 150m, 1, symbol: "FB"));
        await host.PostAsync(
            Fill(OrderSide.Buy, 5m, 150m, 47, symbol: "META"),
            Fill(OrderSide.Sell, 10m, 160m, 48, symbol: "META"));

        (await host.PendingAsync()).Should().BeEmpty();
        // The declared shares cost 100 each; the purchases after them cost 150.
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(600m);
    }

    [Fact]
    public async Task RenamedSecurity_KeepsItsLotsWhenItWasEnteredAfterTheDeclaration()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "FB")));
        host.Rename("FB", "META", Start.AddDays(1), oldTickerFrom: Start.AddMinutes(30));

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 48, symbol: "META"));

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(600m);
    }

    [Fact]
    public async Task RenameMissingFromTheSecurityMaster_HoldsTheFillsUntilTheOldTickerIsRecorded()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "FB")));
        host.Tickers.Clear();
        host.Tickers.Add(new("META", host.SecurityId, Start.AddDays(1)));

        await host.PostAsync(
            Fill(OrderSide.Buy, 5m, 150m, 47, symbol: "META"),
            Fill(OrderSide.Sell, 5m, 160m, 48, symbol: "META"));

        var pending = await host.PendingAsync();
        pending.Should().HaveCount(2);
        pending[0].LastFailure.Should().Contain("does not show which one security held the declared ticker FB");
        (await host.LedgerAsync()).Journal.Should().BeEmpty();

        host.Rename("FB", "META", Start.AddDays(1), oldTickerFrom: Start.AddYears(-10));
        await host.PostAsync();

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(300m);
    }

    [Theory]
    [InlineData("other-owner", CorporateActionEventTypes.SymbolChange, "more shares than the known lots hold")]
    [InlineData("owner-unknown", CorporateActionEventTypes.SymbolChange, "declared ticker META")]
    [InlineData("window-ignores-change", CorporateActionEventTypes.SymbolChange, "declared ticker META")]
    [InlineData("window-ignores-change", CorporateActionEventTypes.NameChange, "declared ticker META")]
    [InlineData("entered-after-change", CorporateActionEventTypes.SymbolChange, "declared ticker META")]
    [InlineData("entered-after-change", CorporateActionEventTypes.NameChange, "declared ticker META")]
    public async Task TickerTakenOverAfterTheDeclaration_DoesNotTakeTheFormerHoldersLots(string history, string eventType, string reason)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "META")));
        host.Rename("FB", "META", Start.AddDays(1), oldTickerFrom: Start.AddYears(-10), eventType);
        switch (history)
        {
            case "other-owner":
                host.Tickers.Add(new("META", Guid.NewGuid(), Start.AddYears(-5), Start.AddDays(1)));
                break;
            case "window-ignores-change":
                host.Tickers.Clear();
                host.Tickers.Add(new("META", host.SecurityId, Start.AddYears(-10)));
                break;
            case "entered-after-change":
                host.Tickers.Clear();
                host.Tickers.Add(new("META", host.SecurityId, Start.AddDays(1).AddHours(2)));
                break;
        }

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 48, symbol: "META"));

        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain(reason);
        (await host.LedgerAsync()).Journal.Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherSecurityRecordedWithATickerItTookLater_HoldsInsteadOfDeclaringThisOneFlat()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "META")));
        var other = Guid.NewGuid();
        host.Tickers.Add(new("META", other, Start.AddYears(-10)));
        host.Actions.Add(BrokerFillLedgerHarness.TickerChange(other, "FB", "META", Start.AddDays(1), CorporateActionEventTypes.NameChange));

        await host.PostAsync(Fill(OrderSide.Buy, 1m, 160m, 48));

        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("declared ticker META");
    }

    [Fact]
    public async Task ReusedTickerEnteredLateByBothHolders_HoldsTheFormerHoldersFills()
    {
        // The declared META is this security, now METV. Only its later holder is on record as META.
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "META")));
        host.Rename("META", "METV", Start.AddDays(1), oldTickerFrom: Start, CorporateActionEventTypes.NameChange);
        host.Tickers.Clear();
        host.Tickers.Add(new("METV", host.SecurityId, Start.AddDays(2)));
        host.Tickers.Add(new("META", Guid.NewGuid(), Start.AddDays(2)));

        await host.PostAsync(Fill(OrderSide.Buy, 1m, 160m, 72, symbol: "METV"));

        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("declared ticker META");
    }

    [Fact]
    public async Task NameChangeThatKeepsTheTicker_KeepsTheDeclaredLots()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        host.Actions.Add(BrokerFillLedgerHarness.TickerChange(host.SecurityId, "AAPL", "AAPL", Start.AddDays(1), CorporateActionEventTypes.NameChange));

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 48));

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(600m);
    }

    [Theory]
    [InlineData("AAPL", OrderSide.Sell)]
    [InlineData("MSFT", OrderSide.Buy)]
    public async Task DeactivatedDuplicate_HoldsUntilItIsMergedIntoTheActiveSecurity(string declared, OrderSide side)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, declared)));
        var active = declared == "AAPL" ? host.SecurityId : Guid.NewGuid();
        var duplicate = Guid.NewGuid();
        if (active != host.SecurityId)
            host.Tickers.Add(new(declared, active, Start.AddYears(-10)));
        host.Tickers.Add(new(declared, duplicate, Start.AddYears(-10)));
        host.RetiredAt[duplicate] = Start.AddMinutes(30);

        // Without a merge it could be another company that held the ticker then and was delisted since.
        await host.PostAsync(Fill(side, 10m, 160m, 1));
        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain($"declared ticker {declared}");

        await host.MergeAsync(duplicate, active, at: Start.AddHours(2));
        if (active == host.SecurityId)
        {
            await host.PostAsync();
            (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("merged as a duplicate");
            host.Options = Declare(Start.AddHours(3), Lot(10m, 1_000m, declared));
            host.ForgetHandoff();
            await host.PostAsync(Fill(side, 10m, 160m, 4));
        }

        await host.PostAsync();
        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(side == OrderSide.Sell ? 600m : 0m);
    }

    [Fact]
    public async Task SecurityRetiredBeforeTheDeclaration_DoesNotCompeteForItsOldTicker()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        var delisted = Guid.NewGuid();
        host.Tickers.Add(new("AAPL", delisted, Start.AddYears(-20)));
        host.RetiredAt[delisted] = Start.AddYears(-10);

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 1));

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(600m);
    }

    [Fact]
    public async Task LotsUsedUnderAMergedSecurity_AreNotUsedAgainUnderTheSurvivor()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        var duplicate = Guid.NewGuid();
        host.RetiredAt[duplicate] = Start.AddDays(-1);
        await host.MergeAsync(duplicate, host.SecurityId, at: Start.AddDays(-1));
        await using (var book = host.OpenBook())
            await book.ResolveAsync(Fill(OrderSide.Sell, 10m, 110m, 1), duplicate);

        await using (var book = host.OpenBook())
            await book.Invoking(value => value.ResolveAsync(Fill(OrderSide.Sell, 10m, 160m, 3), host.SecurityId))
                .Should().ThrowAsync<InvalidDataException>().WithMessage($"*lots of merged security '{duplicate:D}'*");

        host.Options = Declare(Start.AddHours(3), Lot(10m, 1_200m));
        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 4));
        (await host.PendingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TickerReusedAfterItsHolderWasRetired_HoldsUntilTheAccountIsDeclaredAgain()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "X")));
        var retired = Guid.NewGuid();
        host.Tickers.Clear();
        host.Tickers.Add(new("X", retired, Start.AddYears(-10)));
        host.Tickers.Add(new("X", host.SecurityId, Start.AddDays(9)));
        host.RetiredAt[retired] = Start.AddDays(-1);

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 240, symbol: "X"));
        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("declared ticker X");

        host.ForgetHandoff();
        host.Options = Declare(Start.AddHours(241), Lot(10m, 1_200m, "X"));
        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 242, symbol: "X"));
        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(400m);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WaitingFillWhoseTickerWasReused_StaysWithItsFirstHolder(bool holderWasKnown, bool historyRewritten)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "X")));
        host.Tickers.Clear();
        host.Tickers.Add(new("X", host.SecurityId, Start.AddYears(-10)));
        var newHolder = Guid.NewGuid();
        // It needs lots it does not have, so it waits after its holder is known.
        var waiting = Fill(OrderSide.Sell, 11m, 160m, 1, symbol: "X");
        await using (var book = host.OpenBook())
        {
            if (holderWasKnown)
                await book.Invoking(value => value.ResolveAsync(waiting, host.SecurityId)).Should().ThrowAsync<InvalidDataException>();
            else
                await book.HoldAsync(waiting);
        }

        host.Rename("X", "Y", Start.AddDays(1), oldTickerFrom: Start.AddYears(-10));
        host.Tickers.Add(new("X", newHolder, Start.AddDays(1)));
        if (historyRewritten && holderWasKnown)
        {
            host.Tickers.Clear();
            host.Tickers.Add(new("X", newHolder, Start.AddYears(-10)));
            host.Tickers.Add(new("Y", host.SecurityId, Start.AddYears(-10)));
        }

        for (var restart = 0; restart < 2; restart++)
        {
            await using var book = host.OpenBook();
            await book.Invoking(value => value.ResolveAsync(waiting, newHolder))
                .Should().ThrowAsync<InvalidDataException>().WithMessage($"*belonged to security '{host.SecurityId:D}' when it was filled*");
        }

        await using (var book = host.OpenBook())
        {
            // It still blocks its own security, but not the company that has the ticker now.
            await book.Invoking(value => value.ResolveAsync(Fill(OrderSide.Sell, 1m, 160m, 48, symbol: "Y"), host.SecurityId))
                .Should().ThrowAsync<InvalidDataException>().WithMessage($"*earlier fill '{waiting.FillId:D}'*");
            if (!historyRewritten)
                (await book.ResolveAsync(Fill(OrderSide.Buy, 1m, 160m, 48, symbol: "X"), newHolder)).AccountingEvidence.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task WaitingFillWhoseTickerIsLaterRecordedToAnotherHolder_StaysPending()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        var waiting = Fill(OrderSide.Sell, 11m, 160m, 1);
        await using var book = host.OpenBook();
        await book.Invoking(value => value.ResolveAsync(waiting, host.SecurityId)).Should().ThrowAsync<InvalidDataException>();

        var other = Guid.NewGuid();
        host.Tickers.Clear();
        host.Tickers.Add(new("AAPL", other, Start.AddYears(-10), Start.AddDays(1)));
        host.Tickers.Add(new("AAPL", host.SecurityId, Start.AddDays(1)));

        await book.Invoking(value => value.ResolveAsync(waiting, host.SecurityId))
            .Should().ThrowAsync<InvalidDataException>().WithMessage($"*belonged to security '{other:D}'*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FillHeldUnderTheWrongHolder_BlocksTheRightOneOnceTheRenameIsRecorded(bool holderStaysUncertain)
    {
        var (older, newer) = (Lot(10m, 1_000m, "Y"), Lot(10m, 2_000m, "Y"));
        newer.AcquiredAt = older.AcquiredAt.AddDays(30);
        await using var host = new BrokerFillLedgerHarness(Declare(older, newer));
        var formerHolder = Guid.NewGuid();
        host.Tickers.Clear();
        host.Tickers.Add(new("Y", host.SecurityId, Start.AddYears(-10)));
        host.Tickers.Add(new("X", formerHolder, Start.AddYears(-10)));
        var first = Fill(OrderSide.Sell, 10m, 210m, 48, symbol: "X");
        await using (var book = host.OpenBook())
            await book.Invoking(value => value.ResolveAsync(first, formerHolder)).Should().ThrowAsync<InvalidDataException>();

        // Recorded late: this security has been X since before that sale. The former holder's window
        // may still overlap it, which leaves the holder at the time of the sale unclear.
        host.Rename("Y", "X", Start.AddDays(1), oldTickerFrom: Start.AddYears(-10));
        host.Tickers.Add(new("X", formerHolder, Start.AddYears(-10), Start.AddDays(holderStaysUncertain ? 3 : 1)));

        await using (var book = host.OpenBook())
        {
            await book.Invoking(value => value.ResolveAsync(first, host.SecurityId)).Should().ThrowAsync<InvalidDataException>();
            // The first sale should take the older lot, so this one must not.
            await book.Invoking(value => value.ResolveAsync(Fill(OrderSide.Sell, 10m, 210m, 96, symbol: "X"), host.SecurityId))
                .Should().ThrowAsync<InvalidDataException>().WithMessage($"*earlier fill '{first.FillId:D}'*");
        }

        host.Options = Declare(Start.AddHours(97), Lot(10m, 2_000m, "X"));
        await using (var book = host.OpenBook())
            (await book.ResolveAsync(Fill(OrderSide.Sell, 10m, 210m, 98, symbol: "X"), host.SecurityId)).RealizedPnl.Should().Be(100m);
    }

    [Fact]
    public async Task LotsGivenBeforeTheTickerMoved_AreNotPostedToTheNewHolderAndSayWhatToDo()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        var sale = Fill(OrderSide.Sell, 10m, 160m, 1);
        await using var book = host.OpenBook();
        await book.ResolveAsync(sale, host.SecurityId);

        await book.Invoking(value => value.ResolveAsync(sale, Guid.NewGuid())).Should().ThrowAsync<InvalidDataException>()
            .WithMessage($"*given lots of security '{host.SecurityId:D}'*book it manually*declare the account again*");
    }

    [Fact]
    public async Task WaitingFillWithAnUncertainHolder_BlocksEverySecurityThatHadItsTicker()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "Y")));
        host.Rename("X", "Y", Start.AddDays(1), oldTickerFrom: Start.AddYears(-10));
        host.Tickers.Add(new("X", Guid.NewGuid(), Start.AddYears(-10), Start.AddDays(1)));
        var newHolder = Guid.NewGuid();
        host.Tickers.Add(new("X", newHolder, Start.AddDays(1)));
        var waiting = Fill(OrderSide.Sell, 1m, 160m, 1, symbol: "X");
        await using var book = host.OpenBook();

        await book.Invoking(value => value.ResolveAsync(waiting, newHolder))
            .Should().ThrowAsync<InvalidDataException>().WithMessage("*which one security held the ticker X when it was filled*");
        await book.Invoking(value => value.ResolveAsync(Fill(OrderSide.Sell, 1m, 160m, 48, symbol: "Y"), host.SecurityId))
            .Should().ThrowAsync<InvalidDataException>().WithMessage($"*earlier fill '{waiting.FillId:D}'*");
    }

    [Theory]
    [InlineData("2026-12-01T00:30:00Z", "FB", true)] // 19:30 Eastern on November 30
    [InlineData("2026-12-01T00:30:00Z", "META", false)]
    [InlineData("2026-12-01T01:30:00Z", "META", true)] // 20:30 Eastern, already the December 1 session
    [InlineData("2026-12-01T09:00:00Z", "META", true)]
    [InlineData("2026-12-01T14:30:00Z", "META", true)]
    public async Task OrdinaryFillAroundATickerChange_PostsUnderTheTickerOfItsTradeDate(string filledAt, string ticker, bool posts)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "FB")));
        host.Rename("FB", "META", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), oldTickerFrom: Start.AddYears(-10));
        // Another company takes the old ticker the same day.
        host.Tickers.Add(new("FB", Guid.NewGuid(), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)));

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 0, symbol: ticker) with
        {
            OccurredAt = DateTimeOffset.Parse(filledAt, System.Globalization.CultureInfo.InvariantCulture)
        });

        (await host.PendingAsync()).Should().HaveCount(posts ? 0 : 1);
    }

    [Fact]
    public async Task FillFromBeforeItsSecurityWasEntered_StillPosts()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());
        host.Tickers.Clear();
        host.Tickers.Add(new("AAPL", host.SecurityId, Start.AddDays(1)));

        await host.PostAsync(Fill(OrderSide.Buy, 10m, 160m, 1));

        (await host.PendingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task FillUnderATickerOnlyAMergedDuplicateCarries_PostsAndIsBlockedByTheSurvivorsHeldFill()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        var duplicate = Guid.NewGuid();
        host.Tickers.Add(new("DUP", duplicate, Start.AddYears(-10)));
        host.RetiredAt[duplicate] = Start.AddDays(-1);
        await host.MergeAsync(duplicate, host.SecurityId, at: Start.AddDays(-1));
        var waiting = Fill(OrderSide.Sell, 11m, 160m, 2);
        await using (var book = host.OpenBook())
            (await book.ResolveAsync(Fill(OrderSide.Sell, 1m, 160m, 1, symbol: "DUP"), duplicate)).RealizedPnl.Should().Be(60m);

        host.Options = Declare(Start.AddHours(1), Lot(9m, 900m));
        await using var restarted = host.OpenBook();
        await restarted.Invoking(value => value.ResolveAsync(waiting, host.SecurityId)).Should().ThrowAsync<InvalidDataException>();
        await restarted.Invoking(value => value.ResolveAsync(Fill(OrderSide.Sell, 1m, 160m, 3, symbol: "DUP"), duplicate))
            .Should().ThrowAsync<InvalidDataException>().WithMessage($"*earlier fill '{waiting.FillId:D}'*");
    }

    [Fact]
    public async Task TickerChangeThatNamesNoOldTicker_HoldsWhenNoDeclaredTickerIsThisSecuritys()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, "X")));
        host.Tickers.Clear();
        host.Tickers.Add(new("X", Guid.NewGuid(), Start.AddDays(2)));
        host.Tickers.Add(new("Y", host.SecurityId, Start.AddDays(2)));
        host.Actions.Add(BrokerFillLedgerHarness.TickerChange(host.SecurityId, null, "Y", Start.AddDays(1), CorporateActionEventTypes.SymbolChange));

        await host.PostAsync(Fill(OrderSide.Buy, 1m, 160m, 72, symbol: "Y"));

        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("declared ticker X");
    }

    [Fact]
    public async Task DuplicateMergedBeforeTheDeclaration_NoLongerClaimsItsTicker()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m)));
        var duplicate = Guid.NewGuid();
        host.Tickers.Add(new("AAPL", duplicate, Start.AddYears(-10)));
        host.RetiredAt[duplicate] = Start.AddDays(-1);
        await host.MergeAsync(duplicate, Guid.NewGuid(), at: Start.AddDays(-1));

        await host.PostAsync(Fill(OrderSide.Sell, 10m, 160m, 1));

        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(600m);
    }

    [Theory]
    [InlineData("FB", true)]
    [InlineData("META", false)]
    public async Task DeclarationLateOnTheEveOfATickerChange_UsesTheTickerOfItsExchangeDate(string declared, bool posts)
    {
        // 23:59:59 Eastern on November 30; the new ticker is recorded from 00:00 UTC on December 1.
        var asOf = new DateTimeOffset(2026, 12, 1, 4, 59, 59, TimeSpan.Zero);
        await using var host = new BrokerFillLedgerHarness(Declare(asOf, Lot(10m, 1_000m, declared)));
        host.Rename("FB", "META", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), oldTickerFrom: Start.AddYears(-10));

        var sale = Fill(OrderSide.Sell, 10m, 160m, 0, symbol: "META") with { OccurredAt = asOf.AddHours(12) };
        await host.PostAsync(sale);

        (await host.PendingAsync()).Should().HaveCount(posts ? 0 : 1);
        if (posts)
            (await host.LedgerAsync()).GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(600m);
    }

    public static TheoryData<bool, bool, string, string> MergeCases()
    {
        var cases = new TheoryData<bool, bool, string, string>();
        foreach (var mergedAfter in new[] { false, true })
            foreach (var sameTicker in new[] { false, true })
                foreach (var split in new[] { "none", "duplicate", "survivor", "both" })
                    foreach (var held in new[] { "none", "duplicate", "duplicate-unresolved", "survivor" })
                        cases.Add(mergedAfter, sameTicker, split, held);
        return cases;
    }

    /// <summary>
    /// A duplicate merged before the declaration posts on the survivor's own record or holds; one
    /// merged after it always holds. Declaring the account again clears every hold.
    /// </summary>
    [Theory]
    [MemberData(nameof(MergeCases))]
    public async Task MergedDuplicate_GivesTheRightBasisOrHoldsUntilTheAccountIsDeclaredAgain(
        bool mergedAfter, bool sameTicker, string split, string held)
    {
        var ticker = sameTicker ? "AAPL" : "DUP";
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 1_000m, mergedAfter ? ticker : "AAPL")));
        var duplicate = Guid.NewGuid();
        var mergedAt = mergedAfter ? Start.AddHours(2) : Start.AddDays(-1);
        host.Tickers.Add(new(ticker, duplicate, Start.AddYears(-10)));
        host.RetiredAt[duplicate] = mergedAt;
        await host.MergeAsync(duplicate, host.SecurityId, mergedAt);
        foreach (var identity in new[] { duplicate, host.SecurityId })
        {
            if (split == "both" || split == (identity == duplicate ? "duplicate" : "survivor"))
                host.Actions.Add(Action(CorporateActionEventTypes.StockSplit, Start.AddDays(1), splitRatio: 2m) with { SecurityId = identity });
        }

        var sale = Fill(OrderSide.Sell, 10m, 160m, 50);
        var heldFill = Fill(OrderSide.Sell, 1m, 160m, 49, symbol: held is "none" or "survivor" ? "AAPL" : ticker);
        await using (var book = host.OpenBook())
        {
            if (held == "duplicate-unresolved")
                await book.HoldAsync(heldFill);
            else if (held != "none")
            {
                host.LookupFailure = new IOException("Security Master unavailable");
                await book.Invoking(value => value.ResolveAsync(heldFill, held == "duplicate" ? duplicate : host.SecurityId))
                    .Should().ThrowAsync<Exception>();
                host.LookupFailure = null;
            }

            var reason = mergedAfter ? "*merged as a duplicate*"
                : held != "none" ? $"*earlier fill '{heldFill.FillId:D}'*"
                : split is "duplicate" or "both" ? "*recorded on merged security*"
                : null;
            if (reason is null)
            {
                (await book.ResolveAsync(sale, host.SecurityId)).RealizedPnl.Should().Be(split == "survivor" ? 1_100m : 600m);
                return;
            }

            await book.Invoking(value => value.ResolveAsync(sale, host.SecurityId))
                .Should().ThrowAsync<InvalidDataException>().WithMessage(reason);
        }

        host.Options = Declare(Start.AddHours(51), Lot(10m, 2_000m));
        await using (var book = host.OpenBook())
            (await book.ResolveAsync(Fill(OrderSide.Sell, 10m, 160m, 52), host.SecurityId)).RealizedPnl.Should().Be(-400m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldFill_BlocksLaterFillsUnderTheNewTickerAcrossARestart(bool securityWasKnown)
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(4m, 400m, "FB"), Lot(6m, 900m, "FB")));
        host.Rename("FB", "META", Start.AddDays(1), oldTickerFrom: Start.AddYears(-10));
        var first = Fill(OrderSide.Sell, 4m, 110m, 1, symbol: "FB");
        var second = Fill(OrderSide.Sell, 6m, 160m, 48, symbol: "META");
        await using (var book = host.OpenBook())
        {
            if (securityWasKnown)
            {
                host.LookupFailure = new IOException("Security Master unavailable");
                await book.Invoking(value => value.ResolveAsync(first, host.SecurityId)).Should().ThrowAsync<IOException>();
                host.LookupFailure = null;
            }
            else
            {
                // Writes the record exactly as it was before the security was retained with it.
                await book.HoldAsync(first);
            }
        }

        await using (var book = host.OpenBook())
        {
            await book.Invoking(value => value.ResolveAsync(second, host.SecurityId))
                .Should().ThrowAsync<InvalidDataException>().WithMessage($"*earlier fill '{first.FillId:D}'*");
            (await book.ResolveAsync(first, host.SecurityId)).RealizedPnl.Should().Be(40m);
            (await book.ResolveAsync(second, host.SecurityId)).RealizedPnl.Should().Be(60m);
        }
    }

    [Fact]
    public async Task HeldFillsAtTheSameInstant_ClearInAcceptanceOrderAfterLotsAreAddedAndTheHostRestarts()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());
        var first = Fill(OrderSide.Sell, 4m, 110m, 1);
        var second = Fill(OrderSide.Sell, 6m, 160m, 1);
        var third = Fill(OrderSide.Sell, 2m, 200m, 1);
        await host.PostAsync(first, second, third);
        await host.PostAsync();

        var pending = await host.PendingAsync();
        pending.Should().HaveCount(3);
        pending[0].LastFailure.Should().Contain("more shares than the known lots hold");
        pending[1].LastFailure.Should().Contain($"earlier fill '{first.FillId:D}'");
        pending[2].LastFailure.Should().Contain($"earlier fill '{first.FillId:D}'");

        host.Options = Declare(Lot(4m, 400m), Lot(6m, 900m), Lot(2m, 360m));
        await host.PostAsync();

        (await host.PendingAsync()).Should().BeEmpty();
        var ledger = await host.LedgerAsync();
        ledger.Journal.Should().HaveCount(3);
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(Account)).Should().Be(40m + 60m + 40m);
    }

    [Fact]
    public async Task HoldOrder_SurvivesARestartAndALaterRecordOfTheSameHold()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(4m, 400m), Lot(6m, 900m)));
        var first = Fill(OrderSide.Sell, 4m, 110m, 1);
        var second = Fill(OrderSide.Sell, 6m, 160m, 1);
        await using (var book = host.OpenBook())
        {
            await book.HoldAsync(first);
            await book.HoldAsync(second);
            host.LookupFailure = new IOException("Security Master unavailable");
            await book.Invoking(value => value.ResolveAsync(first, host.SecurityId)).Should().ThrowAsync<IOException>();
            host.LookupFailure = null;
        }

        await using (var book = host.OpenBook())
        {
            await book.Invoking(value => value.ResolveAsync(second, host.SecurityId))
                .Should().ThrowAsync<InvalidDataException>().WithMessage($"*earlier fill '{first.FillId:D}'*");
            (await book.ResolveAsync(first, host.SecurityId)).RealizedPnl.Should().Be(40m);
            (await book.ResolveAsync(second, host.SecurityId)).RealizedPnl.Should().Be(60m);
        }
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
    [InlineData("undeclared-account", "no opening lots")]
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

    private static BrokerOpeningLot Lot(decimal quantity, decimal cost, string symbol = "AAPL")
        => new() { Symbol = symbol, Quantity = quantity, CostBasis = cost, AcquiredAt = Start.AddYears(-1) };

    // What the order processor publishes for a live fill: evidence version one, no evidence.
    [Fact]
    public async Task Holdings_AreReadAsOfATimeAndSurviveARestart()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 900m)));
        await host.PostAsync(Fill(OrderSide.Buy, 5m, 100m, 1), Fill(OrderSide.Sell, 8m, 110m, 2), Fill(OrderSide.Sell, 7m, 110m, 3));

        await using var book = host.OpenBook();

        (await book.ReadHoldingsAsync(Account, Start)).Holdings.Should().Equal(new BrokerLotHolding(host.SecurityId, 10m, 900m));
        (await book.ReadHoldingsAsync(Account, Start.AddHours(1))).Holdings.Should().Equal(new BrokerLotHolding(host.SecurityId, 15m, 1_400m));
        (await book.ReadHoldingsAsync(Account, Start.AddHours(2))).Holdings.Should().Equal(new BrokerLotHolding(host.SecurityId, 7m, 680m));
        var closed = await book.ReadHoldingsAsync(Account, Start.AddHours(3));
        closed.Holdings.Should().BeEmpty();
        closed.Failures.Should().BeEmpty();
    }

    [Fact]
    public async Task Holdings_ApplyASplitOnlyOnceItIsEffective()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 900m)));
        host.Actions.Add(Action(CorporateActionEventTypes.StockSplit, Start.AddDays(2), splitRatio: 2m));
        await using var book = host.OpenBook();

        (await book.ReadHoldingsAsync(Account, Start.AddDays(1))).Holdings.Should().Equal(new BrokerLotHolding(host.SecurityId, 10m, 900m));
        (await book.ReadHoldingsAsync(Account, Start.AddDays(3))).Holdings.Should().Equal(new BrokerLotHolding(host.SecurityId, 20m, 900m));
    }

    [Fact]
    public async Task Holdings_ThatCannotBeStated_AreNamedInsteadOfReadAsZero()
    {
        await using var host = new BrokerFillLedgerHarness(Declare(Lot(10m, 900m)));
        await using (var book = host.OpenBook())
        {
            (await book.ReadHoldingsAsync(Account, DateTimeOffset.MinValue)).Failures.Should().ContainSingle();
            (await book.ReadHoldingsAsync("other", Start)).Failures.Should().ContainSingle();
        }

        host.Actions.Add(Action(CorporateActionEventTypes.SpinOff, Start.AddDays(1)));
        await using (var book = host.OpenBook())
            (await book.ReadHoldingsAsync(Account, Start.AddDays(2))).Failures.Should().ContainSingle().Which.Should().Contain("cannot be stated");

        host.Tickers.Clear();
        await using (var book = host.OpenBook())
        {
            var unknown = await book.ReadHoldingsAsync(Account, Start);
            unknown.Holdings.Should().BeEmpty();
            unknown.Failures.Should().ContainSingle().Which.Should().Contain("AAPL");
        }
    }

    [Fact]
    public async Task Declaration_AppliesOnlyToItsOwnLedgerBook()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());
        await using var book = host.OpenBook();

        (await book.DeclaredAsOfAsync(host.LedgerBookId, Account)).Should().Be(host.Options.Accounts.Single().AsOf);
        (await book.DeclaredAsOfAsync(Guid.NewGuid(), Account)).Should().BeNull();
        (await book.DeclaredAsOfAsync(host.LedgerBookId, "other")).Should().BeNull();
    }

    [Fact]
    public async Task PostedOpening_SuppliesLotsForAnAccountThatSettingsDoNotDeclare()
    {
        await using var host = new BrokerFillLedgerHarness(new BrokerFillLotOptions());
        var asOf = Start.AddDays(-1);
        BrokerAccountOpeningLots? opening = null;
        var reads = 0;
        host.LedgerOpeningSource = (_, _) =>
        {
            reads++;
            return Task.FromResult(opening);
        };
        await using var book = host.OpenBook();
        var sale = Fill(OrderSide.Sell, 4m, 110m, 1);

        // Without an opening the fill waits. It resolves once the opening posts, without a restart.
        await book.Invoking(value => value.ResolveAsync(sale, host.SecurityId)).Should().ThrowAsync<InvalidDataException>().WithMessage("*no opening lots*");
        opening = new BrokerAccountOpeningLots
        {
            FinancialAccountId = Account,
            AsOf = asOf,
            // The security decides, so a ticker that has changed since still finds its lots.
            Lots = [new() { Symbol = "RENAMED", SecurityId = host.SecurityId, AcquiredAt = asOf.AddYears(-1), Quantity = 10m, CostBasis = 1_000m }]
        };
        var resolved = await book.ResolveAsync(sale, host.SecurityId);

        (await book.ReadHoldingsAsync(Account, Start)).LedgerOpeningOnly.Should().BeEquivalentTo([host.SecurityId]);
        (await book.ReadHoldingsAsync(Account, Start.AddHours(2))).LedgerOpeningOnly.Should().BeEmpty();
        resolved.AccountingEvidence!.Closing!.CarryingValue.Should().Be(400m);
        (await book.DeclaredAsOfAsync(host.LedgerBookId, Account)).Should().Be(asOf);
        (await book.ReadHoldingsAsync(Account, Start.AddHours(2))).Holdings.Should().Equal(new BrokerLotHolding(host.SecurityId, 6m, 600m));
        // The last six shares have broker relief even if neither journal has arrived yet.
        await book.ResolveAsync(Fill(OrderSide.Sell, 6m, 110m, 3), host.SecurityId);
        var closed = await book.ReadHoldingsAsync(Account, Start.AddHours(3));
        closed.Holdings.Should().BeEmpty();
        closed.LedgerOpeningOnly.Should().BeEmpty();
        closed.ResolvedSecurities.Should().Contain(host.SecurityId);
        (await book.ReadHoldingsAsync(Account, Start)).ResolvedSecurities.Should().BeEmpty();
        reads.Should().Be(2, "a posted opening never changes");
    }

    [Fact]
    public async Task StatementTrades_HoldFillsOfThatSecurityUntilNoneArePosted()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());
        var posted = false;
        host.LedgerStatementTradesSource = (account, security, _) => Task.FromResult(posted && account == Account && security == host.SecurityId);
        await using var book = host.OpenBook();
        var first = Fill(OrderSide.Buy, 1m, 100m, 1);
        var second = Fill(OrderSide.Buy, 2m, 100m, 2);
        await book.ResolveAsync(first, host.SecurityId);

        posted = true;

        // A fill given lots earlier can still be waiting to post, so it is checked again.
        await book.Invoking(value => value.ResolveAsync(first, host.SecurityId)).Should().ThrowAsync<InvalidDataException>().WithMessage("*accepted statements*");
        await book.Invoking(value => value.ResolveAsync(second, host.SecurityId)).Should().ThrowAsync<InvalidDataException>().WithMessage("*accepted statements*");
        posted = false;
        (await book.ResolveAsync(second, host.SecurityId)).AccountingEvidence.Should().NotBeNull();
    }

    private static TradeExecutedEvent Fill(OrderSide side, decimal quantity, decimal price, int hours, decimal commission = 0m, string symbol = "AAPL")
        => new(Guid.NewGuid(), $"order-{hours}", symbol, side, quantity, price, commission, 0m, 0m, Start.AddHours(hours), Account)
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
        _securities.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => new SecurityDetailDto(call.Arg<Guid>(), assetClass,
            RetiredAt.ContainsKey(call.Arg<Guid>()) ? SecurityStatusDto.Inactive : SecurityStatusDto.Active, "Apple", "USD",
            terms, terms, [], [], 1, DateTimeOffset.MinValue, RetiredAt.TryGetValue(call.Arg<Guid>(), out var retiredAt) ? retiredAt : null)
        {
            Identifiers = [.. Tickers.Where(ticker => ticker.SecurityId == call.Arg<Guid>()).Select(ticker =>
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker.Symbol, true, ticker.From, ticker.To))]
        });
        _securities.FindTickerOwnersAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call => Tickers
                .Where(ticker => ticker.Symbol == call.Arg<string>() && ticker.From <= call.ArgAt<DateTimeOffset>(2)
                    && (ticker.To is null || ticker.To > call.ArgAt<DateTimeOffset>(1)))
                .Select(ticker => new SecurityIdentityClaim(ticker.SecurityId, !RetiredAt.ContainsKey(ticker.SecurityId))).Distinct().ToArray());
        _securities.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(
            call => LookupFailure is null ? Actions.Where(action => action.SecurityId == call.Arg<Guid>()).ToArray() : throw LookupFailure);
    }

    public Guid SecurityId => EventDrivenDecouplingTests.PassingSecurityValidationGate.SecurityId;
    public LedgerSecurityKey SecurityKey => LedgerSecurityKey.Resolved(SecurityId, "AAPL");
    public BrokerFillLotOptions Options { get; set; }
    public List<CorporateActionDto> Actions { get; } = [];
    public List<TickerWindow> Tickers { get; } =
        [new("AAPL", EventDrivenDecouplingTests.PassingSecurityValidationGate.SecurityId, DateTimeOffset.MinValue)];
    public Exception? LookupFailure { get; set; }

    /// <summary>When each deactivated security was retired; its ticker windows stay open.</summary>
    public Dictionary<Guid, DateTimeOffset> RetiredAt { get; } = [];
    private readonly InMemorySecurityMasterRedirectStore _redirects = new();

    public Task MergeAsync(Guid retired, Guid survivor, DateTimeOffset at)
        => _redirects.AddAsync(new SecurityMasterRedirect(retired, survivor, at, "operator", "duplicate"));

    /// <summary>Records a completed ticker change of the traded security.</summary>
    public void Rename(string from, string to, DateTimeOffset at, DateTimeOffset oldTickerFrom,
        string eventType = CorporateActionEventTypes.SymbolChange)
    {
        Tickers.Clear();
        Tickers.Add(new(from, SecurityId, oldTickerFrom, at));
        Tickers.Add(new(to, SecurityId, at));
        Actions.Add(TickerChange(SecurityId, from, to, at, eventType));
    }

    public static CorporateActionDto TickerChange(Guid securityId, string? from, string to, DateTimeOffset at, string eventType)
        => new(Guid.NewGuid(), securityId, eventType,
            DateOnly.FromDateTime(at.UtcDateTime), null, null, null, null, null, null, null, null, null, null,
            Payload: JsonSerializer.SerializeToElement(new { sourceSymbol = from, successorSymbol = to }));

    public BrokerFillLotBook OpenBook()
        => new(BrokerFillLotBook.DirectoryFor(_root, _context.LedgerBookId), Options, _securities, redirects: _redirects)
        { LedgerBookId = _context.LedgerBookId, LedgerScopeSource = LedgerScopeSource, LedgerOpeningSource = LedgerOpeningSource, LedgerStatementTradesSource = LedgerStatementTradesSource };

    /// <summary>Null behaves as a ledger that keeps no account openings.</summary>
    public Func<string, CancellationToken, Task<BrokerAccountOpeningLots?>>? LedgerOpeningSource { get; set; }

    /// <summary>Null behaves as a ledger that keeps no trades from statements.</summary>
    public Func<string, Guid, CancellationToken, Task<bool>>? LedgerStatementTradesSource { get; set; }

    /// <summary>Null behaves as the version before broker fills recorded fund, entity and currency.</summary>
    public Func<string, CancellationToken, Task<BrokerFillLedgerScope>>? LedgerScopeSource { get; set; }

    /// <summary>Null behaves as a ledger that does not enforce tenants.</summary>
    public Func<CancellationToken, Task<string?>>? OwnerTenant { get; set; }

    public Guid LedgerBookId => _context.LedgerBookId;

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
            drainTimeout: TimeSpan.FromSeconds(30), lotEvidence: book, ownerTenant: OwnerTenant);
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

internal sealed record TickerWindow(string Symbol, Guid SecurityId, DateTimeOffset From, DateTimeOffset? To = null);
