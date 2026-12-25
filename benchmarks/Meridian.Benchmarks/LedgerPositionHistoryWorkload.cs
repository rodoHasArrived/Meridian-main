using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Benchmarks;

/// <summary>
/// One synthetic long-only trading account in its own schema of a disposable database: each lot has one
/// acquisition and two partial disposals at cost, and every one of those is a journal against the account's
/// cash. January to November is one period and December, the period reported on, is another. Rows are written directly with triggers off, because only the reads are measured.
/// </summary>
internal sealed class LedgerPositionHistoryWorkload(string connectionString) : IAsyncDisposable
{
    public const string FinancialAccountId = "bench-account";
    public const decimal OpeningCash = 1_000_000_000m;
    private static readonly DateTimeOffset OpenedAt = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions SnapshotOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Guid EarlierPeriodId = Id("period", 0);

    private readonly LedgerJournalStoreOptions _options = new()
    {
        ConnectionString = connectionString,
        SchemaName = $"bench_ledger_{Guid.NewGuid():N}"
    };

    public PostgresLedgerJournalStore Store { get; private set; } = null!;
    public LedgerAccount Cash { get; } = LedgerAccounts.CashFor(FinancialAccountId);
    public Guid BookId { get; } = Id("book", 0);
    public Guid PeriodId { get; } = Id("period", 1);
    public DateOnly AsOf { get; } = new(2026, 12, 31);

    /// <summary>Opening cash less the cost still held in every lot.</summary>
    public decimal ExpectedCash { get; private set; } = OpeningCash;

    public async Task CreateAsync(int positions, int lots)
    {
        await new LedgerMigrationRunner(_options).EnsureMigratedAsync();
        Store = new PostgresLedgerJournalStore(_options);
        await Store.SaveLedgerBookAsync(new LedgerBookRecord(BookId, "bench-fund", Id("node", 0),
            FundStructureNodeKindDto.Fund, "Benchmark book", "USD", OpenedAt, OpenedAt));
        await Store.SavePeriodAsync(new LedgerAccountingPeriod(EarlierPeriodId, BookId, 2026, 11, "January to November",
            new(2026, 1, 1), new(2026, 11, 30), "Open", OpenedAt, null, 0), 0);
        await Store.SavePeriodAsync(new LedgerAccountingPeriod(PeriodId, BookId, 2026, 12, "December",
            new(2026, 12, 1), AsOf, "Open", OpenedAt, null, 0), 0);

        var journals = new List<Journal> { new(Id("opening", 0), OpenedAt, null, OpeningCash, null) };
        var records = new List<(LedgerTaxLotRecord? Before, LedgerTaxLotRecord After, Journal Journal)>();
        for (var lot = 0; lot < lots; lot++)
        {
            var position = lot % positions;
            var security = Id("security", position);
            var carrying = new LedgerAccount("Securities", LedgerAccountType.Asset, $"SYN{position:00000}", FinancialAccountId, security);
            var price = 10m + lot % 97 * 0.25m;
            LedgerTaxLotRecord? previous = null;
            for (var version = 1; version <= 3; version++)
            {
                var at = OpenedAt.AddDays(lot % 100 + (version - 1) * 120).AddSeconds(lot);
                var signed = version == 1 ? -100m * price : 10m * price;
                var journal = new Journal(Id($"journal-{version}", lot), at, carrying, signed, Id($"batch-{version}", lot));
                var record = previous is null
                    ? Acquire(lot, security, Id("position", position), carrying, price, journal)
                    : previous with { OpenQuantity = previous.OpenQuantity - 10m, UpdatedAt = at, Version = version, LastMutationBatchId = journal.Batch };
                journals.Add(journal);
                records.Add((previous, record, journal));
                ExpectedCash += signed;
                previous = record;
            }
        }
        await InsertAsync(journals, records);
    }

