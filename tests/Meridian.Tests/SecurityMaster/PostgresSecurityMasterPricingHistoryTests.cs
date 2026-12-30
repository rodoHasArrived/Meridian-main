using FluentAssertions;
using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class PostgresSecurityMasterPricingHistoryTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task QuotationEvidence_RoundTripsAndCannotReplaceSameObservation()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var quote = new SecurityPriceQuotationEvidence(SecurityPriceBasis.Dirty,
            SecurityQuotationConvention.Per100Face, SecurityQuoteStatus.Ask, new(2026, 6, 2), "T+1");
        var request = new RecordRawPriceRequest(securityId, "dealer", 99.12345678901234567890123456m, date, "operator", SecurityPriceUnit.PercentOfPar)
        { Quotation = quote };
        await store.RecordRawPriceAsync(request);
        await store.RecordRawPriceAsync(request);
        var restored = (await store.GetRawPricesAsync(securityId, date)).Single();
        restored.Quotation.Should().Be(quote);
        restored.Price.Should().Be(request.Price);
        await store.Invoking(value => value.RecordRawPriceAsync(request with { Quotation = quote with { Basis = SecurityPriceBasis.Clean } }))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [SecurityMasterDatabaseFact]
    public async Task QuoteCurrency_RoundTripsStaysUnknownWhenUnstatedAndCannotBeReplaced()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var pence = new RecordRawPriceRequest(securityId, "lse", 250m, date, "operator", SecurityPriceUnit.CurrencyPerUnit) { QuoteCurrency = "GBX" };
        var unstated = pence with { SourceId = "legacy", QuoteCurrency = null };
        await store.RecordRawPriceAsync(pence);
        await store.RecordRawPriceAsync(pence);
        await store.RecordRawPriceAsync(unstated);

        var prices = await store.GetRawPricesAsync(securityId, date);
        prices.Single(price => price.SourceId == "lse").QuoteCurrency.Should().Be("GBX");
        prices.Single(price => price.SourceId == "legacy").QuoteCurrency.Should().BeNull();
        await store.Invoking(value => value.RecordRawPriceAsync(pence with { QuoteCurrency = "GBP" }))
            .Should().ThrowAsync<InvalidOperationException>("a restated currency changes what the retained price means");
    }

    [SecurityMasterDatabaseFact]
    public async Task ExactPrice_RefusesDifferentQuotesThatShareTheSameRoundedCompatibilityMirror()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var original = new RecordRawPriceRequest(securityId, "exact-source", 99.12345678901m,
            date, "operator", SecurityPriceUnit.PercentOfPar);
        await store.RecordRawPriceAsync(original);
        await store.RecordRawPriceAsync(original);

        // Both values become 99.1234567890 in the old numeric(28,10) column. Idempotence must
        // compare retained exact prices, rather than accepting a replacement hidden by rounding.
        await store.Invoking(value => value.RecordRawPriceAsync(original with { Price = 99.12345678902m }))
            .Should().ThrowAsync<InvalidOperationException>();
        (await store.GetRawPricesAsync(securityId, date)).Single().Price.Should().Be(original.Price);
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select price, price_exact from {fixture.Options.Schema}.security_raw_prices
            where security_id = @id and source_id = 'exact-source';
            """;
        command.Parameters.AddWithValue("id", securityId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetDecimal(0).Should().Be(99.1234567890m);
        reader.GetDecimal(1).Should().Be(original.Price);
    }

    [SecurityMasterDatabaseFact]
    public async Task LegacyPriceFallback_PreservesNullExactPriceAndUnknownQuotationOnReplay()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            insert into {fixture.Options.Schema}.security_raw_prices
                (security_id, source_id, price, price_as_of, price_unit, recorded_by)
            values (@id, 'legacy-source', 98.1234567890, @date, 'PercentOfPar', 'operator');
            """;
        command.Parameters.AddWithValue("id", securityId);
        command.Parameters.AddWithValue("date", date.UtcDateTime);
        await command.ExecuteNonQueryAsync();

        var legacy = (await store.GetRawPricesAsync(securityId, date)).Single();
        legacy.Price.Should().Be(98.1234567890m);
        legacy.Quotation.Should().BeNull();
        await store.RecordRawPriceAsync(new(securityId, "legacy-source", legacy.Price, date,
            "operator", SecurityPriceUnit.PercentOfPar));
        // A retry with additional digits is new evidence, even if its compatibility mirror agrees.
        await store.Invoking(value => value.RecordRawPriceAsync(new(securityId, "legacy-source",
            98.12345678901m, date, "operator", SecurityPriceUnit.PercentOfPar)))
            .Should().ThrowAsync<InvalidOperationException>();
        command.CommandText = $"""
            select price_exact is null and quotation_evidence is null
            from {fixture.Options.Schema}.security_raw_prices
            where security_id = @id and source_id = 'legacy-source';
            """;
        (await command.ExecuteScalarAsync()).Should().Be(true,
            "idempotent replay must not backfill unknown exact digits or quotation facts on a legacy row");
        (await store.GetRawPricesAsync(securityId, date)).Single().Should().Be(legacy);
    }

    [SecurityMasterDatabaseFact]
    public async Task Observations_RetainOutOfOrderHistoryAndRefuseSameTimestampReplacement()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var earlier = new RecordRawPriceRequest(securityId, "source", 98m, date, "operator", SecurityPriceUnit.PercentOfPar);
        await store.RecordRawPriceAsync(earlier with { Price = 99m, PriceAsOf = date.AddDays(1) });
        await store.RecordRawPriceAsync(earlier);
        await store.RecordRawPriceAsync(earlier); // identical replay preserves retained evidence
        (await store.GetRawPricesAsync(securityId, date)).Single().Price.Should().Be(98m);
        (await store.GetRawPricesAsync(securityId, date.AddDays(1))).Single().Price.Should().Be(99m);
        await store.Invoking(s => s.RecordRawPriceAsync(earlier with { Price = 97m }))
            .Should().ThrowAsync<InvalidOperationException>();
        (await store.GetRawPricesAsync(securityId, date)).Single().Price.Should().Be(98m);
    }

    [SecurityMasterDatabaseFact]
    public async Task KnowledgeCutoff_PreservesObservationAndHierarchySelectionAfterLateArrival()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await store.RecordRawPriceAsync(new(securityId, "source", 98m, date, "operator", SecurityPriceUnit.PercentOfPar));
        var first = new SecurityPricingHierarchyDto(securityId, null, [new(1, "source", "Source", 3)], date, "operator");
        await store.UpsertHierarchyAsync(first);
        var knownAt = await DatabaseNowAsync();
        // A newer effective observation and hierarchy arrive after the original evaluation.
        await store.RecordRawPriceAsync(new(securityId, "source", 99m, date.AddDays(1), "operator", SecurityPriceUnit.PercentOfPar));
        await store.UpsertHierarchyAsync(first with { Entries = [new(1, "other", "Other", 3)], AsOf = date.AddDays(1) });
        (await store.GetRawPricesAsync(securityId, date.AddDays(2), knownAt: knownAt)).Single().Price.Should().Be(98m);
        (await store.GetHierarchyAsOfAsync(securityId, null, date.AddDays(2), knownAt: knownAt))!
            .Entries.Single().SourceId.Should().Be("source");
        (await store.GetRawPricesAsync(securityId, date.AddDays(2))).Single().Price.Should().Be(99m);
        (await store.GetHierarchyAsOfAsync(securityId, null, date.AddDays(2)))!.Entries.Single().SourceId.Should().Be("other");
    }

    [SecurityMasterDatabaseFact]
    public async Task HierarchyVersions_KeepAccountScopeAndRefuseReplacement()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var first = new SecurityPricingHierarchyDto(securityId, "account-a", [new(1, "source", "Source", 3)], date, "operator");
        await store.UpsertHierarchyAsync(first);
        await store.UpsertHierarchyAsync(first with { AccountId = "account-b", Entries = [new(1, "other", "Other", 3)] });
        await store.Invoking(s => s.UpsertHierarchyAsync(first with { Entries = [new(1, "changed", "Changed", 3)] }))
            .Should().ThrowAsync<InvalidOperationException>();
        (await store.GetHierarchyAsOfAsync(securityId, "account-a", date))!.Entries.Single().SourceId.Should().Be("source");
        (await store.GetHierarchyAsOfAsync(securityId, "account-b", date))!.Entries.Single().SourceId.Should().Be("other");
        (await store.GetHierarchyAsOfAsync(securityId, null, date)).Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task ReceiptReplay_RemainsExactWhenEarlierRecordedTransactionCommitsAfterEvaluation()
    {
        var id = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await store.RecordRawPriceAsync(new(id, "source", 98m, date, "operator", SecurityPriceUnit.PercentOfPar));
        await store.UpsertHierarchyAsync(new(id, "account-a", [new(1, "source", "Source", 30)], date, "operator"));
        var query = Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
        query.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(
            id, "Bond", SecurityStatusDto.Active, "Price test", "USD",
            JsonSerializer.SerializeToElement(new { currency = "USD" }), JsonSerializer.SerializeToElement(new { }),
            [], [], 1, date, null));
        var service = new SecurityMasterPricingService(store, query, NullLogger<SecurityMasterPricingService>.Instance);

        // The row gets the transaction-start recorded timestamp but remains invisible until commit.
        await using var pendingConnection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await pendingConnection.OpenAsync();
        await using var pending = await pendingConnection.BeginTransactionAsync();
        await using var command = pendingConnection.CreateCommand();
        command.Transaction = pending;
        command.CommandText = $"""
            insert into {fixture.Options.Schema}.security_raw_prices
                (security_id, source_id, price, price_as_of, price_unit, recorded_by)
            values (@id, 'source', 99, @effective_at, 'PercentOfPar', 'operator');
            """;
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("effective_at", date.AddDays(1));
        await command.ExecuteNonQueryAsync();
        var knownAt = await DatabaseNowAsync();
        var original = await service.GetGoldenCopyPriceAsOfAsync(id, "account-a", date.AddDays(2), knownAt: knownAt);
        original!.GoldenCopyPrice.Should().Be(98m);
        await pending.CommitAsync();

        var reevaluation = await service.GetGoldenCopyPriceAsOfAsync(id, "account-a", date.AddDays(2), knownAt: knownAt);
        reevaluation!.GoldenCopyPrice.Should().Be(99m, "timestamp filters alone are not commit snapshots");
        var replay = await service.GetGoldenCopySelectionAsync(id, "account-a", original.SelectionReceiptId!.Value);
        replay.Should().BeEquivalentTo(original);
        (await service.GetGoldenCopySelectionAsync(id, "account-b", original.SelectionReceiptId.Value)).Should().BeNull();
        (await service.GetGoldenCopySelectionAsync(Guid.NewGuid(), "account-a", original.SelectionReceiptId.Value)).Should().BeNull();
        (await service.GetGoldenCopySelectionAsync(id, "account-a", Guid.NewGuid())).Should().BeNull();
        original.Freshness.Should().NotBeNull();
        replay!.Freshness.Should().Be(original.Freshness);
        StaleMarkPolicy.MatchesReceipt(replay, "account-a").Should().BeTrue();
        var reopenedStore = new PostgresSecurityMasterPricingStore(fixture.Options);
        var legacy = original with { SelectionReceiptId = Guid.NewGuid(), Freshness = null };
        await store.RetainPriceSelectionAsync(legacy, "account-a");
        (await reopenedStore.GetPriceSelectionAsync(id, "account-a", legacy.SelectionReceiptId.Value))!
            .Should().BeEquivalentTo(legacy);
        var inconsistent = original with
        {
            SelectionReceiptId = Guid.NewGuid(),
            Freshness = original.Freshness! with { Version = StaleMarkPolicy.Version + 1 }
        };
        await store.Invoking(s => s.RetainPriceSelectionAsync(inconsistent, "account-a"))
            .Should().ThrowAsync<ArgumentException>();
        (await reopenedStore.GetPriceSelectionAsync(id, "account-a", inconsistent.SelectionReceiptId.Value)).Should().BeNull();
        await store.RetainPriceSelectionAsync(original, "account-a");
        await store.Invoking(s => s.RetainPriceSelectionAsync(original with { GoldenCopyPrice = 97m }, "account-a"))
            .Should().ThrowAsync<InvalidOperationException>();

        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[] {
            $"update {fixture.Options.Schema}.security_price_selection_receipts set payload = payload where receipt_id = @id",
            $"delete from {fixture.Options.Schema}.security_price_selection_receipts where receipt_id = @id",
            $"truncate {fixture.Options.Schema}.security_price_selection_receipts" })
        {
            await using var mutation = connection.CreateCommand();
            mutation.CommandText = sql;
            mutation.Parameters.AddWithValue("id", original.SelectionReceiptId.Value);
            await mutation.Invoking(c => c.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        }
        (await service.GetGoldenCopySelectionAsync(id, "account-a", original.SelectionReceiptId.Value))
            .Should().BeEquivalentTo(original);
    }

    private async Task<DateTimeOffset> DatabaseNowAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "select clock_timestamp()";
        return new DateTimeOffset((DateTime)(await command.ExecuteScalarAsync())!);
    }

    [SecurityMasterDatabaseFact]
    public async Task HierarchySources_ListsOnlyMatchingSourcesInForceAcrossAccounts()
    {
        var securityId = await SeedSecurityAsync();
        var store = new PostgresSecurityMasterPricingStore(fixture.Options);
        var start = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        async Task Save(string? account, DateTimeOffset asOf, params string[] sources)
            => await store.UpsertHierarchyAsync(new(securityId, account,
                sources.Select((source, index) => new PricingHierarchyEntryDto(index + 1, source, source, 3)).ToArray(), asOf, "operator"));
        async Task<string[]> SourcesAt(DateTimeOffset asOf)
            => (await store.ListHierarchySourcesAsync("-close", asOf)).Where(use => use.SecurityId == securityId)
                .Select(use => use.SourceId).ToArray();

        await Save(null, start, " Alpaca-IEX-close ", "dealer");
        await Save("account-a", start, "alpaca-iex-close", "alpaca-sip-close");
        // A future-dated change must not switch the current source off before it takes effect.
        await Save(null, start.AddDays(10), "dealer");
        await Save("account-a", start.AddDays(10), "dealer");

        (await SourcesAt(start.AddDays(-1))).Should().BeEmpty();
        (await SourcesAt(start.AddDays(5))).Should().Equal("alpaca-iex-close", "alpaca-sip-close");
        (await SourcesAt(start.AddDays(10))).Should().BeEmpty();
    }

    private async Task<Guid> SeedSecurityAsync()
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            insert into {fixture.Options.Schema}.securities (
                security_id, asset_class, status, display_name, currency, primary_identifier_kind,
                primary_identifier_value, normalized_primary_identifier_value, common_terms,
                asset_specific_terms, provenance, version, effective_from)
            values (@id, 'Bond', 'Active', 'Price history test', 'USD', 'InternalCode', @identifier,
                @identifier, jsonb_build_object(), jsonb_build_object('termsFormat', 'flat'), jsonb_build_object(), 1, now());
            """;
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("identifier", id.ToString("N"));
        await command.ExecuteNonQueryAsync();
        return id;
    }
}
