using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Benchmarks;

/// <summary>
/// One durable ledger posting against a ledger that already retains <see cref="Journals"/> journals,
/// and the audit verification every posting runs first. Needs a disposable database in
/// <c>MERIDIAN_LEDGER_CONNECTION_STRING</c>; each run creates and drops its own schema.
/// Journals are copies of one real posting with four legs and fill-style lineage tags. Their audit
/// events are chained here independently of the store, so setup fails if the store reads the
/// retained hash format differently.
/// </summary>
[MemoryDiagnoser]
public class LedgerPostingAuditBenchmarks
{
    private const string ConnectionVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";
    private static readonly DateTimeOffset PostedAt = new(2026, 5, 20, 12, 0, 0, TimeSpan.Zero);

    private LedgerJournalStoreOptions _options = null!;
    private PostgresLedgerJournalStore _store = null!;
    private PostgresLedgerJournalStore _newestLinkStore = null!;
    private Guid _bookId;
    private Guid _periodId;

    [Params(1_000, 10_000)]
    public int Journals;

    [GlobalSetup]
    public async Task Setup()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException($"Set {ConnectionVariable} to a disposable PostgreSQL database.");

        _options = new LedgerJournalStoreOptions
        {
            ConnectionString = connectionString,
            SchemaName = $"bench_ledger_{Guid.NewGuid():N}"
        };
        await new LedgerMigrationRunner(_options).EnsureMigratedAsync();
        _store = new PostgresLedgerJournalStore(_options,
            postingAuthorities: static () => [new SyntheticAuthority("entity-lifecycle"), new SyntheticAuthority("intercompany")]);
        _newestLinkStore = new PostgresLedgerJournalStore(
            new LedgerJournalStoreOptions
            {
                ConnectionString = connectionString,
                SchemaName = _options.SchemaName,
                PostingAuditCheck = LedgerPostingAuditCheck.NewestLink
            },
            postingAuthorities: static () => [new SyntheticAuthority("entity-lifecycle"), new SyntheticAuthority("intercompany")]);

