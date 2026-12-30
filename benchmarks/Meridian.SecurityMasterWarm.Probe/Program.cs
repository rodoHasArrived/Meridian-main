// Measures the Security Master projection cache warm that host startup waits for. Uses only public API
// that exists before and after the change, so the same file runs on both revisions. See README.md.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

var connectionString = Environment.GetEnvironmentVariable("MERIDIAN_SM_WARM_BENCH_DB")
    ?? throw new InvalidOperationException("Set MERIDIAN_SM_WARM_BENCH_DB to a disposable local PostgreSQL database.");
var count = args.Length > 0 ? int.Parse(args[0]) : 2_000;
var runs = args.Length > 1 ? int.Parse(args[1]) : 5;
var only = args.Length > 2 ? args[2].Split(',') : null;

var options = new SecurityMasterOptions
{
    ConnectionString = connectionString,
    Schema = $"sm_warm_probe_{count}",
    PreloadProjectionCache = false
};
await using var data = NpgsqlDataSource.Create(connectionString);
await data.CreateCommand($"drop schema if exists {options.Schema} cascade").ExecuteNonQueryAsync();
await new SecurityMasterMigrationRunner(options).EnsureMigratedAsync();
await SeedAsync();

long commands = 0;
var counting = false;
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == "Npgsql",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => counting ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
    ActivityStopped = activity =>
    {
        if (activity.GetTagItem("db.query.text") is string)
            Interlocked.Increment(ref commands);
    }
};
ActivitySource.AddActivityListener(listener);

var store = new PostgresSecurityMasterStore(options);
var events = new PostgresSecurityMasterEventStore(options);
var rebuilder = new SecurityMasterAggregateRebuilder(events, new PostgresSecurityMasterSnapshotStore(options));

Console.WriteLine($"securities={count} runs={runs} runtime={Environment.Version} cpus={Environment.ProcessorCount}");
Console.WriteLine("operation,median_ms,min_ms,max_ms,commands,allocated_mb,output_sha256");
await MeasureAsync("load-all", async () => await store.LoadAllAsync());
await MeasureAsync("cache-warm", async () =>
{
    var cache = new SecurityMasterProjectionCache();
    await new SecurityMasterProjectionService(store, cache, rebuilder,
        NullLogger<SecurityMasterProjectionService>.Instance).WarmAsync();
    return cache.Snapshot().OrderBy(record => record.SecurityId).ToArray();
});
await PrepareQueueAndRebuildAsync();
var conflicts = new PostgresSecurityMasterConflictService(store, options, NullLogger<PostgresSecurityMasterConflictService>.Instance);
var expected = Enumerable.Range(1, count - 1).Count(index => index % 500 == 1 && index % 20 != 19);
await MeasureAsync("conflict-queue", async () =>
{
    // Detection stamps the first scan's time, and rows of one scan have no other order.
    var open = (await conflicts.GetOpenConflictsAsync(default)).OrderBy(row => row.ConflictId)
        .Select(row => row with { DetectedAt = default }).ToArray();
    return open.Length == expected ? open : throw new InvalidOperationException($"Expected {expected} conflicts, found {open.Length}.");
});
await MeasureAsync("scoped-rebuild", async () =>
{
    var cache = new SecurityMasterProjectionCache();
    var orchestrator = new SecurityMasterRebuildOrchestrator(events, store, cache, rebuilder,
        new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance),
        options, NullLogger<SecurityMasterRebuildOrchestrator>.Instance, conflicts);
    await orchestrator.RebuildAssetClassAsync("Equity");
    return cache.Snapshot().OrderBy(record => record.SecurityId).ToArray();
});
await data.CreateCommand($"drop schema {options.Schema} cascade").ExecuteNonQueryAsync();
return;

