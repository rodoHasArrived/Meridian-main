using System.Text.Json;
using FluentAssertions;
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
