using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The conflict queue reads only securities that may share a claim. Whatever it leaves out must be
/// unable to conflict: a missed claimant would close a real conflict as superseded.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterClaimantReadPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private static readonly DateTimeOffset Past = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Expired = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Future = new(2999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [SecurityMasterDatabaseFact]
    public async Task Claimants_ProduceTheConflictsOfTheWholeUniverse_ForEveryClaimShape()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        // Each group shares one claim. "+" groups must conflict and "-" groups must not.
        SecurityProjectionRecord[] seeded =
        [
            Projection("+isin A", [Id(SecurityIdentifierKind.Isin, "US0378331005")]),
            Projection("+isin B", [Id(SecurityIdentifierKind.Isin, "us-0378 331005", provider: "vendor")]),
            Projection("+scheduled A", [Id(SecurityIdentifierKind.Figi, "BBG000B9XRY4")]),
            Projection("+scheduled B", [Id(SecurityIdentifierKind.Figi, "BBG000B9XRY4", validFrom: Future)]),
            Projection("+alias A", [Id(SecurityIdentifierKind.Ticker, "RENAMED")]),
            Projection("+alias B", [], [Alias("tIcKeR", " renamed ")]),
            Projection("+two aliases A", [], [Alias("Valoren", "CH 1.213.853")]),
            Projection("+two aliases B", [], [Alias("Valoren", "1213853")]),
            Projection("+provider A", [Id(SecurityIdentifierKind.ProviderSymbol, "XYZ", provider: "alpha")]),
            Projection("+provider B", [Id(SecurityIdentifierKind.ProviderSymbol, "xyz", provider: " ALPHA ")]),
            Projection("+stale column A", [Id(SecurityIdentifierKind.LoanX, "LX123456")]),
            Projection("+stale column B", [Id(SecurityIdentifierKind.LoanX, "LX-123456")]),
            Projection("+primary A", [Id(SecurityIdentifierKind.InternalCode, "LEGACY-PRIMARY")]),
            Projection("+primary B", []) with { PrimaryIdentifierKind = "InternalCode", PrimaryIdentifierValue = "legacy-primary" },
            // .NET drops a dotless i from an ISIN and reads a long s as S. PostgreSQL's upper() may not.
            Projection("+dotless i A", [Id(SecurityIdentifierKind.Isin, "US0231351067")]),
            Projection("+dotless i B", [], [Alias("Isin", "us0231351067\u0131")]),
            Projection("+long s A", [Id(SecurityIdentifierKind.Isin, "US88160R1014")]),
            Projection("+long s B", [], [Alias("Isin", "u\u017F88160r1014")]),
            Projection("-expired A", [Id(SecurityIdentifierKind.Sedol, "2046251")]),
            Projection("-expired B", [Id(SecurityIdentifierKind.Sedol, "2046251", validTo: Expired)]),
            Projection("-inactive A", [Id(SecurityIdentifierKind.Cusip, "037833100")]),
            Projection("-inactive B", [Id(SecurityIdentifierKind.Cusip, "037833100")]) with { Status = SecurityStatusDto.Inactive },
            Projection("-disabled A", [Id(SecurityIdentifierKind.Ticker, "DISABLED")]),
            Projection("-disabled B", [], [Alias("Ticker", "DISABLED") with { IsEnabled = false }]),
            Projection("-issuer A", [Id(SecurityIdentifierKind.Cik, "320193")]),
            Projection("-issuer B", [Id(SecurityIdentifierKind.Cik, "320193")]),
            Projection("-namespace A", [Id(SecurityIdentifierKind.ProviderSymbol, "ABC", provider: "alpha")]),
            Projection("-namespace B", [Id(SecurityIdentifierKind.ProviderSymbol, "ABC", provider: "beta")]),
            Projection("-separator A", [Id(SecurityIdentifierKind.Ticker, "SEP.B")]),
            Projection("-separator B", [Id(SecurityIdentifierKind.Ticker, "SEPB")]),
            Projection("-kinds A", [Id(SecurityIdentifierKind.Ticker, "KINDS")]),
            Projection("-kinds B", [Id(SecurityIdentifierKind.InternalCode, "KINDS")]),
            Projection("-alone", [Id(SecurityIdentifierKind.Isin, "US5949181045")])
        ];
        foreach (var record in seeded)
            await store.UpsertProjectionAsync(record);
        // A row written before its kind dropped separators. Detection normalizes what it reads.
        await ExecuteAsync($"""
            update {fixture.Options.Schema}.security_identifiers set normalized_identifier_value = 'LX-123456'
            where identifier_value = 'LX-123456'
            """);

        var asOf = DateTimeOffset.UtcNow;
        var universe = await store.LoadAllAsync();
        var claimants = await store.LoadPossibleIdentifierClaimantsAsync(asOf);

        SecurityMasterConflictDetection.DetectAll(claimants, asOf).Should().Equal(
            SecurityMasterConflictDetection.DetectAll(universe, asOf));
        // Stated independently of the detector, so an equal pair of wrong answers cannot pass.
        var names = seeded.ToDictionary(row => row.SecurityId.ToString(), row => row.DisplayName[..^2]);
        SecurityMasterConflictDetection.DetectAll(claimants, asOf)
            .Select(row => (names[row.ValueA], names[row.ValueB])).Should().BeEquivalentTo(
                names.Values.Where(name => name[0] == '+').Distinct().Select(name => (name, name)));

        var expected = universe.ToDictionary(row => row.SecurityId, row => JsonSerializer.Serialize(row));
        claimants.Should().OnlyContain(row => JsonSerializer.Serialize(row) == expected[row.SecurityId]);
        claimants.Select(row => row.DisplayName).Should().NotContain(
            ["-alone", "-expired A", "-expired B", "-inactive A", "-inactive B", "-disabled A", "-disabled B", "-issuer A", "-issuer B"]);
    }

    [SecurityMasterDatabaseFact]
    public async Task Queue_ClosesAConflict_WhenItsLastSharedClaimEnds()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var queue = new PostgresSecurityMasterConflictService(
            store, fixture.Options, NullLogger<PostgresSecurityMasterConflictService>.Instance);
        var a = Projection("Closing A", [Id(SecurityIdentifierKind.Ric, "CLOSING.N")]);
        var b = Projection("Closing B", [Id(SecurityIdentifierKind.Ric, "CLOSING.N")]);
        await store.UpsertProjectionAsync(a);
        await store.UpsertProjectionAsync(b);
        var open = (await queue.GetOpenConflictsAsync(default)).Single(row => row.FieldPath == "Identifiers.Ric");

        // Neither security is a claimant any more, so the refresh does not even load them.
        await store.UpsertProjectionAsync(b with { Version = 2, Identifiers = [b.Identifiers[0]] });

        (await queue.GetOpenConflictsAsync(default)).Should().NotContain(row => row.ConflictId == open.ConflictId);
        (await queue.GetConflictAsync(open.ConflictId, default))!.Status.Should().Be("Superseded");
    }

    [SecurityMasterDatabaseFact]
    public async Task GetProjections_ReturnsWhatSingleReadsReturn_AndOmitsMissingAndRepeatedIds()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var first = Projection("Batch A", [Id(SecurityIdentifierKind.Wkn, "865985")], [Alias("Ticker", "BATCH-OLD")]);
        var second = Projection("Batch B", []);
        await store.UpsertProjectionAsync(first);
        await store.UpsertProjectionAsync(second);

        var rows = await store.GetProjectionsAsync([second.SecurityId, Guid.NewGuid(), first.SecurityId, second.SecurityId]);

        rows.Select(row => JsonSerializer.Serialize(row)).Should().Equal(
            JsonSerializer.Serialize(await store.GetProjectionAsync(second.SecurityId)),
            JsonSerializer.Serialize(await store.GetProjectionAsync(first.SecurityId)));
        (await store.GetProjectionsAsync([])).Should().BeEmpty();
    }

    [SecurityMasterDatabaseFact]
    public async Task RebuildMany_OfProjectionOnlySecurities_ReturnsWhatOneRebuildEachReturns()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(
            new PostgresSecurityMasterEventStore(fixture.Options), new PostgresSecurityMasterSnapshotStore(fixture.Options));
        // More than one group. SecurityMasterPostgresWarmTests covers grouped snapshots and event tails.
        var records = Enumerable.Range(0, ICurrentSecurityBatchReader.MaxBatchSize + 2)
            .Select(index => Projection($"Rebuild {index}", [Id(SecurityIdentifierKind.InternalCode, $"RB-{index}")])).ToArray();
        await store.PersistProjectionBatchAsync("rebuild-test", 0, records);
        var expected = new Dictionary<Guid, string>();
        foreach (var record in records)
        {
            var seed = await store.GetProjectionAsync(record.SecurityId);
            expected[record.SecurityId] = JsonSerializer.Serialize(await rebuilder.RebuildAsync(record.SecurityId, seed));
        }

        var rebuilt = await rebuilder.RebuildManyAsync(await store.GetProjectionsAsync([.. expected.Keys]), default);

        rebuilt.Should().HaveCount(records.Length);
        rebuilt.Should().OnlyContain(row => JsonSerializer.Serialize(row) == expected[row.SecurityId]);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        (await command.ExecuteNonQueryAsync()).Should().BePositive();
    }

    private static SecurityIdentifierDto Id(
        SecurityIdentifierKind kind, string value, string? provider = null, DateTimeOffset? validFrom = null, DateTimeOffset? validTo = null)
        => new(kind, value, IsPrimary: false, validFrom ?? Past, validTo, provider);

    private static SecurityAliasDto Alias(string kind, string value)
        => new(Guid.NewGuid(), Guid.Empty, kind, value, null, SecurityAliasScope.Operations, null, "test", Past, Past, null, true);

    private static SecurityProjectionRecord Projection(
        string name, SecurityIdentifierDto[] identifiers, SecurityAliasDto[]? aliases = null)
    {
        var id = Guid.NewGuid();
        var ticker = $"T{id:N}";
        return new SecurityProjectionRecord(
            id, "Equity", SecurityStatusDto.Active, name, "USD", "Ticker", ticker,
            JsonSerializer.SerializeToElement(new { displayName = name, currency = "USD" }),
            JsonSerializer.SerializeToElement(new { schemaVersion = 1, termsFormat = "flat", shareClass = "Common" }),
            JsonSerializer.SerializeToElement(new { sourceSystem = "test", updatedBy = "test", asOf = Past }),
            Version: 1, Past, EffectiveTo: null,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, IsPrimary: true, Past), .. identifiers],
            (aliases ?? []).Select(alias => alias with { SecurityId = id }).ToArray());
    }
}
