using System.Diagnostics;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityMasterPostgresSearchPaginationTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task SearchAsync_TiedNamesAndRanks_PagesEveryActiveSecurityExactlyOnce()
    {
        const int pageSize = 500;
        var securityIds = Enumerable.Range(1, pageSize + 3)
            .Select(index => Guid.Parse($"11111111-1111-1111-1111-{index:x12}"))
            .ToArray();
        var inactiveId = Guid.Parse("11111111-1111-1111-1111-000000000000");
        await SeedTiedSecuritiesAsync(securityIds, inactiveId);
        var store = new PostgresSecurityMasterStore(fixture.Options);

        // Empty scans drive the corporate-action fetcher. Short substring queries and full-text
        // queries use the other search branches; every row also has the same full-text rank.
        foreach (var query in new[] { string.Empty, "x", "Shared" })
        {
            var first = await SearchOnceAsync(store, new SecuritySearchRequest(query, pageSize, ActiveOnly: true));
            var second = await SearchOnceAsync(store, new SecuritySearchRequest(query, pageSize, pageSize, ActiveOnly: true));
            var exhausted = await SearchOnceAsync(store, new SecuritySearchRequest(query, pageSize, pageSize * 2, ActiveOnly: true));

            first.Select(security => security.SecurityId).Should().Equal(securityIds.Take(pageSize));
            second.Select(security => security.SecurityId).Should().Equal(securityIds.Skip(pageSize));
            first.Concat(second).Select(security => security.SecurityId).Should().OnlyHaveUniqueItems();
            exhausted.Should().BeEmpty();
            first.Concat(second).Should().OnlyContain(security => security.Status == SecurityStatusDto.Active);
        }

        var includingInactive = await SearchOnceAsync(store, new SecuritySearchRequest("Shared", pageSize + 4));
        includingInactive.Select(security => security.SecurityId).Should().Equal(new[] { inactiveId }.Concat(securityIds));

        var exact = await SearchOnceAsync(store, new SecuritySearchRequest(inactiveId.ToString("N")) { PrefixOnly = true });
        exact.Should().ContainSingle().Which.SecurityId.Should().Be(inactiveId);
        var prefix = await SearchOnceAsync(store, new SecuritySearchRequest("x Shared", Take: 2) { PrefixOnly = true });
        prefix.Select(security => security.SecurityId).Should().Equal(inactiveId, securityIds[0]);
        (await SearchOnceAsync(store, new SecuritySearchRequest("Shared") { PrefixOnly = true })).Should().BeEmpty();
    }

    [SecurityMasterDatabaseFact]
    public async Task SearchAsync_RanksExactMatchesAndReadsOnlyCommittedSummaryFields()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var seed = connection.CreateCommand();
        seed.CommandText = $$"""
            insert into {{fixture.Options.Schema}}.securities (
                security_id, asset_class, status, display_name, currency,
                primary_identifier_kind, primary_identifier_value, normalized_primary_identifier_value,
                common_terms, asset_specific_terms, provenance, version, effective_from)
            values (@id, 'Equity', 'FutureState', 'Zenith', 'CAD', 'Ticker', 'ZeN', 'ZEN',
                    jsonb_build_object('payload', repeat('z', 1000000)), '{"termsFormat":"flat"}', '{}', 5000000000, now()),
                   (@other, 'Equity', 'Inactive', 'A Zeniths', 'EUR', 'Ticker', 'ZenithA', 'ZENITHA',
                    '{}', '{"termsFormat":"flat"}', '{}', 1, now());

            insert into {{fixture.Options.Schema}}.security_alias_revisions (
                alias_id, revision, security_id, alias_kind, alias_value, normalized_alias_value,
                scope, valid_from, is_enabled, recorded_by, recorded_at)
            select @alias, i, @id, 'Ticker', 'OLD', 'OLD', 'Global', now(), true, 'test', now()
            from generate_series(1, 1000) i;
            """;
        seed.Parameters.AddWithValue("id", id);
        seed.Parameters.AddWithValue("other", other);
        seed.Parameters.AddWithValue("alias", Guid.NewGuid());
        await seed.ExecuteNonQueryAsync();

        var store = new PostgresSecurityMasterStore(fixture.Options);
        var expected = new SecuritySummaryDto(id, "Equity", SecurityStatusDto.Unknown, "Zenith", "Ticker:ZeN", "CAD", 5_000_000_000);
        // Browsing one asset class, with or without text, leaves the other classes out.
        await using var bond = connection.CreateCommand();
        bond.CommandText = $"update {fixture.Options.Schema}.securities set asset_class = 'Bond' where security_id = @id";
        bond.Parameters.AddWithValue("id", other);
        await bond.ExecuteNonQueryAsync();
        foreach (var query in new[] { string.Empty, "z", "Zenith" })
        {
            foreach (var prefixOnly in new[] { false, true })
            {
                // A one-character prefix search matches exact values only.
                if (query == "z" && prefixOnly)
                    continue;
                (await SearchOnceAsync(store, new SecuritySearchRequest(query) { AssetClass = "Bond", PrefixOnly = prefixOnly }))
                    .Should().ContainSingle().Which.SecurityId.Should().Be(other);
            }
        }

        // Exact ticker, exact name and ranked full-text matches all outrank the alphabetically earlier substring.
        foreach (var request in new[]
        {
            new SecuritySearchRequest("zen") { PrefixOnly = true },
            new SecuritySearchRequest("ZENITH") { PrefixOnly = true },
            new SecuritySearchRequest("Zenith")
        })
        {
            var page = await SearchOnceAsync(store, request);
            page.Select(row => row.SecurityId).Should().Equal(id, other);
            page[0].Should().Be(expected);
        }

        var byId = new SecuritySearchRequest(id.ToString("D")) { PrefixOnly = true };
        await using var transaction = await connection.BeginTransactionAsync();
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = $"update {fixture.Options.Schema}.securities set display_name = 'Revised', currency = 'GBP', version = version + 1 where security_id = @id";
        update.Parameters.AddWithValue("id", id);
        await update.ExecuteNonQueryAsync();
        (await SearchOnceAsync(store, byId)).Should().Equal(expected);
        await transaction.CommitAsync();
        (await SearchOnceAsync(store, byId)).Should().Equal(expected with
        {
            DisplayName = "Revised",
            Currency = "GBP",
            Version = expected.Version + 1
        });
    }

    [SecurityMasterDatabaseFact]
    public async Task SearchAsync_PropagatesCancellationAndDatabaseErrors()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.SearchAsync(new SecuritySearchRequest("cancel"), cancellation.Token));

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            store.SearchAsync(new SecuritySearchRequest("invalid", Skip: -1)));
        error.SqlState.Should().Be(PostgresErrorCodes.InvalidRowCountInResultOffsetClause);
    }

    private static async Task<IReadOnlyList<SecuritySummaryDto>> SearchOnceAsync(
        PostgresSecurityMasterStore store, SecuritySearchRequest request)
    {
        // Scope Npgsql instrumentation to this invocation, excluding fixture SQL and parallel tests.
        using var scope = new Activity("SecurityMaster.Search").Start();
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

        var results = await store.SearchAsync(request);
        // Npgsql adds query text after starting the activity. Exclude connection opens.
        var commands = activities.Select(activity => activity.GetTagItem("db.query.text")).OfType<string>().ToList();
        commands.Count.Should().Be(1, "search should read {0} summaries in one command", results.Count);
        var statement = commands.Single().TrimEnd().TrimEnd(';');
        statement.Should().NotContain(";").And.NotContain("*");
        statement.Should().NotContainAny(["common_terms", "asset_specific_terms", "provenance", "security_alias", "security_identifiers"]);
        return results;
    }

    private async Task SeedTiedSecuritiesAsync(Guid[] securityIds, Guid inactiveId)
    {
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        // Seed the migrated query table in reverse ID order so physical insertion order cannot
        // accidentally satisfy the public paging contract. The fixture owns an isolated schema.
        command.CommandText = $$"""
            insert into {{fixture.Options.Schema}}.securities (
                security_id, asset_class, status, display_name, currency,
                primary_identifier_kind, primary_identifier_value, normalized_primary_identifier_value,
                common_terms, asset_specific_terms, provenance, version, effective_from)
            select security_id, 'Equity',
                   case when security_id = @inactive_id then 'Inactive' else 'Active' end,
                   'x Shared Securities', 'USD', 'Ticker', security_id::text, upper(security_id::text),
                   '{}'::jsonb, '{"termsFormat":"flat"}'::jsonb, '{}'::jsonb, 1, '2026-01-01'::timestamptz
            from unnest(@security_ids) as securities(security_id)
            order by securities.security_id desc;
            """;
        command.Parameters.AddWithValue("inactive_id", inactiveId);
        command.Parameters.AddWithValue("security_ids", securityIds.Append(inactiveId).ToArray());
        (await command.ExecuteNonQueryAsync()).Should().Be(securityIds.Length + 1);
    }
}
