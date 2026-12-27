using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Batched universe reads return what one read per security returned, and validating one security
/// reports what validating it against the whole universe reports, without loading the universe.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterUniverseReadPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private static readonly DateTimeOffset Past = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Expired = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Future = new(2999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [SecurityMasterDatabaseFact]
    public async Task LoadAll_MatchesOneReadPerSecurity_AcrossChunks_WithABoundedCommandCount()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        await SeedBulkAsync(1_100);

        IReadOnlyList<SecurityProjectionRecord> all = [];
        var commands = await RecordCommandsAsync(async () => all = await store.LoadAllAsync());
        var active = await store.LoadActiveAsync();

        all.Count.Should().BeGreaterThanOrEqualTo(1_100);
        commands.Should().HaveCount(1 + (4 * (int)Math.Ceiling(all.Count / 500d)));
        all.Select(static r => r.SecurityId).Should().Equal(await ReadIdsInDisplayNameOrderAsync());
        active.Should().NotBeEmpty().And.HaveCountLessThan(all.Count);
        active.Select(static r => r.SecurityId).Should().Equal(
            all.Where(static r => r.Status == SecurityStatusDto.Active).Select(static r => r.SecurityId));

        var activeById = active.ToDictionary(static r => r.SecurityId);
        foreach (var record in all)
        {
            var single = await store.GetProjectionAsync(record.SecurityId);
            var expected = JsonSerializer.Serialize(single);
            JsonSerializer.Serialize(record).Should().Be(expected);
            Stamp(record).Should().Be(Stamp(single!));
            if (activeById.TryGetValue(record.SecurityId, out var activeRecord))
                JsonSerializer.Serialize(activeRecord).Should().Be(expected);
        }

        static long Stamp(SecurityProjectionRecord record)
            => record.Aliases.Should().BeOfType<SecurityAliasSnapshot>().Which.RevisionStamp;
    }

    [SecurityMasterDatabaseFact]
    public async Task LoadAll_AmendmentCommittedDuringTheLoad_IsNotSeenInPart()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var record = Projection("SNAP", Identifier(SecurityIdentifierKind.InternalCode, "SNAP-BEFORE"));
        await store.UpsertProjectionAsync(record);

        using var scope = new Activity("SecurityMaster.LoadAll").Start();
        var amended = false;
        using var listener = Listen(scope, onStopped: sql =>
        {
            if (amended || !sql.Contains(".securities where security_id = any", StringComparison.Ordinal))
                return;
            amended = true;
            using var writer = new NpgsqlConnection(fixture.Options.ConnectionString);
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText = $"""
                update {fixture.Options.Schema}.securities set version = 2 where security_id = @id;
                update {fixture.Options.Schema}.security_identifiers set identifier_value = 'SNAP-AFTER',
                    normalized_identifier_value = 'SNAP-AFTER'
                where security_id = @id and identifier_kind = 'InternalCode';
                """;
            command.Parameters.AddWithValue("id", record.SecurityId);
            command.ExecuteNonQuery();
        });

        var loaded = (await store.LoadAllAsync()).Single(r => r.SecurityId == record.SecurityId);

        amended.Should().BeTrue();
        loaded.Version.Should().Be(1);
        loaded.Identifiers.Select(static i => i.Value).Should().Contain("SNAP-BEFORE").And.NotContain("SNAP-AFTER");
    }

    [SecurityMasterDatabaseFact]
    public async Task ValidateSecurity_ReportsWhatTheWholeUniverseReports_ForEveryDuplicateShape()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var validation = new SecurityValidationService(store, AssetClassValidatorRegistry.CreateDefault());
        SecurityProjectionRecord[] seeded =
        [
            // Same ISIN written with different case and separators, once on an inactive security.
            Projection("DUP-A", Identifier(SecurityIdentifierKind.Isin, "US0378331005")),
            Projection("DUP-B", Identifier(SecurityIdentifierKind.Isin, "us-0378 331005", provider: "vendor")),
            Projection("DUP-C", Identifier(SecurityIdentifierKind.Isin, "US0378331005")) with { Status = SecurityStatusDto.Inactive },
            // The value was held once or is not yet in force: no active duplicate.
            Projection("WINDOW-A", Identifier(SecurityIdentifierKind.Figi, "BBG000B9XRY4")),
            Projection("WINDOW-B", Identifier(SecurityIdentifierKind.Figi, "BBG000B9XRY4", validTo: Expired)),
            Projection("WINDOW-C", Identifier(SecurityIdentifierKind.Figi, "BBG000B9XRY4", validFrom: Future)),
            // Provider symbols collide only within one provider.
            Projection("PROV-A", Identifier(SecurityIdentifierKind.ProviderSymbol, "XYZ", provider: "alpha")),
            Projection("PROV-B", Identifier(SecurityIdentifierKind.ProviderSymbol, "xyz", provider: " ALPHA ")),
            Projection("PROV-C", Identifier(SecurityIdentifierKind.ProviderSymbol, "XYZ", provider: "beta")),
            Projection("PROV-D", Identifier(SecurityIdentifierKind.ProviderSymbol, "XYZ")),
            // Kinds that are legitimately shared are never duplicates.
            Projection("SHARED-A", Identifier(SecurityIdentifierKind.Cik, "320193"), Identifier(SecurityIdentifierKind.InternalCode, "IC-1")),
            Projection("SHARED-B", Identifier(SecurityIdentifierKind.Cik, "320193"), Identifier(SecurityIdentifierKind.InternalCode, "ic-1")),
            // Values that normalize to nothing still collide with each other.
            Projection("BLANK-A", Identifier(SecurityIdentifierKind.Cusip, "---")),
            Projection("BLANK-B", Identifier(SecurityIdentifierKind.Cusip, "- -"))
        ];
        foreach (var record in seeded)
            await store.UpsertProjectionAsync(record);

        var universe = await store.LoadAllAsync();
        var duplicates = new Dictionary<string, int>();
        foreach (var seed in seeded)
        {
            var scoped = await validation.ValidateSecurityAsync(seed.SecurityId);
            var full = validation.ValidateRecord(
                universe.Single(r => r.SecurityId == seed.SecurityId), universe, scoped.EvaluatedAtUtc);

            JsonSerializer.Serialize(scoped.Issues).Should().Be(JsonSerializer.Serialize(full.Issues), seed.DisplayName);
            scoped.HasBlockingIssues.Should().Be(full.HasBlockingIssues, seed.DisplayName);
            duplicates[seed.DisplayName] = scoped.Issues
                .Where(static i => i.Code is "SM_DUPLICATE_CANONICAL_IDENTIFIER" or "SM_PROVIDER_SYMBOL_CONFLICT")
                .Sum(static i => i.EvidenceLinks.Count);
        }

        // Stated independently of the rule, so an equal pair of wrong answers cannot pass.
        duplicates.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["DUP-A"] = 2,
            ["DUP-B"] = 2,
            ["DUP-C"] = 2,
            ["WINDOW-A"] = 0,
            ["WINDOW-B"] = 0,
            ["WINDOW-C"] = 0,
            ["PROV-A"] = 1,
            ["PROV-B"] = 1,
            ["PROV-C"] = 0,
            ["PROV-D"] = 0,
            ["SHARED-A"] = 1,
            ["SHARED-B"] = 1,
            ["BLANK-A"] = 1,
            ["BLANK-B"] = 1
        });

        // Four queries for the record, one for candidate ids, four for however many candidates there are.
        (await RecordCommandsAsync(() => validation.ValidateSecurityAsync(seeded[0].SecurityId))).Should().HaveCount(9);
        (await RecordCommandsAsync(() => validation.ValidateSecurityAsync(seeded[8].SecurityId))).Should().HaveCount(5);
    }

    private static async Task<IReadOnlyCollection<string>> RecordCommandsAsync(Func<Task> action)
    {
        using var scope = new Activity("SecurityMaster.RecordCommands").Start();
        var activities = new ConcurrentQueue<Activity>();
        // Record on start: Npgsql does not stop the activity of a reader closed before its last row was passed.
        using var listener = Listen(scope, onStarted: activities.Enqueue);
        await action();
        return activities.Select(static a => a.GetTagItem("db.query.text")).OfType<string>().ToArray();
    }

    private static ActivityListener Listen(
        Activity scope, Action<Activity>? onStarted = null, Action<string>? onStopped = null)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.SpanId == scope.SpanId ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStarted = activity =>
            {
                if (activity.Parent == scope)
                    onStarted?.Invoke(activity);
            },
            ActivityStopped = activity =>
            {
                if (activity.Parent == scope && activity.GetTagItem("db.query.text") is string sql)
                    onStopped?.Invoke(sql);
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static SecurityIdentifierDto Identifier(
        SecurityIdentifierKind kind, string value, string? provider = null, DateTimeOffset? validFrom = null, DateTimeOffset? validTo = null)
        => new(kind, value, IsPrimary: false, validFrom ?? Past, validTo, provider);

    private static SecurityProjectionRecord Projection(string name, params SecurityIdentifierDto[] identifiers)
    {
        var ticker = $"{name}-{Guid.NewGuid():N}";
        return new SecurityProjectionRecord(
            Guid.NewGuid(), "Equity", SecurityStatusDto.Active, name, "USD", "Ticker", ticker,
            JsonSerializer.SerializeToElement(new { displayName = name, currency = "USD" }),
            JsonSerializer.SerializeToElement(new { schemaVersion = 1, termsFormat = "flat", shareClass = "Common" }),
            JsonSerializer.SerializeToElement(new { sourceSystem = "test", updatedBy = "test" }),
            Version: 1, Past, EffectiveTo: null,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, IsPrimary: true, Past), .. identifiers],
            []);
    }

    private async Task<Guid[]> ReadIdsInDisplayNameOrderAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"select array_agg(security_id order by display_name) from {fixture.Options.Schema}.securities";
        return (Guid[])(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Every third security is inactive; every fifth has no identifiers or aliases.</summary>
    private async Task SeedBulkAsync(int count)
    {
        var s = fixture.Options.Schema;
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $$"""
            insert into {{s}}.securities (
                security_id, asset_class, status, display_name, currency,
                primary_identifier_kind, primary_identifier_value, normalized_primary_identifier_value,
                common_terms, asset_specific_terms, provenance, version, effective_from)
            select md5('bulk-' || i)::uuid, 'Equity', case when i % 3 = 0 then 'Inactive' else 'Active' end,
                   'Bulk ' || md5(i::text), 'USD', 'Ticker', 'BULK' || i, 'BULK' || i,
                   '{"countryOfRisk":"US"}', '{"termsFormat":"flat"}', '{}', i, now()
            from generate_series(1, {{count}}) i;

            insert into {{s}}.security_identifiers (
                security_id, identifier_kind, identifier_value, normalized_identifier_value, is_primary, valid_from, source)
            select md5('bulk-' || i)::uuid, k, k || i, upper(k || i), k = 'Ticker', now(), 'test'
            from generate_series(1, {{count}}) i cross join unnest(array['Ticker', 'InternalCode']) k
            where i % 5 <> 0;

            insert into {{s}}.security_aliases (
                alias_id, security_id, alias_kind, alias_value, normalized_alias_value, scope, created_by, created_at, valid_from)
            select md5('alias-' || i || '-' || n)::uuid, md5('bulk-' || i)::uuid, 'Ticker', 'OLD' || i || '-' || n,
                   'OLD' || i || '-' || n, 'Global', 'test', now(), now()
            from generate_series(1, {{count}}) i cross join generate_series(1, 2) n where i % 5 <> 0;

            insert into {{s}}.security_alias_revisions (
                alias_id, revision, security_id, alias_kind, alias_value, normalized_alias_value,
                scope, valid_from, is_enabled, recorded_by, recorded_at)
            select a.alias_id, r, a.security_id, a.alias_kind, a.alias_value, a.normalized_alias_value,
                   a.scope, a.valid_from, a.is_enabled, a.created_by, a.created_at
            from {{s}}.security_aliases a cross join generate_series(1, 3) r where a.alias_value like 'OLD%-1';
            """;
        await command.ExecuteNonQueryAsync();
    }
}
