using System.Diagnostics;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Storage.FundAccounts;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStoreTests
{
    private static readonly DateOnly StatementDay = new(2026, 6, 30);

    [FundAccountDatabaseFact]
    public async Task StatementLines_LargerThanOneCommand_KeepEveryValueAndTheDifferenceBetweenUnknownAndZero()
    {
        var store = CreateStore();
        var (bank, lines) = await BankStatementAsync(store, PostgresFundAccountStore.StatementLinesPerCommand * 2 + 1);
        lines[3] = lines[3] with { Reference = null, ClosingBalance = null, LineSequence = null };
        lines[4] = lines[4] with { ClosingBalance = 0m, Amount = 0.000001m };

        await store.InsertBankStatementBatchAsync(bank, lines);
        await store.InsertBankStatementBatchAsync(bank, lines);

        var retained = await store.GetBankStatementLinesAsync(bank.AccountId, null, null);
        retained.Should().BeEquivalentTo(lines);
        retained.Sum(line => line.Amount).Should().Be(lines.Sum(line => line.Amount));

        var custody = new CustodianStatementBatchDto(Guid.NewGuid(), bank.AccountId, StatementDay, "JPM", "csv",
            lines.Length, DateTimeOffset.UtcNow, "store-tests");
        var positions = lines.Select((_, i) => MakePositionLine(custody.BatchId, bank.AccountId, StatementDay, $"SYN{i:0000}", i % 2 == 0) with
        {
            Quantity = i + 0.123456m,
            CostBasis = (i % 3) switch { 0 => null, 1 => 0m, _ => i + 0.5m }
        }).ToArray();
        await store.InsertCustodianStatementBatchAsync(custody, positions);
        (await store.GetCustodianPositionsAsync(bank.AccountId, StatementDay)).Should().BeEquivalentTo(positions);
    }

    [FundAccountDatabaseFact]
    public async Task StatementLines_UseTheSameNumberOfCommandsForTenLinesAndNineHundred()
    {
        var store = CreateStore();
        var counts = new List<int>();
        foreach (var size in new[] { 10, 900 })
        {
            var (bank, lines) = await BankStatementAsync(store, size);
            var custody = new CustodianStatementBatchDto(Guid.NewGuid(), bank.AccountId, StatementDay, "JPM", "csv",
                size, DateTimeOffset.UtcNow, "store-tests");
            var positions = lines.Select((_, i) => MakePositionLine(custody.BatchId, bank.AccountId, StatementDay, $"SYN{i:0000}", false)).ToArray();
            counts.Add(await CountCommandsAsync(async () =>
            {
                await store.InsertBankStatementBatchAsync(bank, lines);
                await store.InsertCustodianStatementBatchAsync(custody, positions);
            }));
        }

        counts[0].Should().BePositive();
        counts[1].Should().Be(counts[0], "a statement's lines are stored together, not one command each");
    }

    [FundAccountDatabaseFact]
    public async Task StatementLines_RefusedInTheLastCommand_StoreNothing()
    {
        var store = CreateStore();
        var (first, firstLines) = await BankStatementAsync(store, 1);
        await store.InsertBankStatementBatchAsync(first, firstLines);
        var count = PostgresFundAccountStore.StatementLinesPerCommand + 1;
        var (bank, lines) = await BankStatementAsync(store, count, first.AccountId);
        lines[^1] = lines[^1] with { LineId = firstLines[0].LineId };

        await FluentActions.Awaiting(() => store.InsertBankStatementBatchAsync(bank, lines))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot change*");
        (await store.GetBankStatementLinesAsync(first.AccountId, null, null)).Should().BeEquivalentTo(firstLines);

        CustodianStatementBatchDto Custody(int size) => new(Guid.NewGuid(), first.AccountId, StatementDay, "JPM", "csv",
            size, DateTimeOffset.UtcNow, "store-tests");
        var held = Custody(1);
        var heldLine = MakePositionLine(held.BatchId, first.AccountId, StatementDay, "HELD", false);
        await store.InsertCustodianStatementBatchAsync(held, [heldLine]);
        var custody = Custody(count);
        var positions = lines.Select((_, i) => MakePositionLine(custody.BatchId, first.AccountId, StatementDay, $"SYN{i:0000}", false)).ToArray();
        positions[^1] = positions[^1] with { LineId = heldLine.LineId };
        await FluentActions.Awaiting(() => store.InsertCustodianStatementBatchAsync(custody, positions))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*already retained*");
        (await store.GetCustodianPositionsAsync(first.AccountId, StatementDay)).Should().ContainSingle().Which.Identifier.Should().Be("HELD");
    }

    [FundAccountDatabaseFact]
    public async Task StatementLines_RepeatedIdentity_IsComparedWithItsFirstOccurrence()
    {
        var store = CreateStore();
        var (same, sameLines) = await BankStatementAsync(store, 2);
        await store.InsertBankStatementBatchAsync(same, [.. sameLines, sameLines[0]]);
        (await store.GetBankStatementLinesAsync(same.AccountId, null, null)).Should().BeEquivalentTo(sameLines);

        var (changed, changedLines) = await BankStatementAsync(store, 2);
        await FluentActions.Awaiting(() => store.InsertBankStatementBatchAsync(changed, [.. changedLines, changedLines[0] with { Amount = 9m }]))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot change*");

        // In a feed the later occurrence supersedes the earlier one.
        var (feed, feedLines) = await BankStatementAsync(store, 2);
        await store.InsertBankStatementBatchAsync(feed with { IsTransactionFeed = true },
            [.. feedLines, feedLines[0] with { Amount = 9m, LineSequence = 3 }]);
        (await store.GetBankStatementLinesAsync(feed.AccountId, null, null))
            .Single(line => line.LineId == feedLines[0].LineId).Amount.Should().Be(9m);
    }

    [FundAccountDatabaseFact]
    public async Task StatementLineIndex_CoversLinesWithoutAnOrder_AndStillRefusesARepeatedOrder()
    {
        var store = CreateStore();
        var (bank, lines) = await BankStatementAsync(store, 3);
        lines[0] = lines[0] with { LineSequence = null };
        lines[1] = lines[1] with { LineSequence = null };
        await store.InsertBankStatementBatchAsync(bank, lines);

        await using var db = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using (var indexes = new NpgsqlCommand($"""
            SELECT count(*)
            FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
            JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=i.indkey[0]
            WHERE i.indrelid='{_fixture.Options.Schema}.bank_statement_line'::regclass AND a.attname='batch_id' AND i.indpred IS NULL
            """, db))
            (await indexes.ExecuteScalarAsync()).Should().Be(1L, "a partial index cannot find every line of a statement");

        var (repeated, repeatedLines) = await BankStatementAsync(store, 2);
        repeatedLines[1] = repeatedLines[1] with { LineSequence = 1 };
        await FluentActions.Awaiting(() => store.InsertBankStatementBatchAsync(repeated, repeatedLines))
            .Should().ThrowAsync<PostgresException>().Where(error => error.SqlState == PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public void ChunkByIdentity_KeepsOrderAndNeverRepeatsAnIdentityInOneCommand()
    {
        var ids = Enumerable.Range(0, 2_300).Select(_ => Guid.NewGuid()).ToList();
        ids.Insert(1_200, ids[1_100]);

        var chunks = PostgresFundAccountStore.ChunkByIdentity(ids, static id => id).ToArray();

        chunks.SelectMany(static chunk => chunk).Should().Equal(ids);
        chunks.Select(static chunk => chunk.Length).Should().Equal(1_000, 200, 1_000, 101);
        chunks.Should().OnlyContain(chunk => chunk.Distinct().Count() == chunk.Length);
        PostgresFundAccountStore.ChunkByIdentity(Array.Empty<Guid>(), static id => id).Should().BeEmpty();
    }

    private static async Task<(BankStatementBatchDto Batch, BankStatementLineDto[] Lines)> BankStatementAsync(
        PostgresFundAccountStore store, int count, Guid? accountId = null)
    {
        if (accountId is null)
        {
            var account = MakeAccount();
            await store.UpsertAccountAsync(account);
            accountId = account.AccountId;
        }
        var batch = new BankStatementBatchDto(Guid.NewGuid(), accountId.Value, StatementDay, "Bank", count, DateTimeOffset.UtcNow, "store-tests");
        var lines = Enumerable.Range(1, count).Select(i => new BankStatementLineDto(Guid.NewGuid(), batch.BatchId, batch.AccountId,
            StatementDay, StatementDay.AddDays(i % 3), i % 2 == 0 ? i + 0.01m : -i, "USD", "transaction", $"movement {i}", $"R{i}",
            1_000m + i, i, 1, StatementDay)).ToArray();
        return (batch, lines);
    }

    // Npgsql emits one client activity per command; the trace identity keeps parallel tests out of the count.
    private static async Task<int> CountCommandsAsync(Func<Task> action)
    {
        var count = 0;
        using var parent = new Activity("statement-line-commands").SetIdFormat(ActivityIdFormat.W3C).Start();
        var trace = parent.TraceId;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Npgsql",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace)
                    Interlocked.Increment(ref count);
            }
        };
        ActivitySource.AddActivityListener(listener);
        await action();
        return count;
    }
}