    private LedgerTaxLotRecord Acquire(int lot, Guid security, Guid position, LedgerAccount carrying, decimal price, Journal journal)
    {
        var id = Id("lot", lot);
        var date = DateOnly.FromDateTime(journal.At.UtcDateTime);
        var evidence = new RetainedEvidenceIdentityDto($"lot:{id:D}", $"evidence://bench/{id:D}", new string('a', 64), "Synthetic",
            id.ToString("D"), "Accepted", "benchmark", journal.At, date, 1, journal.At, "benchmark", "OpenLotAcquisition", id.ToString("D"));
        return new LedgerTaxLotRecord(id, BookId, carrying, $"lot-{lot:000000}", date, 100m, 100m, price, "USD", journal.At, journal.At,
            journal.Id, evidence.EvidenceId, 1, journal.Batch, journal.Batch, security, position,
            Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, "USD", "USD", 1m, 100m * price, 100m * price, date, null, [evidence]));
    }

    private async Task InsertAsync(List<Journal> journals,
        List<(LedgerTaxLotRecord? Before, LedgerTaxLotRecord After, Journal Journal)> records)
    {
        string Snapshot(LedgerTaxLotRecord record) => JsonSerializer.Serialize(record, SnapshotOptions);
        var latest = records.Where(static r => r.After.Version == 3).Select(static r => r.After).ToArray();
        await ExecuteAsync("""
            set session_replication_role = replica;
            insert into {s}.journal_entries (journal_entry_id, aggregate_id, period_id, accounting_basis, accounting_policy_id,
                accounting_policy_version, posting_kind, occurred_at, description, metadata, created_at)
            select id, @book, case when at < '2026-12-01Z' then @earlier else @period end, 'Primary', 'bench', 'v1', 'Originating', at, 'Synthetic posting', jsonb_build_object(
                'activityType', 'trade-fill', 'fillId', id, 'idempotencyKey', 'bench:' || id,
                'effectiveDate', to_char(at at time zone 'UTC', 'YYYY-MM-DD'), 'financialAccountId', @account,
                'tags', (select jsonb_object_agg('source.tag' || n, id || '-' || n) from generate_series(1, 12) n)), at
            from unnest(@ids, @ats) j(id, at);

            insert into {s}.journal_legs (entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at, account_name,
                account_type, symbol, financial_account_id, account_security_id, debit, credit, description,
                transaction_currency, functional_currency, transaction_debit, transaction_credit, fx_rate_to_functional)
            select md5(id || '-' || leg.n)::uuid, id, leg.n, @book, case when at < '2026-12-01Z' then @earlier else @period end, at, leg.name, leg.kind, leg.symbol, @account, leg.security,
                greatest(leg.signed, 0), greatest(-leg.signed, 0), 'Synthetic posting',
                'USD', 'USD', greatest(leg.signed, 0), greatest(-leg.signed, 0), 1
            from unnest(@ids, @ats, @cash, @symbols, @securities) j(id, at, cash, symbol, security)
            cross join lateral (values
                (1, 'Cash', 'Asset', null, null::uuid, cash),
                (2, case when security is null then 'Capital' else 'Securities' end,
                    case when security is null then 'Equity' else 'Asset' end, symbol, security, -cash)) leg(n, name, kind, symbol, security, signed);
            """, command =>
        {
            command.Parameters.AddWithValue("book", BookId);
            command.Parameters.AddWithValue("earlier", EarlierPeriodId);
            command.Parameters.AddWithValue("period", PeriodId);
            command.Parameters.AddWithValue("account", FinancialAccountId);
            command.Parameters.AddWithValue("ids", journals.Select(static j => j.Id).ToArray());
            command.Parameters.AddWithValue("ats", journals.Select(static j => j.At.UtcDateTime).ToArray());
            command.Parameters.AddWithValue("cash", journals.Select(static j => j.Cash).ToArray());
            command.Parameters.AddWithValue("symbols", journals.Select(static j => j.Carrying?.Symbol).ToArray());
            command.Parameters.AddWithValue("securities", journals.Select(static j => j.Carrying?.SecurityId).ToArray());
        });
        await ExecuteAsync("""
            set session_replication_role = replica;
            insert into {s}.tax_lots (tax_lot_record_id, ledger_book_id, account_name, account_type, symbol, financial_account_id,
                account_security_id, lot_id, acquired_date, original_quantity, open_quantity, unit_cost, currency, created_at, updated_at,
                version, security_id, book_position_id, originating_mutation_batch_id, last_mutation_batch_id)
            select r."taxLotRecordId", @book, 'Securities', 'Asset', r.account ->> 'symbol', @account, (r.account ->> 'securityId')::uuid,
                r."lotId", r."acquiredDate", r."originalQuantity", r."openQuantity", r."unitCost", 'USD', r."createdAt", r."updatedAt",
                r.version, r."securityId", r."bookPositionId", r."originatingMutationBatchId", r."lastMutationBatchId"
            from unnest(@lots) l(json) cross join lateral jsonb_to_record(json::jsonb) r("taxLotRecordId" uuid, account jsonb, "lotId" text,
                "acquiredDate" date, "originalQuantity" numeric, "openQuantity" numeric, "unitCost" numeric, "createdAt" timestamptz,
                "updatedAt" timestamptz, version bigint, "securityId" uuid, "bookPositionId" uuid,
                "originatingMutationBatchId" uuid, "lastMutationBatchId" uuid);

            insert into {s}.atomic_tax_lot_posting_batches (mutation_batch_id, ledger_book_id, period_id, journal_entry_id, source_event_id,
                idempotency_key, canonical_fingerprint, expected_period_version, mutation_kind, retained_evidence, created_at, security_id, book_position_id,
                relief_method, policy_revision)
            select batch, @book, case when at < '2026-12-01Z' then @earlier else @period end, journal, batch, 'bench:' || batch, 'sha256:' || repeat('0', 64), 1,
                case when before is null then 'Acquisition' else 'Disposal' end, '[{}]', at,
                (after::jsonb ->> 'securityId')::uuid, (after::jsonb ->> 'bookPositionId')::uuid,
                case when before is not null then 'Fifo' end, case when before is not null then 'bench-fifo' end
            from unnest(@batches, @journals, @ats, @befores, @afters) m(batch, journal, at, before, after);

            insert into {s}.tax_lot_mutations (mutation_record_id, mutation_batch_id, mutation_kind, tax_lot_record_id, lot_id, selection_ordinal,
                quantity_before, quantity_delta, quantity_after, unit_cost, cost_basis, expected_version, result_version, selection_evidence_id,
                retained_evidence, journal_entry_id, source_event_id, lot_snapshot_before, lot_snapshot_after, recorded_at, security_id, book_position_id,
                relief_method, policy_revision)
            select md5('mutation-' || batch)::uuid, batch, case when before is null then 'Acquisition' else 'Disposal' end, r.lot, r.label, 0,
                r.was, r.now - r.was, r.now, r.cost, abs(r.now - r.was) * r.cost, r.version - 1, r.version, 'bench', '[{}]', journal, batch,
                before::jsonb, after::jsonb, at, r.security, r.position,
                case when before is not null then 'Fifo' end, case when before is not null then 'bench-fifo' end
            from unnest(@batches, @journals, @ats, @befores, @afters) m(batch, journal, at, before, after)
            cross join lateral (select (after::jsonb ->> 'taxLotRecordId')::uuid lot, after::jsonb ->> 'lotId' label,
                coalesce((before::jsonb ->> 'openQuantity')::numeric, 0) was, (after::jsonb ->> 'openQuantity')::numeric now,
                (after::jsonb ->> 'unitCost')::numeric cost, (after::jsonb ->> 'version')::bigint version,
                (after::jsonb ->> 'securityId')::uuid security, (after::jsonb ->> 'bookPositionId')::uuid position) r;
            set session_replication_role = origin;
            analyze {s}.journal_entries; analyze {s}.journal_legs; analyze {s}.tax_lots;
            analyze {s}.tax_lot_mutations; analyze {s}.atomic_tax_lot_posting_batches;
            """, command =>
        {
            command.Parameters.AddWithValue("book", BookId);
            command.Parameters.AddWithValue("earlier", EarlierPeriodId);
            command.Parameters.AddWithValue("period", PeriodId);
            command.Parameters.AddWithValue("account", FinancialAccountId);
            command.Parameters.AddWithValue("lots", latest.Select(Snapshot).ToArray());
            command.Parameters.AddWithValue("batches", records.Select(static r => r.Journal.Batch!.Value).ToArray());
            command.Parameters.AddWithValue("journals", records.Select(static r => r.Journal.Id).ToArray());
            command.Parameters.AddWithValue("ats", records.Select(static r => r.Journal.At.UtcDateTime).ToArray());
            command.Parameters.AddWithValue("befores", records.Select(r => r.Before is null ? null : Snapshot(r.Before)).ToArray());
            command.Parameters.AddWithValue("afters", records.Select(r => Snapshot(r.After)).ToArray());
        });
    }

    private async Task ExecuteAsync(string sql, Action<NpgsqlCommand>? bind = null)
    {
        // One private connection per call, so the trigger setting never reaches a pooled one.
        await using var connection = new NpgsqlConnection(_options.ConnectionString + ";Pooling=false");
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql.Replace("{s}", _options.SchemaName, StringComparison.Ordinal), connection)
        {
            CommandTimeout = 600
        };
        bind?.Invoke(command);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await ExecuteAsync("drop schema if exists {s} cascade");

    private static Guid Id(string kind, int n)
        => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{kind}-{n}")).AsSpan(0, 16));

    private sealed record Journal(Guid Id, DateTimeOffset At, LedgerAccount? Carrying, decimal Cash, Guid? Batch);
}
