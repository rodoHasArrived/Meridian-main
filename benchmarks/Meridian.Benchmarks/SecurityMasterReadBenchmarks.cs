using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Meridian.Benchmarks;

/// <summary>
/// Security Master reads against PostgreSQL: the whole-universe load, and the single-security
/// validation that every posted fill, reconciliation line and report-pack symbol runs through
/// <see cref="SecurityValidationGateService"/>. Needs a disposable database in
/// <c>MERIDIAN_SECURITY_MASTER_CONNECTION_STRING</c>; each run creates and drops its own schema.
/// Every security has four identifiers, two aliases and three retained definition events. Every 500th
/// pair shares one ISIN, and every tenth security's newest event holds an older classification.
/// </summary>
[MemoryDiagnoser]
public class SecurityMasterReadBenchmarks
{
    private const string ConnectionVariable = "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING";

    private SecurityMasterOptions _options = null!;
    private PostgresSecurityMasterStore _store = null!;
    private SecurityValidationService _validation = null!;
    private SecurityMasterClassificationDriftReportService _drift = null!;
    private PostgresSecurityMasterConflictService _conflicts = null!;
    private Guid[] _scope = [];
    private SecurityProjectionRecord[] _recheckScope = [];
    private Guid _unique;
    private Guid _duplicated;

    [Params(1_000, 5_000)]
    public int Securities;

    [GlobalSetup]
    public async Task Setup()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException($"Set {ConnectionVariable} to a disposable PostgreSQL database.");

        _options = new SecurityMasterOptions
        {
            ConnectionString = connectionString,
            Schema = $"bench_sm_{Guid.NewGuid():N}",
            PreloadProjectionCache = false
        };
        await new SecurityMasterMigrationRunner(_options).EnsureMigratedAsync();
        await SeedAsync();
        _store = new PostgresSecurityMasterStore(_options);
        _conflicts = new PostgresSecurityMasterConflictService(_store, _options,
            NullLogger<PostgresSecurityMasterConflictService>.Instance);
        _validation = new SecurityValidationService(_store, AssetClassValidatorRegistry.CreateDefault());
        _drift = new SecurityMasterClassificationDriftReportService(_store, new PostgresSecurityMasterEventStore(_options),
            NullLogger<SecurityMasterClassificationDriftReportService>.Instance);