// Every 500th pair claims one ISIN. Added after the warm is measured, so its workload stays as first published.
// The disposable schema also needs the writer floor that a deployment sets before any rebuild.
async Task PrepareQueueAndRebuildAsync()
{
    await using var command = data.CreateCommand($"""
        insert into {options.Schema}.security_identifiers (security_id, identifier_kind, identifier_value,
            normalized_identifier_value, is_primary, valid_from, source)
        select security_id, 'Isin', isin, isin, false, '2020-01-01Z', 'synthetic'
        from (select security_id, 'US' || lpad((case when n % 500 = 1 then n - 1 else n end)::text, 10, '0') isin
              from (select security_id, substr(primary_identifier_value, 4)::int n from {options.Schema}.securities) numbered) claims;
        insert into {options.Schema}.security_master_terms_capability_floor (
            singleton, minimum_declared_mapping_version, minimum_kernel_version, change_record, updated_by)
        values (true, @mapping, @kernel, 'disposable-probe-schema', 'probe');
        analyze {options.Schema}.security_identifiers;
        """);
    command.Parameters.AddWithValue("mapping", SecurityVersionedTerms.DeclaredScheduleMappingVersion);
    command.Parameters.AddWithValue("kernel", ScheduleGenerator.KernelVersion);
    await command.ExecuteNonQueryAsync();
}

async Task MeasureAsync<T>(string name, Func<Task<T>> operation)
{
    if (only is not null && !only.Contains(name))
        return;

    // The untimed first run warms up, counts commands and hashes the output.
    Interlocked.Exchange(ref commands, 0);
    counting = true;
    var output = await operation();
    counting = false;
    var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(output)))[..16];
    var times = new double[runs];
    long allocated = 0;
    for (var run = 0; run < runs; run++)
    {
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        await operation();
        times[run] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        allocated += GC.GetTotalAllocatedBytes(precise: true) - before;
    }
    Array.Sort(times);
    Console.WriteLine(FormattableString.Invariant(
        $"{name},{times[runs / 2]:F1},{times[0]:F1},{times[^1]:F1},{commands},{allocated / runs / 1048576d:F2},{hash}"));
}

// Deterministic ids: a digest, so hash codes spread as they do for Guid.NewGuid.
static Guid Id(int index) => new(SHA256.HashData(Encoding.ASCII.GetBytes($"security-{index}")).AsSpan(0, 16));

static SecurityIdentifierDto Identifier(SecurityIdentifierKind kind, string value, int index, string? provider = null)
    => new(kind, value, kind == SecurityIdentifierKind.Ticker, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(index % 30), null, provider);

