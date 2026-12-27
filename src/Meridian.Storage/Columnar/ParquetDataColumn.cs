using Parquet;
using Parquet.Schema;

namespace Meridian.Storage.Columnar;

/// <summary>
/// One flat Parquet column: a field and its values, one per row.
/// </summary>
/// <remarks>
/// Parquet.Net 6 removed <c>Parquet.Data.DataColumn</c> and replaced it with typed
/// <c>WriteAsync&lt;T&gt;</c>/<c>ReadAsync&lt;T&gt;</c> calls on the row-group writer and reader.
/// This keeps Meridian's column-at-a-time call sites unchanged: <see cref="Data"/> holds a
/// <c>T[]</c> for a required field, a <c>T?[]</c> for a nullable value-type field, and a
/// <c>string[]</c> or <c>byte[][]</c> for text and binary fields, exactly as <c>DataColumn.Data</c> did.
/// Repeated (array) fields are not supported.
/// </remarks>
public sealed class ParquetDataColumn
{
    public ParquetDataColumn(DataField field, Array data)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(data);
        if (field.IsArray)
            throw new NotSupportedException($"Parquet field '{field.Name}' is repeated; only flat columns are supported.");

        Field = field;
        Data = data;
    }

    /// <summary>The schema field this column belongs to.</summary>
    public DataField Field { get; }

    /// <summary>The column values, one element per row.</summary>
    public Array Data { get; }

    /// <summary>
    /// Joins columns of the same field (for example one per row group) into a single column.
    /// </summary>
    public static ParquetDataColumn Concat(IReadOnlyList<ParquetDataColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
            throw new ArgumentException("At least one column is required.", nameof(columns));

        var first = columns[0];
        var elementType = first.Data.GetType().GetElementType()!;
        var total = 0;
        foreach (var column in columns)
        {
            if (!column.Field.Equals(first.Field) || column.Data.GetType().GetElementType() != elementType)
                throw new ArgumentException("Only columns of the same field and element type can be joined.", nameof(columns));
            total = checked(total + column.Data.Length);
        }

        var data = Array.CreateInstance(elementType, total);
        var offset = 0;
        foreach (var column in columns)
        {
            Array.Copy(column.Data, 0, data, offset, column.Data.Length);
            offset += column.Data.Length;
        }

        return new ParquetDataColumn(first.Field, data);
    }
}

/// <summary>
/// Column-at-a-time write and read helpers over the Parquet.Net 6 row-group API.
/// </summary>
public static class ParquetColumnExtensions
{
    private static readonly Dictionary<Type, IColumnCodec> Codecs = BuildCodecs();

    /// <summary>
    /// Writes <paramref name="column"/> as the next column of the row group.
    /// </summary>
    public static Task WriteColumnAsync(
        this ParquetRowGroupWriter writer,
        ParquetDataColumn column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(column);
        ct.ThrowIfCancellationRequested();

        switch (column.Data)
        {
            case string?[] strings:
                return writer.WriteAsync(column.Field, strings!);
            case byte[]?[] bytes:
                return writer.WriteAsync(column.Field, bytes!);
        }

        var elementType = column.Data.GetType().GetElementType()!;
        var valueType = Nullable.GetUnderlyingType(elementType) ?? elementType;
        if (!Codecs.TryGetValue(valueType, out var codec))
            throw new NotSupportedException($"Parquet column '{column.Field.Name}' has unsupported element type {elementType}.");

        return codec.WriteAsync(writer, column, ct);
    }

    /// <summary>
    /// Reads all values of <paramref name="field"/> in this row group.
    /// </summary>
    public static async Task<ParquetDataColumn> ReadColumnAsync(
        this ParquetRowGroupReader reader,
        DataField field,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(field);
        if (field.IsArray)
            throw new NotSupportedException($"Parquet field '{field.Name}' is repeated; only flat columns are supported.");

        var rowCount = checked((int)reader.RowCount);
        var clrType = field.ClrType;
        if (clrType == typeof(string) || clrType == typeof(ReadOnlyMemory<char>))
        {
            var strings = new string[rowCount];
            await reader.ReadAsync(field, strings.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
            return new ParquetDataColumn(field, strings);
        }

        if (clrType == typeof(byte[]) || clrType == typeof(ReadOnlyMemory<byte>))
        {
            var bytes = new byte[rowCount][];
            await reader.ReadAsync(field, bytes.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
            return new ParquetDataColumn(field, bytes);
        }

        var valueType = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (!Codecs.TryGetValue(valueType, out var codec))
            throw new NotSupportedException($"Parquet field '{field.Name}' has unsupported type {clrType}.");

        return await codec.ReadAsync(reader, field, rowCount, ct).ConfigureAwait(false);
    }

    private static Dictionary<Type, IColumnCodec> BuildCodecs()
    {
        IColumnCodec[] codecs =
        [
            new ColumnCodec<bool>(),
            new ColumnCodec<byte>(),
            new ColumnCodec<sbyte>(),
            new ColumnCodec<short>(),
            new ColumnCodec<ushort>(),
            new ColumnCodec<int>(),
            new ColumnCodec<uint>(),
            new ColumnCodec<long>(),
            new ColumnCodec<ulong>(),
            new ColumnCodec<float>(),
            new ColumnCodec<double>(),
            new ColumnCodec<decimal>(),
            new ColumnCodec<Parquet.Data.BigDecimal>(),
            new ColumnCodec<DateTime>(),
            new ColumnCodec<DateOnly>(),
            new ColumnCodec<TimeOnly>(),
            new ColumnCodec<TimeSpan>(),
            new ColumnCodec<Guid>(),
        ];
        return codecs.ToDictionary(static codec => codec.ValueType);
    }

    private interface IColumnCodec
    {
        Type ValueType { get; }

        Task WriteAsync(ParquetRowGroupWriter writer, ParquetDataColumn column, CancellationToken ct);

        Task<ParquetDataColumn> ReadAsync(ParquetRowGroupReader reader, DataField field, int rowCount, CancellationToken ct);
    }

    private sealed class ColumnCodec<T> : IColumnCodec
        where T : struct
    {
        public Type ValueType => typeof(T);

        public Task WriteAsync(ParquetRowGroupWriter writer, ParquetDataColumn column, CancellationToken ct) =>
            column.Data switch
            {
                T[] values => writer.WriteAsync(column.Field, (ReadOnlyMemory<T>)values, cancellationToken: ct),
                T?[] values => writer.WriteAsync(column.Field, (ReadOnlyMemory<T?>)values, cancellationToken: ct),
                _ => throw new NotSupportedException($"Parquet column '{column.Field.Name}' has unsupported data {column.Data.GetType()}."),
            };

        public async Task<ParquetDataColumn> ReadAsync(ParquetRowGroupReader reader, DataField field, int rowCount, CancellationToken ct)
        {
            if (field.IsNullable)
            {
                var nullable = new T?[rowCount];
                await reader.ReadAsync(field, nullable.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
                return new ParquetDataColumn(field, nullable);
            }

            var values = new T[rowCount];
            await reader.ReadAsync(field, values.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
            return new ParquetDataColumn(field, values);
        }
    }
}
