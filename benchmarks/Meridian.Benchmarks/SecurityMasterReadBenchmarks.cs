using BenchmarkDotNet.Attributes;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Benchmarks;

/// <summary>
/// Security Master reads against PostgreSQL: the whole-universe load, and the single-security
/// validation that every posted fill, reconciliation line and report-pack symbol runs through
/// <see cref="SecurityValidationGateService"/>. Needs a disposable database in
/// <c>MERIDIAN_SECURITY_MASTER_CONNECTION_STRING</c>; each run creates and drops its own schema.
/// Every security has four identifiers and two aliases, and every 500th pair shares one ISIN.
/// </summary>
[MemoryDiagnoser]
public class SecurityMasterReadBenchmarks
{
    private const string ConnectionVariable = "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING";

    private SecurityMasterOptions _options = null!;
    private PostgresSecurityMasterStore _store = null!;
    private SecurityValidationService _validation = null!;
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
        _validation = new SecurityValidationService(_store, AssetClassValidatorRegistry.CreateDefault());

        // Guard the workload: every row must load, and only the shared ISIN may report a duplicate.
        var universe = await _store.LoadAllAsync();
        if (universe.Count != Securities || universe.Any(static r => r.Identifiers.Count != 4 || r.Aliases.Count != 2))
            throw new InvalidOperationException("The seeded universe did not load completely.");
        _duplicated = universe.Single(static r => r.DisplayName == "Security 000500").SecurityId;
        _unique = universe.Single(static r => r.DisplayName == "Security 000250").SecurityId;
        if (!await HasDuplicateAsync(_duplicated) || await HasDuplicateAsync(_unique))
            throw new InvalidOperationException("The seeded duplicate ISIN was not reported as expected.");
    }

    [GlobalCleanup]
    public Task Cleanup() => ExecuteAsync($"drop schema {_options.Schema} cascade");

    [Benchmark]
    public Task<IReadOnlyList<SecurityProjectionRecord>> LoadAll() => _store.LoadAllAsync();

    [Benchmark]
    public Task<SecurityValidationReportDto> ValidateOne() => _validation.ValidateSecurityAsync(_unique);

    [Benchmark]
    public Task<SecurityValidationReportDto> ValidateOneWithDuplicate() => _validation.ValidateSecurityAsync(_duplicated);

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

            analyze {{s}}.securities; analyze {{s}}.security_identifiers;
            analyze {{s}}.security_aliases; analyze {{s}}.security_alias_revisions;
            """);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
