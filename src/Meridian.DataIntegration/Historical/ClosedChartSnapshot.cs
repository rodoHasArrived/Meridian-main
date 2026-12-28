using System.Globalization;
using Meridian.Contracts.Integrity;

namespace Meridian.DataIntegration.Historical;

/// <summary>
/// One disposable view per symbol for reopening a closed multi-day chart. Any change
/// to the request or discovered files falls through to the per-day minute reader.
/// </summary>
internal sealed class ClosedChartSnapshot
{
    private const int Format = 1;
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly string _path;
    private readonly byte[] _identity;
    private readonly List<string> _files;
    private readonly StoredFileVersion[] _versions;

    private ClosedChartSnapshot(string root, List<string> files, HistoricalBarsQuery query)
    {
        _path = Path.Combine(root, Sha256Digest.ComputeUtf8(query.Symbol) + ".chart");
        _files = new List<string>(files);
        _files.Sort(StringComparer.Ordinal);
        _versions = new StoredFileVersion[files.Count];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Format);
        writer.Write(CultureInfo.CurrentCulture.Name);
        writer.Write(query.Symbol);
        writer.Write(query.From!.Value.DayNumber);
        writer.Write(query.To!.Value.DayNumber);
        writer.Write(query.IntervalMinutes);
        writer.Write(query.MaxBars ?? 5000);
        writer.Write(query.DataType ?? "");
        for (var i = 0; i < _files.Count; i++)
        {
            var file = _files[i];
            var version = StoredFileVersion.TryRead(file) ?? throw new FileNotFoundException();
            _versions[i] = version;
            writer.Write(file);
            writer.Write(version.Length);
            writer.Write(version.LastWriteUtc.Ticks);
        }
        _identity = Sha256Digest.ComputeBytes(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }

    public static ClosedChartSnapshot? Create(string root, List<string> files, HistoricalBarsQuery query, TimeProvider time)
    {
        if (query.From is not { } from || query.To is not { } to || from >= to ||
            to.DayNumber + 1 >= DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime).DayNumber ||
            files.Count is < 2 or > 4096)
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
            if (file.Length is < 64 or > MaxBytes)
                return null;
            var data = new byte[(int)file.Length];
            file.ReadExactly(data);
            if (!data.AsSpan(32, 32).SequenceEqual(_identity) ||
                !data.AsSpan(0, 32).SequenceEqual(Sha256Digest.ComputeBytes(data.AsSpan(32))))
                return null;

            using var reader = new BinaryReader(new MemoryStream(data, 64, data.Length - 64));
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
                    reader.ReadInt64(), reader.ReadDecimal(), reader.ReadInt32(),
                    reader.ReadBoolean() ? reader.ReadString() : null, reader.ReadBoolean() ? reader.ReadBoolean() : null));
            }
            return Unchanged() ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException)
        {
            return null;
        }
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
            if (!Unchanged())
                return;
            using var stream = new MemoryStream();
            stream.Position = 32;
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
                if (stream.Length > MaxBytes)
                    return;
            }
            var bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
            Sha256Digest.ComputeBytes(bytes[32..], bytes[..32]);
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
