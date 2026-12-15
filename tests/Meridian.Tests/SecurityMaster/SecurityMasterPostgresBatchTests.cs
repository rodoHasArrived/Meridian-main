using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Npgsql;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityMasterPostgresBatchTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task CurrentDetails_PreserveScalarReadsAndMutationVisibility()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var ids = await SeedAsync(3);
        var missing = Guid.NewGuid();
        var batch = await store.GetCurrentDetailsAsync([ids[2], ids[0], missing, ids[0], ids[1]]);
        batch.Keys.Should().BeEquivalentTo(ids);
        foreach (var id in ids)
        {
            var scalar = await store.GetDetailAsync(id);
            JsonSerializer.Serialize(batch[id]).Should().Be(JsonSerializer.Serialize(scalar));
            batch[id].Aliases.Should().BeOfType<SecurityAliasSnapshot>().Which.RevisionStamp
                .Should().Be(id == ids[0] ? 2 : 0);
        }

        await PostgresSecurityMasterMutation.ExecuteCanonicalAsync(fixture.Options, ids[0], async () =>
        {
            await using (var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(fixture.Options, default))
            {
                await using var command = lease.Connection.CreateCommand();
                command.CommandText = $"update {fixture.Options.Schema}.securities set version = 7 where security_id = @id";
                command.Parameters.AddWithValue("id", ids[0]);
                await command.ExecuteNonQueryAsync();
            }
            var current = await store.GetCurrentDetailsAsync(ids);
            current[ids[0]].Version.Should().Be(7);
            current[ids[1]].Version.Should().Be(1);
            return true;
        });

        (await store.GetCurrentDetailsAsync([])).Should().BeEmpty();
        (await store.GetCurrentDetailsAsync([missing])).Should().BeEmpty();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetCurrentDetailsAsync(new Guid[257]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.GetCurrentDetailsAsync(ids, new CancellationToken(canceled: true)));
    }

    [SecurityMasterDatabaseFact]
    public async Task PreparedLookup_ResolvesThreeThousandMatchingIdentitiesInFortyEightCommands()
    {
        var ids = await SeedAsync(3000);
        var events = Substitute.For<ISecurityMasterEventStore>();
        var service = new SecurityMasterQueryService(events, new PostgresSecurityMasterStore(fixture.Options),
            new SecurityMasterAggregateRebuilder(events, Substitute.For<ISecurityMasterSnapshotStore>()));
        var lookup = new SecurityMasterSecurityReferenceLookup(service);

        using var scope = new Activity("SecurityMaster.Batch").Start();
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.SpanId == scope.SpanId ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStarted = activity =>
            {
                if (activity.Parent == scope)
                    activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        foreach (var group in ids.Chunk(ICurrentSecurityBatchReader.MaxBatchSize))
        {
            var prepared = await lookup.PrepareAsync(group, default);
            foreach (var id in group)
            {
                var reference = await prepared.GetByCanonicalAsync(new SecurityReferenceLookupRequest(
                    SecurityId: id, Symbol: id.ToString("N"), Venue: "XNAS"));
                reference!.SecurityId.Should().Be(id);
                reference.LookupPath.Should().Be("security-id");
            }
        }
        activities.Count(activity => activity.GetTagItem("db.query.text") is string).Should().Be(48);
    }

    private async Task<Guid[]> SeedAsync(int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $$"""
            insert into {{fixture.Options.Schema}}.securities (
                security_id, asset_class, status, display_name, currency,
                primary_identifier_kind, primary_identifier_value, normalized_primary_identifier_value,
                common_terms, asset_specific_terms, provenance, version, effective_from)
            select id, 'Equity', 'Active', id::text, 'USD', 'Ticker', ticker, upper(ticker),
                   '{"countryOfRisk":"US"}', '{"termsFormat":"flat"}', '{}', 1, now()
            from (select id, replace(id::text, '-', '') as ticker from unnest(@ids) id) s;

            insert into {{fixture.Options.Schema}}.security_identifiers (
                security_id, identifier_kind, identifier_value, normalized_identifier_value,
                provider, normalized_provider, is_primary, valid_from, source)
            select security_id, 'Ticker', primary_identifier_value, normalized_primary_identifier_value,
                   'XNAS', 'XNAS', true, now(), 'test'
            from {{fixture.Options.Schema}}.securities where security_id = any(@ids);

            insert into {{fixture.Options.Schema}}.security_aliases (
                alias_id, security_id, alias_kind, alias_value, normalized_alias_value, scope,
                created_by, created_at, valid_from)
            values (@alias, @first, 'Ticker', 'OLD', 'OLD', 'Global', 'test', now(), now());

            insert into {{fixture.Options.Schema}}.security_alias_revisions (
                alias_id, revision, security_id, alias_kind, alias_value, normalized_alias_value,
                scope, valid_from, is_enabled, recorded_by, recorded_at)
            select @alias, i, @first, 'Ticker', 'OLD', 'OLD', 'Global', now(), true, 'test', now()
            from generate_series(1, 2) i;
            """;
        command.Parameters.AddWithValue("ids", ids);
        command.Parameters.AddWithValue("first", ids[0]);
        command.Parameters.AddWithValue("alias", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();
        return ids;
    }
}
