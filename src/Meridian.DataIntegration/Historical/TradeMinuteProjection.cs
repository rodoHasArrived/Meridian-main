using System.Text.Json;
using Meridian.Contracts.Integrity;

namespace Meridian.DataIntegration.Historical;

/// <summary>Disposable per-source chart data. Only use a private, trusted directory outside the archive.</summary>
internal sealed class TradeMinuteProjection(string directory, string source, string symbol)
{
    private const int MaximumBytes = 4 * 1024 * 1024;
    // v1 projected only the whole-unit size, even when an exact quantity was retained.
    private readonly string _key = Sha256Digest.ComputeUtf8($"minutes-v2\0{Path.GetFullPath(source)}\0{symbol}");
    private string Location => Path.Combine(directory, _key + ".minutes");

    private sealed record Snapshot(string Key, string Digest, TradeMinute[] Minutes);

    public async Task<TradeMinute[]?> ReadAsync(string digest, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(Location))
                return null;

            await using var file = File.OpenRead(Location);
            if (file.Length is <= 64 or > MaximumBytes)
                return null;
            var bytes = new byte[(int)file.Length];
            await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (Sha256Digest.Compute(bytes.AsSpan(64)) != System.Text.Encoding.ASCII.GetString(bytes, 0, 64))
                return null;
            var snapshot = JsonSerializer.Deserialize<Snapshot>(bytes.AsSpan(64));
            return snapshot is { Minutes: not null } && snapshot.Key == _key && snapshot.Digest == digest &&
                snapshot.Minutes.All(static m => m is { TradeCount: > 0 }) ? snapshot.Minutes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    public async Task SaveAsync(string digest, IReadOnlyList<TradeMinute> minutes, CancellationToken ct)
    {
        if (minutes.Count > 1440)
            return;
        var temp = Location + "." + Guid.NewGuid().ToString("N");
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(_key, digest, minutes.ToArray()));
            if (bytes.Length > MaximumBytes - 64)
                return;
            Directory.CreateDirectory(directory);
            try
            {
                await using (var file = File.Create(temp))
                {
                    await file.WriteAsync(System.Text.Encoding.ASCII.GetBytes(Sha256Digest.Compute(bytes)), ct).ConfigureAwait(false);
                    await file.WriteAsync(bytes, ct).ConfigureAwait(false);
                }
                File.Move(temp, Location, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // The source scan already supplied the result. A projection is always optional.
        }
    }
}
