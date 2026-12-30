using FluentAssertions;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed class LedgerAccountingDateTests
{
    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(true, -1, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 30, true)]
    [InlineData(true, 31, false)]
    [InlineData(true, 365, false)]
    public void CandidateFilter_IsOptInAndLimitedToOneMonth(bool enabled, int days, bool expected)
    {
        var first = new DateOnly(2024, 2, 29);
        PostgresLedgerJournalStore.ShouldNarrowAccountingDates(first, first.AddDays(days), enabled)
            .Should().Be(expected);
    }

    [Fact]
    public void CandidateFilter_LeavesFiniteEndpointDatesOnTheTextPath()
    {
        var min = DateOnly.MinValue;
        var max = DateOnly.MaxValue;
        PostgresLedgerJournalStore.ShouldNarrowAccountingDates(min, min, true).Should().BeFalse();
        PostgresLedgerJournalStore.ShouldNarrowAccountingDates(min, min.AddDays(30), true).Should().BeFalse();
        PostgresLedgerJournalStore.ShouldNarrowAccountingDates(max, max, true).Should().BeFalse();
        PostgresLedgerJournalStore.ShouldNarrowAccountingDates(max.AddDays(-30), max, true).Should().BeFalse();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task MigratedDateProjection_PreservesExplicitAndUtcDates_AndDoesNotGuessMalformedText()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var db = await LedgerPostgresTestDatabase.CreateAsync(ct);
        await using var connection = new NpgsqlConnection(db.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            set time zone 'America/New_York';
            set datestyle = 'ISO, MDY';
            select "{db.Options.SchemaName}".journal_accounting_date(
                jsonb_build_object('effectiveDate', value), '2024-03-01 00:20:00Z'::timestamptz)
            from (values (1,' 2024-02-29 '), (2,null), (3,'2023-02-29'), (4,'not a date')) v(i,value)
            order by i
            """;
        await using var rows = await command.ExecuteReaderAsync(ct);
        (await rows.ReadAsync(ct)).Should().BeTrue();
        rows.GetFieldValue<DateOnly>(0).Should().Be(new DateOnly(2024, 2, 29));
        (await rows.ReadAsync(ct)).Should().BeTrue();
        rows.GetFieldValue<DateOnly>(0).Should().Be(new DateOnly(2024, 3, 1));
        (await rows.ReadAsync(ct)).Should().BeTrue();
        rows.IsDBNull(0).Should().BeTrue();
        (await rows.ReadAsync(ct)).Should().BeTrue();
        rows.IsDBNull(0).Should().BeTrue();
        (await rows.ReadAsync(ct)).Should().BeFalse();
    }
}
