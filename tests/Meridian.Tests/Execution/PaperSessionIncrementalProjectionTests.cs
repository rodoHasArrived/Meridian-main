using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// A paper fill is applied to the running book instead of replaying the session. A second service opened
/// on the same files always replays everything, so it is the reference the running book must equal.
/// </summary>
public sealed class PaperSessionIncrementalProjectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"paper-incremental-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RandomSession_MatchesAFullReplayAfterEveryStage(int seed)
    {
        var random = new Random(seed);
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var clock = session.CreatedAt.AddMinutes(1);
        var charges = 0;

        for (var stage = 0; stage < 8; stage++)
        {
            for (var i = 0; i < 12; i++)
            {
                clock = clock.AddSeconds(random.Next(0, 90));
                // Some fills are reported late, so they do not sort after what is already applied.
                var stamped = random.Next(6) == 0 ? clock.AddMinutes(-random.Next(1, 30)) : clock;
                await service.RecordFillAsync(session.SessionId, Fill(random, stamped < session.CreatedAt ? clock : stamped, $"{stage}-{i}"));
            }

            if (stage % 3 == 1)
            {
                charges++;
                (await service.RecordFinancingAsync(new PaperFinancingCharge(session.SessionId, PaperTradingPortfolio.DefaultAccountId,
                    DateOnly.FromDateTime(session.CreatedAt.UtcDateTime).AddDays(charges), 3m + charges, $"assessment-{charges}", "Margin charge", "operator")))
                    .Should().BeTrue();
            }

            await AssertMatchesReplayAsync(service, session.SessionId);
        }
    }

    [Fact]
    public async Task LateFillFromBeforeASplit_KeepsTheShareCountOfTheFillsThatFollow()
    {
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var exDate = DateOnly.FromDateTime(session.CreatedAt.UtcDateTime).AddDays(2);
        var split = new DateTimeOffset(exDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        ExecutionReport Buy(string id, decimal price, DateTimeOffset at) => Fill(new Random(1), at, id) with
        {
            Symbol = "ACME",
            Side = OrderSide.Buy,
            OrderQuantity = 100m,
            FilledQuantity = 100m,
            FillPrice = price,
            Commission = 0m
        };
        decimal Held() => service.GetSession(session.SessionId)!.Portfolio!.Positions.Single(item => item.Symbol == "ACME").Quantity;

        await service.RecordFillAsync(session.SessionId, Buy("first", 100m, session.CreatedAt.AddMinutes(1)));
        (await service.RecordSplitAsync(session.SessionId, PaperSessionSplitRecord.Create(
            PaperTradingPortfolio.DefaultAccountId, "ACME", Guid.NewGuid(), 2m, exDate, split))).Should().BeTrue();
        Held().Should().Be(200m);

        await service.RecordFillAsync(session.SessionId, Buy("late", 100m, session.CreatedAt.AddMinutes(2)));
        Held().Should().Be(400m);
        for (var i = 1; i <= 3; i++)
        {
            await service.RecordFillAsync(session.SessionId, Buy($"after-{i}", 50m, split.AddHours(i)));
            Held().Should().Be(400m + 100m * i);
            await AssertMatchesReplayAsync(service, session.SessionId);
        }
    }

    [Fact]
    public async Task LongSession_StaysCorrectAcrossItsPeriodicReplay()
    {
        var random = new Random(7);
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        for (var i = 1; i <= 260; i++)
            await service.RecordFillAsync(session.SessionId, Fill(random, session.CreatedAt.AddSeconds(i), $"o{i}"));

        await AssertMatchesReplayAsync(service, session.SessionId);
    }

    [Fact]
    public async Task PeriodicReplay_CorrectsARunningBookThatDrifted()
    {
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        Task RecordAsync(int i) => service.RecordFillAsync(session.SessionId,
            Equity("SYM0", OrderSide.Buy, 1m, 50m, session.CreatedAt.AddSeconds(i), $"o{i}"));
        for (var i = 1; i <= 255; i++)
            await RecordAsync(i);
        // Stands for any mistake in the incremental path: the running book doubles its shares.
        service.PublishedProjectionForTest(session.SessionId)!.Portfolio
            .ApplyStockSplit(PaperTradingPortfolio.DefaultAccountId, "SYM0", 2m).Should().BeTrue();

        // Fill 256 is projected by a full replay. Later fills must build on that, not on the book it replaced.
        for (var i = 256; i <= 259; i++)
        {
            await RecordAsync(i);
            Quantity(service, session.SessionId, "SYM0").Should().Be(i);
        }

        await AssertMatchesReplayAsync(service, session.SessionId);
    }

    [Fact]
    public async Task FailedFill_LeavesThePublishedBookAndTheNextFillUnaffected()
    {
        var random = new Random(11);
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        for (var i = 1; i <= 5; i++)
            await service.RecordFillAsync(session.SessionId, Fill(random, session.CreatedAt.AddSeconds(i), $"o{i}"));
        var before = Journal(service.GetLedger(session.SessionId)!);

        var refused = Fill(random, session.CreatedAt.AddSeconds(6), "bad") with { FilledQuantity = 0m };
        await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId, refused)).Should().ThrowAsync<Exception>();
        Journal(service.GetLedger(session.SessionId)!).Should().Be(before);

        for (var i = 7; i <= 10; i++)
            await service.RecordFillAsync(session.SessionId, Fill(random, session.CreatedAt.AddSeconds(i), $"o{i}"));
        await AssertMatchesReplayAsync(service, session.SessionId);
    }

    [Theory]
    [InlineData(true, "SYM0")]
    [InlineData(true, "SYM1")]
    [InlineData(false, "SYM0")]
    [InlineData(false, "SYM1")]
    public async Task LatePreSplitFill_AfterAFillPassedTheSplit_IsRefusedBeforeItIsStored(bool durable, string passingSymbol)
    {
        await using var service = durable ? Open() : new(NullLogger<PaperSessionPersistenceService>.Instance);
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var start = session.CreatedAt;
        await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(1), "first"));
        (await service.RecordSplitAsync(session.SessionId, Split("SYM0", 2m, start.AddMinutes(10)))).Should().BeTrue();
        await service.RecordFillAsync(session.SessionId, Equity(passingSymbol, OrderSide.Buy, 10m, 25m, start.AddMinutes(20), "passes"));
        var held = passingSymbol == "SYM0" ? 210m : 200m;

        foreach (var stamped in new[] { start.AddMinutes(5), start.AddMinutes(10) })
        {
            var late = () => service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Buy, 100m, 50m, stamped, "late"));
            await late.Should().ThrowAsync<NotSupportedException>("adding 100 unadjusted shares would be wrong").WithMessage("*Adjust this session manually*");
        }

        Held(service, session.SessionId, "SYM0").Should().Be(held);
        await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Sell, 5m, 25m, start.AddMinutes(21), "after"));
        Held(service, session.SessionId, "SYM0").Should().Be(held - 5m, "the refusal does not block the session");
        if (durable)
            await AssertMatchesReplayAsync(service, session.SessionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Split_ThatWouldMissALateFillRecordedBehindNewerOnes_IsRefused(bool durable)
    {
        await using var service = durable ? Open() : new(NullLogger<PaperSessionPersistenceService>.Instance);
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var start = session.CreatedAt;
        await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(1), "first"));
        await service.RecordFillAsync(session.SessionId, Equity("SYM1", OrderSide.Buy, 10m, 25m, start.AddMinutes(20), "other"));
        await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(5), "late"));

        var split = () => service.RecordSplitAsync(session.SessionId, Split("SYM0", 2m, start.AddMinutes(10)));

        await split.Should().ThrowAsync<NotSupportedException>("300 shares instead of 400 would be wrong").WithMessage("*adjust this session manually*");
        Held(service, session.SessionId, "SYM0").Should().Be(200m);
        service.GetRecordedSplitKeys(session.SessionId).Should().BeEmpty();
        (await service.RecordSplitAsync(session.SessionId, Split("SYM1", 2m, start.AddMinutes(30)))).Should().BeTrue("no SYM1 fill is late");
        Held(service, session.SessionId, "SYM1").Should().Be(20m);
    }

    [Fact]
    public async Task LateFutureThatWouldChangeAPostedSettlement_IsRefused_AndTheSessionStillWorksAfterARestart()
    {
        const string future = "ESZ6";
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var start = session.CreatedAt;
        var contract = Future(new Random(1), future, start.AddMinutes(1), "first") with { Side = OrderSide.Buy, FillPrice = 6_000m };
        await service.RecordFillAsync(session.SessionId, contract);
        (await service.RecordSettlementAsync(session.SessionId, PaperSessionSettlementRecord.Create(PaperTradingPortfolio.DefaultAccountId,
            future, DateOnly.FromDateTime(start.UtcDateTime).AddDays(1), 6_010m, start.AddMinutes(10)))).Should().BeTrue();

        var late = () => service.RecordFillAsync(session.SessionId, contract with { OrderId = "late", Timestamp = start.AddMinutes(5) });
        await late.Should().ThrowAsync<NotSupportedException>().WithMessage("*settlement that is already posted*");

        await service.RecordFillAsync(session.SessionId, contract with { OrderId = "at-price", Timestamp = start.AddMinutes(6), FillPrice = 6_010m });
        await service.RecordFillAsync(session.SessionId, contract with { OrderId = "next", Timestamp = start.AddMinutes(20) });
        Held(service, session.SessionId, future).Should().Be(3m, "a late fill at the settlement price changes nothing posted");
        await AssertMatchesReplayAsync(service, session.SessionId);
    }

    /// <summary>
    /// Late fills, equal timestamps, splits, settlements and financing in random order. The running book is
    /// compared with a full replay after every fill, because one wrong copy is hidden again by the next replay.
    /// Quantities are also checked against a sum that does not use replay at all, which replay itself could get wrong.
    /// </summary>
    [Theory]
    [InlineData(101)]
    [InlineData(102)]
    [InlineData(103)]
    [InlineData(104)]
    [InlineData(105)]
    [InlineData(106)]
    public async Task RandomEffectsAmongFills_MatchAFullReplayAfterEveryFill(int seed)
    {
        const string future = "ESZ6";
        var random = new Random(seed);
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var clock = session.CreatedAt.AddHours(1);
        var lastFill = new Dictionary<string, DateTimeOffset>();
        var settledAt = session.CreatedAt;
        var settlementDay = DateOnly.FromDateTime(session.CreatedAt.UtcDateTime);
        var financed = new HashSet<DateOnly>();
        int late = 0, splits = 0, settlements = 0, charges = 0;
        var accepted = new List<(string Symbol, decimal Quantity, DateTimeOffset At)>();
        var applied = new List<PaperSessionSplitRecord>();

        for (var step = 0; step < 90; step++)
        {
            // A quarter of the steps share the previous timestamp: a fill goes before an effect on a tie.
            clock = clock.AddMinutes(random.Next(4) == 0 ? 0 : random.Next(1, 400));
            switch (random.Next(12))
            {
                case 0:
                    // Posted fills cannot be rewritten, so a split has to follow its symbol's last fill.
                    var symbol = $"SYM{random.Next(3)}";
                    var after = lastFill.GetValueOrDefault(symbol, session.CreatedAt).AddMinutes(1);
                    var ratio = new[] { 2m, 3m, 0.5m }[random.Next(3)];
                    var split = Split(symbol, ratio, after > clock ? after : clock);
                    var passedAt = accepted.FindIndex(item => item.At > split.EffectiveAt);
                    if (passedAt >= 0 && accepted.Skip(passedAt).Any(item => item.Symbol == symbol))
                    {
                        await FluentActions.Awaiting(() => service.RecordSplitAsync(session.SessionId, split)).Should().ThrowAsync<NotSupportedException>();
                        continue;
                    }

                    (await service.RecordSplitAsync(session.SessionId, split)).Should().BeTrue();
                    applied.Add(split);
                    splits++;
                    continue;
                case 1:
                    settledAt = new[] { clock, settledAt, lastFill.GetValueOrDefault(future, clock) }.Max();
                    settlementDay = settlementDay.AddDays(1);
                    (await service.RecordSettlementAsync(session.SessionId, PaperSessionSettlementRecord.Create(
                        PaperTradingPortfolio.DefaultAccountId, future, settlementDay, 6_000m + random.Next(-50, 50), settledAt))).Should().BeTrue();
                    settlements++;
                    continue;
                case 2:
                    // Yesterday's charge lands among the fills; tomorrow's stays behind them for a while.
                    var day = DateOnly.FromDateTime(clock.UtcDateTime).AddDays(random.Next(2));
                    if (day <= DateOnly.FromDateTime(session.CreatedAt.UtcDateTime) || !financed.Add(day))
                        continue;
                    (await service.RecordFinancingAsync(new PaperFinancingCharge(session.SessionId, PaperTradingPortfolio.DefaultAccountId,
                        day, 1m + random.Next(20), $"assessment-{day:yyyyMMdd}", "Margin charge", "operator"))).Should().BeTrue();
                    charges++;
                    continue;
            }

            ExecutionReport fill;
            if (random.Next(5) == 0)
            {
                // A future's late fill would change a settlement that is already posted.
                var at = clock > settledAt ? clock : settledAt.AddMinutes(1);
                fill = Future(random, future, at, $"f{step}");
            }
            else
            {
                var at = clock;
                if (random.Next(3) == 0)
                {
                    at = clock.AddMinutes(-random.Next(1, 1_500));
                    if (at < session.CreatedAt)
                        at = session.CreatedAt;
                    late++;
                }

                fill = Equity($"SYM{random.Next(3)}", random.Next(5) < 3 ? OrderSide.Buy : OrderSide.Sell,
                    random.Next(1, 20) * 2, 50m + random.Next(1, 5_000) / 100m, at, $"e{step}") with
                { Commission = random.Next(3) };
            }

            if (applied.Exists(split => split.Symbol == fill.Symbol && fill.Timestamp <= split.EffectiveAt
                    && accepted.Exists(item => item.At > split.EffectiveAt)))
            {
                await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId, fill)).Should().ThrowAsync<NotSupportedException>();
                await AssertMatchesReplayAsync(service, session.SessionId);
                continue;
            }

            if (lastFill.GetValueOrDefault(fill.Symbol) < fill.Timestamp)
                lastFill[fill.Symbol] = fill.Timestamp;
            await service.RecordFillAsync(session.SessionId, fill);
            accepted.Add((fill.Symbol, fill.Side == OrderSide.Buy ? fill.FilledQuantity : -fill.FilledQuantity, fill.Timestamp));
            await AssertMatchesReplayAsync(service, session.SessionId);
            foreach (var group in accepted.GroupBy(static item => item.Symbol))
            {
                var expected = group.Sum(item => applied.Where(split => split.Symbol == item.Symbol && item.At <= split.EffectiveAt)
                    .Aggregate(item.Quantity, static (quantity, split) => quantity * split.Ratio));
                Held(service, session.SessionId, group.Key).Should().Be(Math.Abs(expected));
            }
        }

        new[] { late, splits, settlements, charges }.Should().OnlyContain(count => count > 0, "the seed has to exercise every effect");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalWriteFailure_KeepsThePublishedBook_AndTheRetryAndLaterFillsAreRight(bool lateBehindASplit)
    {
        await using var service = Open();
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var start = session.CreatedAt;
        for (var i = 1; i <= 4; i++)
            await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Buy, 10m, 50m, start.AddMinutes(i), $"o{i}"));
        if (lateBehindASplit)
            (await service.RecordSplitAsync(session.SessionId, Split("SYM0", 2m, start.AddMinutes(10)))).Should().BeTrue();
        var ratio = lateBehindASplit ? 2m : 1m;
        var batches = Directory.GetDirectories(_root, "journal-batches", SearchOption.AllDirectories).Single();
        Directory.Move(batches, batches + "-aside");
        await File.WriteAllTextAsync(batches, "in the way");
        var fill = Equity("SYM0", OrderSide.Buy, 7m, 50m, start.AddMinutes(5), "o5");

        await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId, fill)).Should().ThrowAsync<Exception>();
        Quantity(service, session.SessionId, "SYM0").Should().Be(40m * ratio, "the unposted fill is not published");
        File.Delete(batches);
        Directory.Move(batches + "-aside", batches);

        await service.RecordFillAsync(session.SessionId, fill);
        Quantity(service, session.SessionId, "SYM0").Should().Be(47m * ratio);
        await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Sell, 3m, 50m, start.AddMinutes(20), "o6"));
        Quantity(service, session.SessionId, "SYM0").Should().Be(47m * ratio - 3m);
        await AssertMatchesReplayAsync(service, session.SessionId);
    }

    /// <summary>
    /// Without a durable journal a fill can be stored although recording it failed, and other fills go on.
    /// The retry has to put it where a restart puts it: at its stored place, before the fill that passed the split.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateFillStoredByAFailedAttempt_IsAppliedAtItsStoredPlaceOnRetry(bool cancelled)
    {
        var (store, faults) = OpenWithoutJournal();
        await using var service = new PaperSessionPersistenceService(NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var start = session.CreatedAt;
        await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(1), "first"));
        (await service.RecordSplitAsync(session.SessionId, Split("SYM0", 2m, start.AddMinutes(10)))).Should().BeTrue();
        var late = Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(5), "late");

        using var caller = new CancellationTokenSource();
        faults.AfterNextFillIsStored = cancelled ? caller.Cancel : static () => throw new IOException("Reported after the write.");
        await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId, late, caller.Token)).Should().ThrowAsync<Exception>();
        await service.RecordFillAsync(session.SessionId, Equity("SYM1", OrderSide.Buy, 10m, 25m, start.AddMinutes(20), "passes"));
        Held(service, session.SessionId, "SYM0").Should().Be(200m, "the failed fill is not in the book yet");

        await service.RecordFillAsync(session.SessionId, late);
        Held(service, session.SessionId, "SYM0").Should().Be(400m);
        await service.RecordFillAsync(session.SessionId, late);
        Held(service, session.SessionId, "SYM0").Should().Be(400m, "a second retry changes nothing");
        service.GetSessionFillHistory(session.SessionId).Select(static fill => fill.OrderId).Should().Equal("first", "late", "passes");
        await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId, late with { OrderId = "never stored" }))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*it was not recorded*");

        await using var restarted = Open();
        await restarted.InitialiseAsync();
        Held(restarted, session.SessionId, "SYM0").Should().Be(400m);
        Amounts(service).Should().Equal(Amounts(restarted));

        // Without a durable journal every rebuild assigns new entry ids.
        IEnumerable<string> Amounts(PaperSessionPersistenceService book) => book.GetLedger(session.SessionId)!.Journal.Select(static entry =>
            $"{entry.Timestamp:O}|{entry.Description}|" + string.Join(';', entry.Lines.Select(static line => $"{line.Account},{line.Debit},{line.Credit}")));
    }

    [Fact]
    public async Task LateFill_IsRefused_WhenTheFillThatPassedTheSplitIsOnlyStored()
    {
        var (store, faults) = OpenWithoutJournal();
        await using var service = new PaperSessionPersistenceService(NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var start = session.CreatedAt;
        await service.RecordFillAsync(session.SessionId, Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(1), "first"));
        (await service.RecordSplitAsync(session.SessionId, Split("SYM0", 2m, start.AddMinutes(10)))).Should().BeTrue();
        faults.AfterNextFillIsStored = static () => throw new IOException("Reported after the write.");
        var passes = Equity("SYM1", OrderSide.Buy, 10m, 25m, start.AddMinutes(20), "passes");
        await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId, passes)).Should().ThrowAsync<IOException>();

        await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId,
                Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(5), "late")))
            .Should().ThrowAsync<NotSupportedException>("a restart would replay it behind the split");

        await service.RecordFillAsync(session.SessionId, passes);
        await using var restarted = Open();
        await restarted.InitialiseAsync();
        foreach (var book in new[] { service, restarted })
        {
            Held(book, session.SessionId, "SYM0").Should().Be(200m);
            Held(book, session.SessionId, "SYM1").Should().Be(10m);
        }
    }

    [Fact]
    public async Task Split_ThatWouldMissALateFillThatIsOnlyStored_IsRefused()
    {
        var (store, faults) = OpenWithoutJournal();
        await using var service = new PaperSessionPersistenceService(NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await service.CreateSessionAsync(new("strategy", null, 5_000_000m));
        var start = session.CreatedAt;
        await service.RecordFillAsync(session.SessionId, Equity("SYM1", OrderSide.Buy, 10m, 25m, start.AddMinutes(20), "other"));
        faults.AfterNextFillIsStored = static () => throw new IOException("Reported after the write.");
        var late = Equity("SYM0", OrderSide.Buy, 100m, 50m, start.AddMinutes(5), "late");
        await FluentActions.Awaiting(() => service.RecordFillAsync(session.SessionId, late)).Should().ThrowAsync<IOException>();

        await FluentActions.Awaiting(() => service.RecordSplitAsync(session.SessionId, Split("SYM0", 2m, start.AddMinutes(10))))
            .Should().ThrowAsync<NotSupportedException>("a restart would replay the fill behind the split");

        await service.RecordFillAsync(session.SessionId, late);
        Held(service, session.SessionId, "SYM0").Should().Be(100m);
        service.GetRecordedSplitKeys(session.SessionId).Should().BeEmpty();
    }

    private (IPaperSessionStore Store, StoreFaults Faults) OpenWithoutJournal()
    {
        var store = DispatchProxy.Create<IPaperSessionStore, StoreFaults>();
        var faults = (StoreFaults)(object)store;
        faults.Inner = new JsonlFilePaperSessionStore(_root, NullLogger<JsonlFilePaperSessionStore>.Instance);
        return (store, faults);
    }

    /// <summary>The file store without journal support, so sessions have no durable journal, and with one fault to inject.</summary>
    public class StoreFaults : DispatchProxy
    {
        public IPaperSessionStore Inner { get; set; } = null!;

        /// <summary>Runs once, after the next fill is on disk and before the caller hears about it.</summary>
        public Action? AfterNextFillIsStored { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            "get_" + nameof(IPaperSessionStore.SupportsJournalBatches) => false,
            nameof(IPaperSessionStore.TryAppendFillAsync) => AppendAsync((Task<PaperSessionFillAppendResult>)targetMethod.Invoke(Inner, args)!),
            _ => targetMethod.Invoke(Inner, args)
        };

        private async Task<PaperSessionFillAppendResult> AppendAsync(Task<PaperSessionFillAppendResult> append)
        {
            var result = await append;
            var fault = AfterNextFillIsStored;
            AfterNextFillIsStored = null;
            fault?.Invoke();
            return result;
        }
    }

    private async Task AssertMatchesReplayAsync(PaperSessionPersistenceService service, string sessionId)
    {
        var copy = Path.Combine(Path.GetTempPath(), $"paper-incremental-copy-{Guid.NewGuid():N}");
        try
        {
            foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(copy, Path.GetRelativePath(_root, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }

            await using var replayed = Open(copy);
            await replayed.InitialiseAsync();
            Journal(service.GetLedger(sessionId)!).Should().Be(Journal(replayed.GetLedger(sessionId)!));
            var asOf = DateTimeOffset.UnixEpoch;
            JsonSerializer.Serialize(service.GetSession(sessionId)!.Portfolio! with { AsOf = asOf })
                .Should().Be(JsonSerializer.Serialize(replayed.GetSession(sessionId)!.Portfolio! with { AsOf = asOf }));
            Book(service, sessionId).Should().Be(Book(replayed, sessionId));
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }

    private static string Journal(IReadOnlyLedger ledger) => string.Join('\n', ledger.Journal.Select(static entry =>
        $"{entry.JournalEntryId:N}|{entry.Timestamp:O}|{entry.Description}|" +
        string.Join(';', entry.Lines.Select(static line => $"{line.EntryId:N},{line.Account},{line.Debit},{line.Credit}")) + "|" +
        string.Join(';', (entry.Metadata.Tags ?? new Dictionary<string, string>()).OrderBy(static tag => tag.Key, StringComparer.Ordinal)
            .Select(static tag => $"{tag.Key}={tag.Value}"))));

    // Exact quantities, open lots and realized gains, and every journal batch in the order it was produced.
    // Lot ids are left out: every rebuild of a book assigns new ones.
    private static string Book(PaperSessionPersistenceService service, string sessionId)
    {
        var (portfolio, journal) = service.PublishedProjectionForTest(sessionId)!;
        var positions = portfolio.Positions.Values.OrderBy(static position => position.Symbol, StringComparer.Ordinal)
            .Select(position => $"{position.Symbol}|{position.Quantity}|{position.RealizedPnl}|{JsonSerializer.Serialize(
                portfolio.GetPositionLots(position.Symbol).Select(static lot => lot with { LotId = "" }))}");
        return string.Join('\n', positions.Prepend($"{portfolio.Cash}|{portfolio.RealisedPnl}")
            .Concat(journal.Batches.Select(static batch => $"{batch.Purpose}|{batch.SourceId}|{batch.ComputeHash()}")));
    }

    // Exact and unsigned; IPosition.Quantity drops fractions.
    private static decimal Held(PaperSessionPersistenceService service, string sessionId, string symbol) =>
        service.GetActivePortfolio(sessionId)!.GetPositionLots(symbol).Sum(static lot => lot.OpenQuantity);

    private static decimal Quantity(PaperSessionPersistenceService service, string sessionId, string symbol) =>
        service.PublishedProjectionForTest(sessionId)!.Portfolio.GetPositionLots(symbol).Sum(static lot => lot.OpenQuantity);

    private static PaperSessionSplitRecord Split(string symbol, decimal ratio, DateTimeOffset at) => PaperSessionSplitRecord.Create(
        PaperTradingPortfolio.DefaultAccountId, symbol, Guid.NewGuid(), ratio, DateOnly.FromDateTime(at.UtcDateTime), at);

    private static ExecutionReport Equity(string symbol, OrderSide side, decimal quantity, decimal price, DateTimeOffset at, string id) => new()
    {
        OrderId = id,
        Symbol = symbol,
        Side = side,
        ReportType = ExecutionReportType.Fill,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = quantity,
        FilledQuantity = quantity,
        FillPrice = price,
        Commission = 0m,
        Timestamp = at,
        AssetClass = "Equity"
    };

    private static ExecutionReport Future(Random random, string symbol, DateTimeOffset at, string id) =>
        Equity(symbol, random.Next(2) == 0 ? OrderSide.Buy : OrderSide.Sell, 1m, 6_000m + random.Next(-50, 50), at, id) with
        {
            AssetClass = "Future",
            LotUnitKind = SecurityLotUnitKind.Contracts,
            LotMultiplier = 50m,
            BookedMoneyMultiplier = 50m,
            BookedVariationMargin = true
        };

    private static ExecutionReport Fill(Random random, DateTimeOffset at, string id)
    {
        var quantity = random.Next(1, 20);
        return new ExecutionReport
        {
            OrderId = id,
            Symbol = $"SYM{random.Next(4)}",
            Side = random.Next(2) == 0 ? OrderSide.Buy : OrderSide.Sell,
            ReportType = ExecutionReportType.Fill,
            OrderStatus = OrderStatus.Filled,
            OrderQuantity = quantity,
            FilledQuantity = quantity,
            FillPrice = 50m + random.Next(1, 5_000) / 100m,
            Commission = random.Next(3),
            Timestamp = at
        };
    }

    private PaperSessionPersistenceService Open(string? root = null) => new(
        NullLogger<PaperSessionPersistenceService>.Instance,
        new JsonlFilePaperSessionStore(root ?? _root, NullLogger<JsonlFilePaperSessionStore>.Instance));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
