using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Migration 081 stops the reference projections from rounding decimal terms, and puts back digits
/// that were already lost where the canonical terms prove what they were.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ExactTermProjectionMigrationTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private static readonly string ScriptPath = Path.Combine(
        AppContext.BaseDirectory, "SecurityMaster", "Migrations", "081_exact_term_projections.sql");

    private string Schema => fixture.Options.Schema;

    [SecurityMasterDatabaseFact]
    public async Task EveryDeclaredDecimalTerm_IsStoredWithoutALimit()
    {
        var declared = SecurityTermsProjectionRegistry.Descriptors
            .SelectMany(projection => projection.Columns
                .Where(column => column.Type == SecurityAssetTermFieldType.Decimal)
                .Select(column => $"{projection.TableName}.{column.ColumnName}"))
            .ToArray();
        declared.Should().HaveCountGreaterThanOrEqualTo(49);

        var limited = (string)(await SqlAsync($"""
            select coalesce(string_agg(table_name || '.' || column_name, ','), '')
            from information_schema.columns
            where table_schema = '{Schema}' and data_type = 'numeric' and numeric_precision is not null
            """))!;

        limited.Split(',').Should().NotIntersectWith(declared);
    }

    [Fact]
    public async Task TheRepair_ReadsEveryDecimalTermWhereTheProjectionWriterReadsIt()
    {
        var script = await File.ReadAllTextAsync(ScriptPath);
        foreach (var projection in SecurityTermsProjectionRegistry.Descriptors)
        {
            var profileBacked = SecurityAssetClassCatalog.GetOrDefault(projection.AssetClass).SupportsProfileBackedTerms ? "true" : "false";
            foreach (var column in projection.Columns.Where(column => column.Type == SecurityAssetTermFieldType.Decimal && column.Compute is null)
                         .Where(column => script.Contains($"('{projection.TableName}', '{column.ColumnName}'", StringComparison.Ordinal)))
            {
                script.Should().MatchRegex($@"\('{projection.TableName}', '{column.ColumnName}', '{column.TermKey}', \d+, {profileBacked}\)");
            }
        }
    }

    [SecurityMasterDatabaseFact]
    public async Task ExactTerms_SurviveTheProjection()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var id = await SaveAsync(store, "Deposit", DepositTerms("0.0531875"));
        (await new PostgresDepositReferenceProjectionStore(fixture.Options).GetDepositAsync(id))!.InterestRate.Should().Be(0.0531875m);

        // Larger than the old column could hold, which failed the whole save.
        await SaveAsync(store, "Deposit", DepositTerms("1234567.5"), id, version: 2);
        (await new PostgresDepositReferenceProjectionStore(fixture.Options).GetDepositAsync(id))!.InterestRate.Should().Be(1234567.5m);
    }

    [SecurityMasterDatabaseFact]
    public async Task Upgrade_RestoresOnlyTheDigitsRoundingRemoved()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var rounded = await SaveAsync(store, "Deposit", DepositTerms("0.0531875"));
        var ignoresProfile = await SaveAsync(store, "Deposit",
            """{"schemaVersion":1,"depositType":"Term","institutionName":"Bank","isCallable":false,"interestRate":0.0412345,"profileFields":{"interestRate":0.9}}""");
        var governed = await SaveAsync(store, "RealEstateHolding",
            """{"customProfileId":"re-1","profileVersion":1,"ownershipPercent":50,"profileFields":{"propertyType":"Office","addressOrMarket":"Austin","ownershipPercent":33.3333333333,"appraisalValue":100,"valuationDate":"2026-01-01"}}""");
        var unchanged = await SaveAsync(store, "Deposit", DepositTerms("0.05"));
        var disagreeing = await SaveAsync(store, "Deposit", DepositTerms("0.0298765"));
        var otherVersion = await SaveAsync(store, "Deposit", DepositTerms("0.0345678"));
        var absent = await SaveAsync(store, "Deposit", DepositTerms("null"));
        var beyondDecimal = await SaveAsync(store, "Deposit", DepositTerms("0.0111111"));

        // The state before 081: the column rounds, and two rows differ for another reason.
        await SqlAsync($"""
            alter table {Schema}.deposit_projection alter column interest_rate type numeric(12,6);
            alter table {Schema}.real_estate_holding_projection alter column ownership_percent type numeric(18,8);
            update {Schema}.deposit_projection set interest_rate = 0.07 where security_id = '{disagreeing}';
            update {Schema}.deposit_projection set version = version + 1 where security_id = '{otherVersion}';
            update {Schema}.securities set asset_specific_terms = jsonb_set(asset_specific_terms, array['interestRate'],
                '0.01111111111111111111111111111111') where security_id = '{beyondDecimal}';
            """);
        (await RateAsync(rounded)).Should().Be(0.053188m);
        var canonicalBefore = await CanonicalAsync();

        var script = (await File.ReadAllTextAsync(ScriptPath))
            .Replace("__SCHEMA__", Schema, StringComparison.Ordinal);
        await SqlAsync(script);
        await SqlAsync(script);

        (await RateAsync(rounded)).Should().Be(0.0531875m);
        (await RateAsync(ignoresProfile)).Should().Be(0.0412345m, "a deposit is never read from profile fields");
        (await SqlAsync($"select ownership_percent from {Schema}.real_estate_holding_projection where security_id = '{governed}'"))
            .Should().Be(33.3333333333m, "a governed profile field outranks the outer duplicate");
        (await RateAsync(unchanged)).Should().Be(0.05m);
        (await RateAsync(disagreeing)).Should().Be(0.07m, "a difference that rounding does not explain is left alone");
        (await RateAsync(otherVersion)).Should().Be(0.034568m, "the canonical terms describe another version");
        (await RateAsync(absent)).Should().BeNull();
        (await RateAsync(beyondDecimal)).Should().Be(0.011111m, "a .NET decimal could not read the canonical digits back");
        (await CanonicalAsync()).Should().Be(canonicalBefore);
    }

    private static string DepositTerms(string rate)
        => $$"""{"schemaVersion":1,"depositType":"Term","institutionName":"Bank","isCallable":false,"interestRate":{{rate}}}""";

    private static async Task<Guid> SaveAsync(PostgresSecurityMasterStore store, string assetClass, string terms, Guid? id = null, long version = 1)
    {
        var record = CustomAssetProfileFieldProjectionTests.Record(assetClass, terms, id, version).WithDeclaredTermsFormat();
        await store.UpsertProjectionAsync(record);
        return record.SecurityId;
    }

    private async Task<decimal?> RateAsync(Guid id)
        => await SqlAsync($"select interest_rate from {Schema}.deposit_projection where security_id = '{id}'") as decimal?;

    private async Task<string> CanonicalAsync()
        => (string)(await SqlAsync($"select md5(string_agg(security_id || asset_specific_terms::text || version, ',' order by security_id)) from {Schema}.securities"))!;

    private async Task<object?> SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
