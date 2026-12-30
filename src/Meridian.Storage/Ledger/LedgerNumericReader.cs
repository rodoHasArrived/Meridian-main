using System.Buffers.Binary;
using System.Data;
using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Read a numeric from a buffered ledger result. Keep the provider's value and
/// scale whenever it succeeds, including zeros in retained currency amounts.
/// </summary>
internal static class LedgerNumericReader
{
    internal static decimal ReadLedgerDecimal(this NpgsqlDataReader reader, int ordinal)
    {
        try
        {
            return reader.GetDecimal(ordinal);
        }
        catch (Exception ex) when (ex is OverflowException or IndexOutOfRangeException)
        {
            // Npgsql 10.0.4 can fail on an eight-group coefficient before
            // dropping insignificant zeros inserted by numeric(38,10/12).
            if (!TryReadPaddedValue(reader, ordinal, out var value))
                throw;
            return value;
        }
    }

    // ExecuteScalar uses the same conversion without exposing the buffered
    // field. The two coupon queries always return one row, even for no matches.
    internal static async Task<decimal> ReadLedgerTotalAsync(this NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new InvalidDataException("The ledger aggregate returned no row.");
        return reader.ReadLedgerDecimal(0);
    }

    // PostgreSQL numeric_send writes four big-endian Int16 header fields
    // followed by base-10000 digits. Only the eight-group edge is needed.
    // At most 32 decimal digits fit here, well inside UInt128.
    private static bool TryReadPaddedValue(NpgsqlDataReader reader, int ordinal, out decimal value)
    {
        value = default;
        if ((uint)ordinal >= (uint)reader.FieldCount ||
            reader.GetPostgresType(ordinal) is not { Namespace: "pg_catalog", Name: "numeric" })
            return false;

        using var stream = reader.GetStream(ordinal);
        Span<byte> binary = stackalloc byte[24];
        if (!stream.CanSeek || stream.Length != binary.Length)
            return false;
        stream.ReadExactly(binary);

        var count = BinaryPrimitives.ReadInt16BigEndian(binary);
        var weight = BinaryPrimitives.ReadInt16BigEndian(binary[2..]);
        var sign = BinaryPrimitives.ReadUInt16BigEndian(binary[4..]);
        var storedScale = BinaryPrimitives.ReadUInt16BigEndian(binary[6..]);
        if (count != 8 || weight is < 0 or > 7 || sign is not (0 or 0x4000) ||
            storedScale is not (10 or 12))
            return false;

        UInt128 coefficient = 0;
        for (var offset = 8; offset < binary.Length; offset += 2)
        {
            var digit = BinaryPrimitives.ReadUInt16BigEndian(binary[offset..]);
            if (digit >= 10_000 || (digit == 0 && (offset == 8 || offset == binary.Length - 2)))
                return false;
            coefficient = coefficient * 10_000 + digit;
        }

        // Weight is the exponent of the first group. Never discard a nonzero
        // decimal digit, even if rounding it would produce a valid decimal.
        var scale = 4 * (count - 1 - weight);
        while (scale > 0 && coefficient % 10 == 0)
        {
            coefficient /= 10;
            scale--;
        }
        if (scale > storedScale || coefficient > (UInt128)decimal.MaxValue)
            return false;

        value = new decimal(unchecked((int)coefficient), unchecked((int)(coefficient >> 32)),
            unchecked((int)(coefficient >> 64)), sign == 0x4000, (byte)scale);
        return true;
    }
}