async Task SeedAsync()
{
    var asOf = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    await using var connection = await data.OpenConnectionAsync();
    var records = Enumerable.Range(0, count).Select(index => new SecurityProjectionRecord(
        Id(index), "Equity", index % 20 == 19 ? SecurityStatusDto.Inactive : SecurityStatusDto.Active,
        $"Synthetic issuer {index:D6} common stock", "USD", "Ticker", $"SYN{index:D6}",
        JsonSerializer.SerializeToElement(new { displayName = $"Synthetic issuer {index:D6} common stock", currency = "USD", countryOfRisk = "US", exchange = "XNAS", lotSize = 1m, tickSize = 0.01m }),
        JsonSerializer.SerializeToElement(new { schemaVersion = 1, termsFormat = "flat", shareClass = "A", votingRights = true }),
        JsonSerializer.SerializeToElement(new { sourceSystem = "synthetic", updatedBy = "probe", asOf }),
        3, asOf, null,
        [
            Identifier(SecurityIdentifierKind.Ticker, $"SYN{index:D6}", index),
            Identifier(SecurityIdentifierKind.PermId, $"PERM{index:D6}", index),
            Identifier(SecurityIdentifierKind.ProviderSymbol, $"SYN{index:D6}", index, "synthetic"),
            Identifier(SecurityIdentifierKind.InternalCode, $"INT-{index:D6}", index)
        ], [])).ToArray();

    await using (var writer = await connection.BeginBinaryImportAsync($"""
        copy {options.Schema}.securities (security_id, asset_class, status, display_name, currency, primary_identifier_kind,
            primary_identifier_value, normalized_primary_identifier_value, common_terms, asset_specific_terms, provenance,
            version, effective_from) from stdin (format binary)
        """))
    {
        foreach (var record in records)
        {
            await writer.WriteRowAsync(default, record.SecurityId, record.AssetClass, record.Status.ToString(), record.DisplayName,
                record.Currency, record.PrimaryIdentifierKind, record.PrimaryIdentifierValue, record.PrimaryIdentifierValue,
                record.CommonTerms, record.AssetSpecificTerms, record.Provenance, record.Version, record.EffectiveFrom.UtcDateTime);
        }
        await writer.CompleteAsync();
    }
    await using (var writer = await connection.BeginBinaryImportAsync($"""
        copy {options.Schema}.security_identifiers (security_id, identifier_kind, identifier_value, normalized_identifier_value,
            provider, normalized_provider, is_primary, valid_from, source) from stdin (format binary)
        """))
    {
        foreach (var record in records)
        {
            foreach (var identifier in record.Identifiers)
            {
                await writer.WriteRowAsync(default, record.SecurityId, identifier.Kind.ToString(), identifier.Value,
                    SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value), identifier.Provider,
                    identifier.Provider?.ToUpperInvariant(), identifier.IsPrimary, identifier.ValidFrom.UtcDateTime, "synthetic");
            }
        }
        await writer.CompleteAsync();
    }
    await using (var command = connection.CreateCommand())
    {
        // One alias on every fifth security, with its recorded revision.
        command.CommandText = $"""
            insert into {options.Schema}.security_aliases (alias_id, security_id, alias_kind, alias_value, normalized_alias_value,
                scope, created_by, created_at, valid_from)
            select md5(security_id::text)::uuid, security_id, 'Ticker', 'OLD' || primary_identifier_value, 'OLD' || primary_identifier_value,
                'Global', 'probe', '2020-01-01Z', '2020-01-01Z'
            from {options.Schema}.securities where right(primary_identifier_value, 1) in ('0', '5');
            insert into {options.Schema}.security_alias_revisions (alias_id, revision, security_id, alias_kind, alias_value,
                normalized_alias_value, scope, valid_from, is_enabled, recorded_by, recorded_at)
            select alias_id, 1, security_id, alias_kind, alias_value, normalized_alias_value, scope, valid_from, is_enabled, 'probe', created_at
            from {options.Schema}.security_aliases;
            """;
        await command.ExecuteNonQueryAsync();
    }
    // Snapshot at version 1 plus three retained events, two of them after the snapshot.
    await using (var writer = await connection.BeginBinaryImportAsync($"""
        copy {options.Schema}.security_snapshots (security_id, version, snapshot_timestamp, payload) from stdin (format binary)
        """))
    {
        foreach (var record in records)
            await writer.WriteRowAsync(default, record.SecurityId, 1L, asOf.UtcDateTime, Payload(record, 1));
        await writer.CompleteAsync();
    }
    await using (var writer = await connection.BeginBinaryImportAsync($"""
        copy {options.Schema}.security_events (security_id, stream_version, event_type, event_timestamp, actor, payload, payload_type, payload_version)
        from stdin (format binary)
        """))
    {
        foreach (var record in records)
        {
            for (var version = 1; version <= 3; version++)
            {
                await writer.WriteRowAsync(default, record.SecurityId, (long)version, version == 1 ? "SecurityCreated" : "TermsAmended",
                    asOf.UtcDateTime, "probe", Payload(record, version), SecurityMasterEventPayloads.LegacyProjection,
                    SecurityMasterEventPayloads.LegacyProjectionVersion);
            }
        }
        await writer.CompleteAsync();
    }
    await using var analyze = connection.CreateCommand();
    analyze.CommandText = "vacuum analyze";
    await analyze.ExecuteNonQueryAsync();
}

// The flat projection payload, the one replayable family with a public type.
static JsonElement Payload(SecurityProjectionRecord record, long version)
    => JsonSerializer.SerializeToElement(record with
    {
        Version = version,
        DisplayName = version == 3 ? record.DisplayName : $"{record.DisplayName} v{version}"
    }, SecurityMasterJsonContext.Default.SecurityProjectionRecord);
