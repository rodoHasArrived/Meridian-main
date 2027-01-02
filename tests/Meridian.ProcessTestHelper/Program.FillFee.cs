using System.Text.Json;
using Meridian.Execution.Events;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Meridian.ProcessTestHelper;

internal static partial class Program
{
    private sealed record FillFeeCrashRequest(TradeFillLedgerPostingContext Context, TradeExecutedEvent Fill,
        LedgerJournalEntryWrite Fee);

    private static async Task<int> RunFillFeeUntilKilledAsync(IReadOnlyList<string> args)
    {
        RequireArgumentCount(args, 5);
        var request = JsonSerializer.Deserialize<FillFeeCrashRequest>(await File.ReadAllTextAsync(args[1]))
            ?? throw new InvalidDataException("Synthetic fill request is missing.");
        var connectionString = Environment.GetEnvironmentVariable("MERIDIAN_TEST_FILL_CRASH_CONNECTION")
            ?? throw new InvalidOperationException("Synthetic test connection is missing.");
        await using var wal = new WalTradeFillPostingStore(new TradeFillPostingStoreOptions(args[2], request.Context),
            NullLogger<WalTradeFillPostingStore>.Instance);
        var acceptance = await wal.AcceptAsync(request.Fill);
        if (!acceptance.ShouldEnqueue)
            throw new InvalidOperationException("Synthetic fill was not newly accepted.");
        var ledger = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions
        {
            ConnectionString = connectionString,
            SchemaName = args[3]
        }, postingAuthorities: () => [new CrashFixtureAuthority("entity-lifecycle", request.Fee),
            new CrashFixtureAuthority("intercompany", request.Fee)]);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await using var authority = await ledger.AcquirePostingAuthorityAsync(connection, transaction, [request.Fee]);
        await ledger.AppendAsync(connection, transaction, request.Fee);
        // The parent observes the marker then terminates this producer. Neither the
        // transaction nor its WAL is disposed gracefully; no completion is published.
        await File.WriteAllTextAsync(args[4], "fee-staged");
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }
    // Matches the parent ledger fixture's synthetic prerequisite, restricted to the one
    // expected fee write. This is test-only and does not exercise real legal-entity controls.
    private sealed record CrashFixtureAuthority(string ControlName, LedgerJournalEntryWrite Fee) : ILedgerPostingAuthority
    {
        public Task<IAsyncDisposable> AcquireAsync(IReadOnlyList<LedgerPostingAuthorityContext> contexts,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var context in contexts)
            {
                if (context.Write.Entry.JournalEntryId != Fee.Entry.JournalEntryId
                    || context.Book.LedgerBookId != Fee.LedgerBookId)
                    throw new InvalidOperationException("Unexpected synthetic posting authority scope.");
                context.Decisions.Add(new(ControlName, "historical-financial-fixture", true,
                    "Synthetic test-only prerequisite for the interrupted commission."));
            }
            return Task.FromResult<IAsyncDisposable>(EmptyLedgerAuthorityLease.Instance);
        }
    }
}