        // Guard the workload: every row must load, and only the shared ISIN may report a duplicate.
        var universe = await _store.LoadAllAsync();
        if (universe.Count != Securities || universe.Any(static r => r.Identifiers.Count != 4 || r.Aliases.Count != 2))
            throw new InvalidOperationException("The seeded universe did not load completely.");
        _duplicated = universe.Single(static r => r.DisplayName == "Security 000500").SecurityId;
        _unique = universe.Single(static r => r.DisplayName == "Security 000250").SecurityId;
        if (!await HasDuplicateAsync(_duplicated) || await HasDuplicateAsync(_unique))
            throw new InvalidOperationException("The seeded duplicate ISIN was not reported as expected.");
        _scope = universe.OrderBy(static row => row.SecurityId).Take(100).Select(static row => row.SecurityId).ToArray();
        var fullConflicts = await RefreshOpenConflicts();
        var scopedConflicts = await ReadStoredConflict();
        var expectedPairs = Enumerable.Range(1, (Securities - 1) / 500).Select(i =>
        {
            var first = universe.Single(row => row.DisplayName == $"Security {i * 500:000000}").SecurityId;
            var second = universe.Single(row => row.DisplayName == $"Security {i * 500 + 1:000000}").SecurityId;
            return (first, second);
        }).ToArray();
        bool Matches(SecurityMasterConflict row, (Guid First, Guid Second) pair)
            => row.ConflictKind == SecurityMasterConflictKinds.IdentifierAmbiguity
                && Guid.TryParse(row.ValueB, out var other)
                && ((row.SecurityId == pair.First && other == pair.Second)
                    || (row.SecurityId == pair.Second && other == pair.First));
        if (fullConflicts.Count != expectedPairs.Length ||
            expectedPairs.Any(pair => fullConflicts.Count(row => Matches(row, pair)) != 1) ||
            scopedConflicts.Count != 1 || !Matches(scopedConflicts[0], expectedPairs[0]) ||
            !fullConflicts.Any(full => full.ConflictId == scopedConflicts[0].ConflictId))
            throw new InvalidOperationException("Retained conflict population did not agree with the refresh.");
        // A bounded recheck including one known claimant measures the ingest-side
        // path without changing economic terms between iterations.
        _recheckScope = universe.Where(row => row.SecurityId != _duplicated)
            .OrderBy(static row => row.SecurityId).Prepend(universe.Single(row => row.SecurityId == _duplicated))
            .Take(100).ToArray();
        try
        {
            await _conflicts.RecordConflictsForProjectionsAsync(
                [_recheckScope[0] with { Version = _recheckScope[0].Version - 1 }], CancellationToken.None);
            throw new InvalidOperationException("The stale conflict input was accepted.");
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("Security projections changed.", StringComparison.Ordinal))
        {
            // Required stale-revision refusal, not a successful reconciliation.
        }
        await RecheckHundredProjections();
        var recheckedConflicts = await ReadStoredConflict();
        if (recheckedConflicts.Count != 1 || recheckedConflicts[0].ConflictId != scopedConflicts[0].ConflictId)
            throw new InvalidOperationException("Scoped reconciliation changed a still-valid conflict.");
        var individual = await IndividualScopedDetails();
        var batch = await BatchedScopedDetails();
        if (individual.Count != _scope.Length || batch.Count != individual.Count ||
            individual.Any(pair => !batch.TryGetValue(pair.Key, out var value) ||
                JsonSerializer.Serialize(pair.Value) != JsonSerializer.Serialize(value)))
            throw new InvalidOperationException("Scoped projected details did not agree.");
        var drift = await ClassificationDriftReport();
        if (drift.SecuritiesScanned != Securities || drift.DriftedSecurityCount != Securities / 10 || drift.UnreadableCount != 0)
            throw new InvalidOperationException("The seeded classification drift was not reported as expected.");
    }

    [GlobalCleanup]
    public Task Cleanup() => ExecuteAsync($"drop schema {_options.Schema} cascade");

    [Benchmark]
    public Task<IReadOnlyList<SecurityProjectionRecord>> LoadAll() => _store.LoadAllAsync();

    [Benchmark]
    public Task<SecurityValidationReportDto> ValidateOne() => _validation.ValidateSecurityAsync(_unique);

    [Benchmark]
    public Task<SecurityValidationReportDto> ValidateOneWithDuplicate() => _validation.ValidateSecurityAsync(_duplicated);

    [Benchmark]
    public Task<SecurityClassificationDriftReportDto> ClassificationDriftReport() => _drift.BuildReportAsync();

    [Benchmark]
    public Task<IReadOnlyList<SecurityMasterConflict>> RefreshOpenConflicts()
        => _conflicts.GetOpenConflictsAsync(CancellationToken.None);

    [Benchmark]
    public Task<IReadOnlyList<SecurityMasterConflict>> ReadStoredConflict()
        => _conflicts.GetStoredOpenConflictsAsync(_duplicated, CancellationToken.None);

    [Benchmark]
    public Task RecheckOneProjection() => RecheckAsync(1);

    [Benchmark]
    public Task RecheckTenProjections() => RecheckAsync(10);

    [Benchmark]
    public Task RecheckHundredProjections() => RecheckAsync(100);

    private Task RecheckAsync(int count) =>
        _conflicts.RecordConflictsForProjectionsAsync(_recheckScope[..count], CancellationToken.None);

    [Benchmark]
    public async Task<IReadOnlyDictionary<Guid, SecurityDetailDto>> IndividualScopedDetails()
    {
        var result = new Dictionary<Guid, SecurityDetailDto>();
        foreach (var id in _scope)
            if (await _store.GetDetailAsync(id) is { } detail)
                result.Add(id, detail);
        return result;
    }

    [Benchmark]
    public Task<IReadOnlyDictionary<Guid, SecurityDetailDto>> BatchedScopedDetails()
        => _store.GetCurrentDetailsAsync(_scope);

    private async Task<bool> HasDuplicateAsync(Guid id)
        => (await _validation.ValidateSecurityAsync(id)).Issues
            .Any(static issue => issue.Code == "SM_DUPLICATE_CANONICAL_IDENTIFIER");

    private Task SeedAsync()
    {
        var s = _options.Schema;
        return ExecuteAsync($$"""
            insert into {{s}}.securities (
                security_id, asset_class, status, display_name, currency,
                primary_identifier_kind, primary_identifier_value, normalized_primary_identifier_value,
                common_terms, asset_specific_terms, provenance, version, effective_from)
            select md5('security-' || i)::uuid, 'Equity', 'Active', 'Security ' || lpad(i::text, 6, '0'), 'USD',
                   'Ticker', 'T' || i, 'T' || i,
                   '{"countryOfRisk":"US","currency":"USD","exchange":"XNYS","issuerName":"Synthetic Issuer","lotSize":1,"tickSize":0.01}',
                   '{"termsFormat":"flat","shareClass":"Common"}',
                   '{"sourceSystem":"benchmark","updatedBy":"benchmark"}', 1, '2026-01-01Z'
            from generate_series(1, {{Securities}}) i;

            insert into {{s}}.security_identifiers (
                security_id, identifier_kind, identifier_value, normalized_identifier_value,
                provider, normalized_provider, is_primary, valid_from, source)
            select md5('security-' || i)::uuid, k.kind, k.value, k.value, k.provider, k.provider,
                   k.kind = 'Ticker', '2026-01-01Z', 'benchmark'
            from generate_series(1, {{Securities}}) i
            cross join lateral (values
                ('Ticker', 'T' || i, null),
                ('Isin', 'US' || lpad((case when i % 500 = 1 and i > 1 then i - 1 else i end)::text, 10, '0'), null),
                ('Figi', 'BBG' || lpad(i::text, 9, '0'), null),
                ('ProviderSymbol', 'P' || i, 'POLYGON')) k(kind, value, provider);

            insert into {{s}}.security_aliases (
                alias_id, security_id, alias_kind, alias_value, normalized_alias_value, scope,
                created_by, created_at, valid_from)
            select md5('alias-' || i || '-' || n)::uuid, md5('security-' || i)::uuid, 'Ticker',
                   'A' || i || '-' || n, 'A' || i || '-' || n, 'Global', 'benchmark', '2026-01-01Z', '2026-01-01Z'
            from generate_series(1, {{Securities}}) i cross join generate_series(1, 2) n;

            insert into {{s}}.security_alias_revisions (
                alias_id, revision, security_id, alias_kind, alias_value, normalized_alias_value,
                scope, valid_from, is_enabled, recorded_by, recorded_at)
            select alias_id, 1, security_id, alias_kind, alias_value, normalized_alias_value,
                   scope, valid_from, is_enabled, created_by, created_at
            from {{s}}.security_aliases;

            insert into {{s}}.security_events (
                security_id, stream_version, event_type, event_timestamp, actor, payload, metadata, payload_type, payload_version)
            select md5('security-' || i)::uuid, n, 'SecurityAmended', '2026-01-01Z'::timestamptz + n * interval '1 day', 'benchmark',
                   '{{DefinitionPayload}}'::jsonb || jsonb_build_object('securityId', md5('security-' || i)::uuid, 'version', n,
                       'assetFamily', case when i % 10 = 0 then 'OlderFamily' else 'CommonEquity' end),
                   '{}', 'SecurityEconomicDefinition', 1
            from generate_series(1, {{Securities}}) i cross join generate_series(1, 3) n;

            analyze {{s}}.security_events;
            analyze {{s}}.securities; analyze {{s}}.security_identifiers;
            analyze {{s}}.security_aliases; analyze {{s}}.security_alias_revisions;
            """);
    }

    private static string DefinitionPayload
    {
        get
        {
            var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var empty = JsonSerializer.SerializeToElement(new { });
            return JsonSerializer.Serialize(new SecurityEconomicDefinitionRecord(Guid.Empty, "Equity", "CommonEquity", "Equity", "Equity",
                "Corporate", "US", SecurityStatusDto.Active, "Synthetic security", "USD",
                JsonSerializer.SerializeToElement(new { assetClass = "Equity", assetFamily = "CommonEquity", typeName = "Equity" }),
                JsonSerializer.SerializeToElement(new { displayName = "Synthetic security", currency = "USD", exchange = "XNYS", lotSize = 1, tickSize = 0.01m }),
                empty, JsonSerializer.SerializeToElement(new { sourceSystem = "benchmark", updatedBy = "benchmark", asOf = from }),
                1, from, null, [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "SYN", true, from)], null, null),
                SecurityMasterJsonContext.Default.SecurityEconomicDefinitionRecord);
        }
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