        _bookId = Guid.NewGuid();
        await _store.SaveLedgerBookAsync(new LedgerBookRecord(_bookId, "bench-fund", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Benchmark book", "USD", PostedAt, PostedAt));
        _periodId = (await _store.SavePeriodAsync(new LedgerAccountingPeriod(Guid.NewGuid(), _bookId, 2026, 5, "May 2026",
            new(2026, 5, 1), new(2026, 5, 31), "Open", PostedAt, null, 0), 0)).PeriodId;
        await _store.AppendAsync(CreateWrite());
        await CopyFirstJournalAsync();

        var verified = await _store.VerifyLedgerEventAuditAsync();
        if (verified.ChainedEvents != Journals + 1)
            throw new InvalidOperationException($"Expected {Journals + 1} chained events, verified {verified.ChainedEvents}.");
        await FullVerificationBatch();
        await NewestLinkVerificationBatch();
        var reopened = await new PostgresLedgerJournalStore(_options).VerifyLedgerEventAuditAsync();
        if (reopened.ChainedEvents != verified.ChainedEvents)
            throw new InvalidOperationException("A rolled-back benchmark batch changed the retained chain.");
    }

    [GlobalCleanup]
    public Task Cleanup() => ExecuteAsync("drop schema {s} cascade");

    [Benchmark]
    public Task PostJournal() => _store.AppendAsync(CreateWrite());

    /// <summary>
    /// One journal with 400 lines, such as a fee or income allocation across investors. Uses the short
    /// audit check of a deployment with scheduled full checks, so the lines are what takes the time.
    /// </summary>
    [Benchmark]
    public Task PostLongJournal() => _newestLinkStore.AppendAsync(CreateWrite(lines: 400));

    [Benchmark]
    public Task<LedgerEventAuditVerification> VerifyAudit() => _store.VerifyLedgerEventAuditAsync();

    // Model the ledger part of the direct-lending persistence batch: the caller owns one
    // serializable transaction and authority lease across all append calls. Roll back so
    // successive measured invocations retain the same historical population.
    [Benchmark]
    public Task FullVerificationBatch() => AppendBatchAndRollbackAsync(_store);

    [Benchmark]
    public Task NewestLinkVerificationBatch() => AppendBatchAndRollbackAsync(_newestLinkStore);

    private async Task AppendBatchAndRollbackAsync(ITransactionalLedgerJournalStore store)
    {
        var entries = Enumerable.Range(0, 10).Select(_ => CreateWrite()).ToArray();
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await using var authority = await store.AcquirePostingAuthorityAsync(connection, transaction, entries);
        foreach (var entry in entries)
            await store.AppendAsync(connection, transaction, entry);
        await transaction.RollbackAsync();
    }

    private LedgerJournalEntryWrite CreateWrite(int lines = 4)
    {
        var id = Guid.NewGuid();
        var fill = Guid.NewGuid();
        var tags = Enumerable.Range(1, 12).ToDictionary(static i => $"source.tag{i:00}", i => $"{fill:N}-{i:00}", StringComparer.OrdinalIgnoreCase);
        LedgerEntry Leg(string account, LedgerAccountType type, decimal debit, decimal credit) =>
            new(Guid.NewGuid(), id, PostedAt, new LedgerAccount(account, type), debit, credit, "Synthetic fill");
        LedgerEntry[] legs = Enumerable.Range(0, lines / 4).SelectMany(_ => new[]
        {
            Leg("Investments", LedgerAccountType.Asset, 1_234.56m, 0m),
            Leg("Cash", LedgerAccountType.Asset, 0m, 1_234.56m),
            Leg("Commissions", LedgerAccountType.Expense, 1.25m, 0m),
            Leg("Commissions payable", LedgerAccountType.Liability, 0m, 1.25m)
        }).ToArray();
        return new LedgerJournalEntryWrite(
            new JournalEntry(id, PostedAt, "Synthetic fill", legs,
            new JournalEntryMetadata(ActivityType: "trade-fill", FillId: fill, OrderId: Guid.NewGuid(),
                StrategyId: "benchmark", EffectiveDate: DateOnly.FromDateTime(PostedAt.UtcDateTime),
                IdempotencyKey: $"bench:{id:N}", Tags: tags)),
            Guid.NewGuid(), _periodId, LedgerBookId: _bookId);
    }

    private async Task CopyFirstJournalAsync()
    {
        // One transaction, so the integrity triggers admit each copied entry with its legs.
        await ExecuteAsync($$"""
            create temporary table copies on commit drop as
                select n, gen_random_uuid() as id, gen_random_uuid() as aggregate from generate_series(2, {{Journals}}) n;
            create temporary table template on commit drop as select * from {s}.journal_entries limit 1;
            insert into {s}.journal_entries
            select r.* from copies c cross join template t
            cross join lateral jsonb_populate_record(null::{s}.journal_entries, to_jsonb(t) || jsonb_build_object(
                'global_sequence', nextval(pg_get_serial_sequence('{s}.journal_entries', 'global_sequence')),
                'journal_entry_id', c.id, 'aggregate_id', c.aggregate,
                'metadata', t.metadata || jsonb_build_object('idempotencyKey', 'copy:' || c.id, 'fillId', gen_random_uuid()))) r
            order by c.n;
            insert into {s}.journal_legs
            select r.* from copies c
            cross join (select l.* from {s}.journal_legs l join template t using (journal_entry_id)) l
            cross join lateral jsonb_populate_record(null::{s}.journal_legs, to_jsonb(l) || jsonb_build_object(
                'entry_id', gen_random_uuid(), 'journal_entry_id', c.id, 'aggregate_id', c.aggregate)) r;
            """);

        var facts = new List<(Guid Id, string Snapshot)>();
        long sequence;
        string? previous;
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand(Sql("""
            set timezone = 'UTC'; set datestyle = 'ISO, YMD';
            select next_sequence, last_hash from {s}.ledger_event_audit_head;
            select j.journal_entry_id, jsonb_build_object('journal', to_jsonb(j), 'legs',
                (select jsonb_agg(to_jsonb(l) order by l.line_no) from {s}.journal_legs l
                 where l.journal_entry_id = j.journal_entry_id))::text
            from {s}.journal_entries j
            where not exists (select 1 from {s}.ledger_event_audit_events e where e.subject_id = j.journal_entry_id)
            order by j.global_sequence;
            """), connection))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            (sequence, previous) = (reader.GetInt64(0), reader.GetString(1));
            await reader.NextResultAsync();
            while (await reader.ReadAsync())
                facts.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        await using (var writer = await connection.BeginBinaryImportAsync(Sql("""
            copy {s}.ledger_event_audit_events (chain_sequence, subject_kind, subject_id, subject_version, action,
                recorded_at_utc, fact_snapshot, payload_hash, previous_hash, entry_hash) from stdin (format binary)
            """)))
        {
            foreach (var (id, snapshot) in facts)
            {
                var payload = Hash(string.Concat(new string?[]
                {
                    "ledger-event-v1", "journal", id.ToString("D"), "1", "JournalPosted", null, "unattributed",
                    PostedAt.ToString("O", CultureInfo.InvariantCulture), snapshot, null, null
                }.Select(static field => field is null ? "-1:" : $"{Encoding.UTF8.GetByteCount(field)}:{field}")));
                var entry = AccountingAuditChain.ComputeEntryHash(sequence, previous, payload);
                await writer.StartRowAsync();
                await writer.WriteAsync(sequence++, NpgsqlDbType.Bigint);
                await writer.WriteAsync("journal", NpgsqlDbType.Text);
                await writer.WriteAsync(id, NpgsqlDbType.Uuid);
                await writer.WriteAsync(1L, NpgsqlDbType.Bigint);
                await writer.WriteAsync("JournalPosted", NpgsqlDbType.Text);
                await writer.WriteAsync(PostedAt, NpgsqlDbType.TimestampTz);
                await writer.WriteAsync(snapshot, NpgsqlDbType.Text);
                await writer.WriteAsync(payload, NpgsqlDbType.Text);
                await writer.WriteAsync(previous!, NpgsqlDbType.Text);
                await writer.WriteAsync(entry, NpgsqlDbType.Text);
                previous = entry;
            }
            await writer.CompleteAsync();
        }
        await ExecuteAsync($"update {{s}}.ledger_event_audit_head set next_sequence = {sequence}, last_hash = '{previous}'");
        await ExecuteAsync("analyze {s}.journal_entries; analyze {s}.journal_legs; analyze {s}.ledger_event_audit_events");
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private string Sql(string sql) => sql.Replace("{s}", _options.SchemaName, StringComparison.Ordinal);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(Sql(sql), connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync();
    }

    private sealed record SyntheticAuthority(string ControlName) : ILedgerPostingAuthority
    {
        public Task<IAsyncDisposable> AcquireAsync(IReadOnlyList<LedgerPostingAuthorityContext> contexts, CancellationToken ct = default)
        {
            foreach (var context in contexts)
                context.Decisions.Add(new(ControlName, "benchmark", true, "Synthetic control for a disposable benchmark ledger."));
            return Task.FromResult<IAsyncDisposable>(EmptyLedgerAuthorityLease.Instance);
        }
    }
}
