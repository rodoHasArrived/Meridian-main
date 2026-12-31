using FluentAssertions;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed class LedgerNumericReaderTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task BufferedRead_PreservesScaleAndSignAcrossPaddedFieldsAndRows()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            select sign * 1.2300000000,
                   (sign * 7922816251426433759354395033.5)::numeric(38,10),
                   (sign * 1234567890123456789.123456789)::numeric(38,12),
                   (sign * 79228162514264337593543950.335)::numeric(38,12),
                   (sign * 100000000000000000000)::numeric(38,10), sign
            from (values (1), (-1)) as a(sign) order by sign
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        foreach (var sign in new[] { -1, 1 })
        {
            (await reader.ReadAsync(ct)).Should().BeTrue();
            decimal.GetBits(reader.ReadLedgerDecimal(0)).Should().Equal(decimal.GetBits(reader.GetDecimal(0)));
            reader.ReadLedgerDecimal(1).Should().Be(sign * 7922816251426433759354395033.5m);
            reader.ReadLedgerDecimal(2).Should().Be(sign * 1234567890123456789.123456789m);
            reader.ReadLedgerDecimal(3).Should().Be(sign * 79228162514264337593543950.335m);
            decimal.GetBits(reader.ReadLedgerDecimal(4)).Should().Equal(decimal.GetBits(reader.GetDecimal(4)));
            reader.GetInt32(5).Should().Be(sign);
        }
        (await reader.ReadAsync(ct)).Should().BeFalse();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task BufferedRead_RejectsUnrepresentableCoefficientsWithoutRounding()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            select 7922816251426433759354395033.6::numeric(38,10),
                   -1234567890123456789.123456789001::numeric(38,12),
                   9999999999999999999999999999.9999999999::numeric(38,10),
                   0.00000000000000000000000000001::numeric(38,29),
                   'NaN'::numeric, null::numeric, 42
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        (await reader.ReadAsync(ct)).Should().BeTrue();
        for (var ordinal = 0; ordinal < 4; ordinal++)
        {
            var column = ordinal;
            var read = () => reader.ReadLedgerDecimal(column);
            read.Should().Throw<Exception>().Where(ex => ex is OverflowException || ex is IndexOutOfRangeException);
        }
        var nan = () => reader.ReadLedgerDecimal(4);
        nan.Should().Throw<InvalidCastException>();
        var missing = () => reader.ReadLedgerDecimal(5);
        missing.Should().Throw<InvalidCastException>();
        var invalid = () => reader.ReadLedgerDecimal(7);
        invalid.Should().Throw<IndexOutOfRangeException>();
        reader.GetInt32(6).Should().Be(42);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CouponTotal_ReadsEmptyAndPaddedAggregatesExactly()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            select coalesce(sum(amount), 0)
            from (values (1234567890123456788.123456789::numeric(38,12)), (1::numeric(38,12))) as cash(amount)
            where @include
            """, connection);
        var include = command.Parameters.AddWithValue("include", false);
        (await command.ReadLedgerTotalAsync(ct)).Should().Be(0m);
        include.Value = true;
        (await command.ReadLedgerTotalAsync(ct)).Should().Be(1234567890123456789.123456789m);
    }
}
