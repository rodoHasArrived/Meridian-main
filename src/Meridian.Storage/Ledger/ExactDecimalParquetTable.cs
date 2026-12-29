using System.Globalization;
using Meridian.Storage.Columnar;
using Parquet;
using Parquet.Schema;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Writes a table of invariant text cells to Parquet, with the named columns as exact DECIMAL. A value
/// that does not fit the 38-digit contract fails the export; nothing is rounded or truncated.
/// </summary>
public static class ExactDecimalParquetTable
{
    public static async Task<byte[]> WriteAsync(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlySet<string> decimalColumns, Dictionary<string, string> metadata, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(decimalColumns);
        var data = new List<(DataField Field, Array Values)>();
        for (var index = 0; index < headers.Count; index++)
        {
            var values = rows.Select(row => row[index]).ToArray();
            if (decimalColumns.Contains(headers[index]))
            {
                var amounts = values.Select(value => value.Length == 0 ? (decimal?)null : decimal.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                var scale = amounts.Where(value => value.HasValue).Select(value => (decimal.GetBits(value!.Value)[3] >> 16) & 0xff).DefaultIfEmpty(0).Max();
                // Fail rather than truncate a mixed-scale column that exceeds the Parquet decimal contract.
                var integerDigits = amounts.Where(value => value.HasValue).Select(value =>
                    decimal.Truncate(decimal.Abs(value!.Value)).ToString("0", CultureInfo.InvariantCulture).Length).DefaultIfEmpty(1).Max();
                if (integerDigits + scale > 38)
                    throw new InvalidOperationException("The exact decimal values exceed Parquet's supported export precision.");
                data.Add((new DecimalDataField(headers[index], 38, scale, true, isNullable: true), amounts));
            }
            else
                data.Add((new DataField<string>(headers[index]), values));
        }
        // Parquet attaches repetition/definition metadata while constructing the schema; a
        // ParquetDataColumn may only be materialized after its field has that schema ownership.
        var schema = new ParquetSchema(data.Select(column => column.Field));
        var columns = data.Select(column => new ParquetDataColumn(column.Field, column.Values)).ToArray();
        using var output = new MemoryStream();
        await using (var writer = await ParquetWriter.CreateAsync(schema, output, cancellationToken: ct).ConfigureAwait(false))
        {
            writer.CustomMetadata = metadata;
            using var group = writer.CreateRowGroup();
            foreach (var column in columns)
                await group.WriteColumnAsync(column, ct).ConfigureAwait(false);
        }
        return output.ToArray();
    }
}
