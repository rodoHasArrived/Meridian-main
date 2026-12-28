using Meridian.Contracts.Integrity;

namespace Meridian.DataIntegration.Historical;

/// <summary>Disposable closed-day minutes. Never match an archive scanner's *.jsonl* glob.</summary>
internal static class TradeMinuteArchive
{
    // Older sidecars held integer volume without exact-size coverage. Rebuild from the source.
    private const int Format = 2;
    private const int MaxBytes = 16 * 1024 * 1024;

    private static string Sidecar(string path, string symbol)
    {
        var key = Sha256Digest.ComputeUtf8(Path.GetFileName(path) + "\0" + symbol);
        return Path.Combine(Path.GetDirectoryName(path)!, key + ".minutes");
    }

    public static TradeMinute[]? Read(string path, string symbol, StoredFileVersion version)
    {
        try
        {
            var file = new FileInfo(Sidecar(path, symbol));
            if (!file.Exists || file.Length is < 56 or > MaxBytes)
                return null;

            using var input = file.OpenRead();
            var bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);
            if (!Sha256Digest.ComputeBytes(bytes.AsSpan(32)).AsSpan().SequenceEqual(bytes.AsSpan(0, 32)))
                return null;

            using var stream = new MemoryStream(bytes, 32, bytes.Length - 32);
            using var reader = new BinaryReader(stream);
            if (reader.ReadInt32() != Format || reader.ReadInt64() != version.Length ||
                reader.ReadInt64() != version.LastWriteUtc.Ticks || reader.ReadString() != symbol)
                return null;
            var count = reader.ReadInt32();
            if (count < 0 || count > bytes.Length / 100)
                return null;
            var minutes = new TradeMinute[count];
            for (var i = 0; i < count; i++)
                minutes[i] = TradeMinute.Read(reader);
            return stream.Position == stream.Length && StoredFileVersion.TryRead(path) == version ? minutes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException)
        {
            return null;
        }
    }

    public static void Write(string path, string symbol, StoredFileVersion version, IReadOnlyList<TradeMinute> minutes)
    {
        var file = Sidecar(path, symbol);
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using var stream = new MemoryStream();
            stream.Position = 32;
            using var writer = new BinaryWriter(stream);
            writer.Write(Format);
            writer.Write(version.Length);
            writer.Write(version.LastWriteUtc.Ticks);
            writer.Write(symbol);
            writer.Write(minutes.Count);
            foreach (var minute in minutes)
            {
                minute.Write(writer);
                if (stream.Length > MaxBytes)
                    return;
            }
            var data = stream.GetBuffer().AsSpan(0, (int)stream.Length);
            Sha256Digest.ComputeBytes(data[32..], data[..32]);
            File.WriteAllBytes(temp, data);
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only archive or competing writer cannot invalidate the chart.
            try
            { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
