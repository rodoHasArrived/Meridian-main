using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;

namespace Meridian.Storage.Export;

/// <summary>Exact numeric schema admission over every retained row, using Apache Arrow's decimal builders.</summary>
public sealed partial class AnalysisExportService
{
    private static RecordBatch BuildArrowRecordBatch(
        List<Dictionary<string, object?>> records,
        TimestampSettings timestampSettings,
        bool preserveTextTypes,
        CancellationToken ct)
    {
        var columns = preserveTextTypes ? records[0].Keys.ToList() : PreserveHistoricalBasisColumns(records[0].Keys, records);
        var columnSet = columns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            if (!preserveTextTypes)
                RequireHistoricalBasisColumns(record, columns);
            var extra = record.Keys.FirstOrDefault(column => !columnSet.Contains(column));
            if (extra is not null)
                throw new InvalidDataException(
                    $"Arrow schema changes after the first record: column '{extra}' would be omitted. Export records with different schemas separately.");
        }

        var fields = new List<Field>();
        var arrays = new List<IArrowArray>();
        try
        {
            foreach (var column in columns)
            {
                ct.ThrowIfCancellationRequested();
                var values = records.Select(record => record.GetValueOrDefault(column)).ToArray();
                var type = !preserveTextTypes && column.Equals("IsAdjusted", StringComparison.OrdinalIgnoreCase) && columnSet.Contains("PriceBasis")
                    ? BooleanType.Default
                    : InferArrowType(column, values, timestampSettings, preserveTextTypes);
                fields.Add(new Field(column, type, nullable: true));
                arrays.Add(BuildArrowArray(type, values, ct));
            }

            var schema = CreateArrowSchema(fields, preserveTextTypes);
            return new RecordBatch(schema, arrays, records.Count);
        }
        catch
        {
            // Successful batches own their buffers; release already-built columns on admission failure.
            foreach (var array in arrays)
                array.Dispose();
            throw;
        }
    }

    private static Schema CreateArrowSchema(IEnumerable<Field> fields, bool preserveTextTypes = false) =>
        new(fields, new Dictionary<string, string>
        {
            ["meridian.exportSchema"] = "analysis-arrow.v2",
            ["meridian.numericEncoding"] = preserveTextTypes ? "invariant-text-v1" : "exact-clr-decimal-v1",
            ["meridian.arrowAssemblyVersion"] = typeof(ArrowFileWriter).Assembly.GetName().Version?.ToString() ?? "unknown"
        });

    private static IArrowType InferArrowType(
        string column, IReadOnlyList<object?> values, TimestampSettings timestampSettings, bool preserveTextTypes)
    {
        if (preserveTextTypes)
            return StringType.Default;

        var present = values.Where(static value => value is not null).ToArray();
        if (present.Length == 0)
            return NullType.Default;
        if (present.All(static value => value is long))
            return Int64Type.Default;
        if (present.All(static value => value is long or decimal))
        {
            var scale = 0;
            var integerDigits = 0;
            foreach (var value in present)
            {
                var number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                var bits = decimal.GetBits(number);
                scale = Math.Max(scale, (bits[3] >> 16) & 0xff);
                var integer = decimal.Truncate(decimal.Abs(number)).ToString(CultureInfo.InvariantCulture);
                integerDigits = Math.Max(integerDigits, integer.TrimStart('0').Length);
            }

            // A single CLR decimal fits Decimal128, but a column combining MaxValue and 1e-28
            // needs 57 digits at its shared scale. Decimal256 retains both without rounding.
            var precision = Math.Max(1, integerDigits + scale);
            return precision <= 38 ? new Decimal128Type(precision, scale) : new Decimal256Type(precision, scale);
        }
        if (present.All(static value => value is bool))
            return BooleanType.Default;
        if (present.All(static value => value is string))
        {
            // Never convert an unparseable later timestamp to a fabricated null.
            return LooksLikeTimestampColumn(column) && present.All(value => ConvertToArrowTimestamp(value) is not null)
                ? CreateTimestampType(timestampSettings)
                : StringType.Default;
        }

        throw new InvalidDataException($"Arrow column '{column}' contains incompatible value types; no numeric or text coercion is permitted.");
    }

    private static IArrowArray BuildArrowArray(IArrowType dataType, IReadOnlyList<object?> values, CancellationToken ct)
    {
        switch (dataType)
        {
            case NullType:
                return new NullArray(values.Count);
            case Int64Type:
                var integers = new Int64Array.Builder();
                foreach (var value in values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (value is null)
                        integers.AppendNull();
                    else
                        integers.Append((long)value);
                }
                return integers.Build();
            case Decimal128Type decimalType:
                var decimals = new Decimal128Array.Builder(decimalType);
                foreach (var value in values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (value is null)
                        decimals.AppendNull();
                    else
                        decimals.Append(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                }
                return decimals.Build();
            case Decimal256Type wideDecimalType:
                var wideDecimals = new Decimal256Array.Builder(wideDecimalType);
                foreach (var value in values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (value is null)
                        wideDecimals.AppendNull();
                    else
                        wideDecimals.Append(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                }
                return wideDecimals.Build();
            case BooleanType:
                var booleans = new BooleanArray.Builder();
                foreach (var value in values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (value is null)
                        booleans.AppendNull();
                    else
                        booleans.Append((bool)value);
                }
                return booleans.Build();
            case TimestampType timestampType:
                var timestamps = new TimestampArray.Builder(timestampType);
                foreach (var value in values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (value is null)
                        timestamps.AppendNull();
                    else
                        timestamps.Append(ConvertToArrowTimestamp(value)!.Value);
                }
                return timestamps.Build();
            case StringType:
                var strings = new StringArray.Builder();
                foreach (var value in values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (value is null)
                        strings.AppendNull();
                    else
                        strings.Append((string)value);
                }
                return strings.Build();
            default:
                throw new NotSupportedException($"Arrow type '{dataType.Name}' is not supported by this export.");
        }
    }
}
