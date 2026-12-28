using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Meridian.DataIntegration.Historical;

/// <summary>
/// One disposable view per symbol for reopening a closed multi-day chart. Any change
/// to the request or discovered files falls through to the per-day minute reader.
/// </summary>
internal sealed class ClosedChartSnapshot
{
    // Older sidecars held integer volume without exact-size coverage. Rebuild from the source.
    private const int Format = 3;
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly string _path;
    private readonly byte[] _identity;
    private readonly List<string> _files;
    private readonly StoredFileVersion[] _versions;

    private ClosedChartSnapshot(string root, List<string> files, HistoricalBarsQuery query)
    {
        _path = Path.Combine(root, Convert.ToHexString(Encoding.UTF8.GetBytes(query.Symbol)) + ".chart");
        _files = new List<string>(files);
        _files.Sort(StringComparer.Ordinal);
        _versions = new StoredFileVersion[files.Count];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Format);
        writer.Write(CultureInfo.CurrentCulture.Name);
        writer.Write(query.Symbol);
        writer.Write(query.UseEncodedSymbolPath);
        writer.Write(query.From!.Value.DayNumber);
        writer.Write(query.To!.Value.DayNumber);
        writer.Write(query.IntervalMinutes);
        writer.Write(query.MaxBars ?? 5000);
        writer.Write(query.DataType ?? "");
        writer.Write(_files.Count);
        for (var i = 0; i < _files.Count; i++)
        {
            var file = _files[i];
            var version = StoredFileVersion.TryRead(file) ?? throw new FileNotFoundException();
            _versions[i] = version;
            writer.Write(Path.GetRelativePath(root, file));
            writer.Write(version.Length);
            writer.Write(version.LastWriteUtc.Ticks);
        }
        _identity = stream.ToArray();
    }

    public static ClosedChartSnapshot? Create(string root, List<string> files, HistoricalBarsQuery query, TimeProvider time)
    {
        if (query.From is not { } from || query.To is not { } to || from >= to ||
            to.DayNumber + 1 >= DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime).DayNumber ||
            files.Count is < 2 or > 4096 || Encoding.UTF8.GetByteCount(query.Symbol) > 100)
            return null;

        try
        {
            return new(root, files, query);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public HistoricalBarsResult? Read(HistoricalBarsQuery query)
    {
        try
        {
            using var file = File.OpenRead(_path);
            if (file.Length < 4 + _identity.Length || file.Length > MaxBytes)
                return null;
            var data = new byte[(int)file.Length];
            file.ReadExactly(data);
            if (!data.AsSpan(4, _identity.Length).SequenceEqual(_identity) ||
                BinaryPrimitives.ReadUInt32LittleEndian(data) != Checksum(data.AsSpan(4)))
                return null;

            var offset = 4 + _identity.Length;
            using var reader = new BinaryReader(new MemoryStream(data, offset, data.Length - offset));
            var count = reader.ReadInt32();
            var result = new HistoricalBarsResult
            {
                Symbol = query.Symbol,
                IntervalMinutes = query.IntervalMinutes,
                From = query.From,
                To = query.To,
                Success = true,
                FilesProcessed = count,
                TotalFiles = count,
                Message = reader.ReadString()
            };
            var sources = reader.ReadInt32();
            for (var i = 0; i < sources; i++)
                result.Sources.Add(reader.ReadString());
            result.TotalBars = reader.ReadInt32();
            for (var i = 0; i < result.TotalBars; i++)
            {
                result.Bars.Add(new HistoricalBarPoint(new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero),
                    reader.ReadDecimal(), reader.ReadDecimal(), reader.ReadDecimal(), reader.ReadDecimal(),
                    reader.ReadDecimal(), reader.ReadDecimal(), reader.ReadInt32(),
                    reader.ReadBoolean() ? reader.ReadString() : null, reader.ReadBoolean() ? reader.ReadBoolean() : null,
                    ExactSizeTradeCount: reader.ReadInt32()));
            }
            return reader.BaseStream.Position == reader.BaseStream.Length && Unchanged() ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException)
        {
            return null;
        }
    }

    // The query and file manifest are compared byte for byte. CRC32C detects accidental
    // damage to the disposable binary view without starting a cryptographic provider.
    private static uint Checksum(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        while (bytes.Length >= sizeof(ulong))
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            bytes = bytes[sizeof(ulong)..];
        }
        foreach (var b in bytes)
            crc = BitOperations.Crc32C(crc, b);
        return ~crc;
    }

    private bool Unchanged()
    {
        for (var i = 0; i < _files.Count; i++)
            if (StoredFileVersion.TryRead(_files[i]) != _versions[i])
                return false;
        return true;
    }

    public void Write(HistoricalBarsResult result)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            if (_identity.Length > MaxBytes || !Unchanged())
                return;
            using var stream = new MemoryStream();
            stream.Position = 4;
            using var writer = new BinaryWriter(stream);
            writer.Write(_identity);
            writer.Write(result.TotalFiles);
            writer.Write(result.Message!);
            writer.Write(result.Sources.Count);
            foreach (var source in result.Sources)
                writer.Write(source);
            writer.Write(result.TotalBars);
            foreach (var bar in result.Bars)
            {
                writer.Write(bar.Start.UtcTicks);
                writer.Write(bar.Open);
                writer.Write(bar.High);
                writer.Write(bar.Low);
                writer.Write(bar.Close);
                writer.Write(bar.Volume);
                writer.Write(bar.Vwap);
                writer.Write(bar.TradeCount);
                writer.Write(bar.Source is not null);
                if (bar.Source is not null)
                    writer.Write(bar.Source);
                writer.Write(bar.IsAdjusted.HasValue);
                if (bar.IsAdjusted.HasValue)
                    writer.Write(bar.IsAdjusted.Value);
                writer.Write(bar.ExactSizeTradeCount);
                if (stream.Length > MaxBytes)
                    return;
            }
            var bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, Checksum(bytes[4..]));
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
