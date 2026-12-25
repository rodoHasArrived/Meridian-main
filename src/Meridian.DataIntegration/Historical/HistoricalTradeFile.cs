using System.Buffers;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Meridian.Contracts.Domain.Enums;

namespace Meridian.DataIntegration.Historical;

/// <summary>Reads the trades of one stored JSONL file, plain or gzip.</summary>
internal static partial class HistoricalTradeFile
{
    private static readonly HashSet<string> OtherEventTypes = Enum.GetNames<MarketEventType>()
        .Except([nameof(MarketEventType.Trade), nameof(MarketEventType.Unknown)], StringComparer.Ordinal)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// False when the storage layout names another event type for the file: in the directory that holds
    /// it, or in its file name. Any other file may hold trades and is read.
    /// </summary>
    /// <param name="relativePath">The path below the data root.</param>
    public static bool MayHoldTrades(string relativePath)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = NameSuffix().Replace(parts[^1], string.Empty).Split('_');
        if (parts[..^1].Concat(name).Contains(nameof(MarketEventType.Trade), StringComparer.OrdinalIgnoreCase))
            return true;

        // {symbol}/{type}/{date}. The first directory is the symbol's own, whatever it is called.
        if (parts.Length >= 3 && OtherEventTypes.Contains(parts[^2]))
            return false;
        // {symbol}/{type}, {symbol}_{type} and {symbol}_{type}_{date}, each with an optional prefix.
        if ((parts.Length >= 2 || name.Length >= 2) && OtherEventTypes.Contains(name[^1]))
            return false;
        for (var index = 1; index < name.Length - 1; index++)
        {
            if (OtherEventTypes.Contains(name[index]) && StartsWithYear().IsMatch(name[index + 1]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the file by minute. A read that fails is reported in <see cref="HistoricalMinuteBars.Failure"/>
    /// with the trades read before it. Only cancellation is thrown.
    /// </summary>
    public static async Task<HistoricalMinuteBars> ReadMinutesAsync(
        Func<string, Stream> openRead, string path, string symbol, CancellationToken ct)
    {
        try
        {
            var bytes = new HistoricalMinuteBars.Builder();
            if (await TryReadUtf8Async(openRead, path, symbol, bytes.Add, ct).ConfigureAwait(false))
                return bytes.Build(readAsText: false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // How much of a damaged file can be used depends on how it is read, so the text reader decides.
        }

        var text = new HistoricalMinuteBars.Builder();
        try
        {
            await ReadTextAsync(openRead, path, symbol, text.Add, ct).ConfigureAwait(false);
            return text.Build(readAsText: true);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            return text.Build(readAsText: true, ex);
        }
    }

    /// <summary>Passes on each trade in file order, up to where the read fails.</summary>
    /// <param name="openRead">Opens the file.</param>
    /// <param name="path">The file.</param>
    /// <param name="symbol">The symbol whose trades are wanted.</param>
    /// <param name="asText">What <see cref="HistoricalMinuteBars.ReadAsText"/> says about this file.</param>
    /// <param name="add">Takes a trade. What it throws ends the read.</param>
    /// <param name="ct">Cancels the read.</param>
    public static async Task ReadTradesAsync(
        Func<string, Stream> openRead, string path, string symbol, bool asText, Action<HistoricalTradePrint> add, CancellationToken ct)
    {
        if (asText || !await TryReadUtf8Async(openRead, path, symbol, add, ct).ConfigureAwait(false))
            await ReadTextAsync(openRead, path, symbol, add, ct).ConfigureAwait(false);
    }

    private static async Task ReadTextAsync(
        Func<string, Stream> openRead, string path, string symbol, Action<HistoricalTradePrint> add, CancellationToken ct)
    {
        await using var stream = Open(openRead, path);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line) && HistoricalTradeLineReader.TryReadDocument(line, symbol, out var trade))
                add(trade);
        }
    }

    /// <returns>False, with nothing passed on, when the file says it is in another encoding.</returns>
    private static async Task<bool> TryReadUtf8Async(
        Func<string, Stream> openRead, string path, string symbol, Action<HistoricalTradePrint> add, CancellationToken ct)
    {
        var lines = new HistoricalTradeLineReader(symbol);
        await using var stream = Open(openRead, path);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var length = await stream.ReadAtLeastAsync(buffer, 4, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (buffer.AsSpan(0, length) is [0xFE, 0xFF, ..] or [0xFF, 0xFE, ..] or [0, 0, 0xFE, 0xFF, ..])
                return false;
            var start = buffer.AsSpan(0, length) is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
            while (true)
            {
                start += AddCompleteLines(buffer.AsSpan(start, length - start), lines, add);
                buffer.AsSpan(start, length - start).CopyTo(buffer);
                (start, length) = (0, length - start);
                if (length == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.CopyTo(larger, 0);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                var read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    AddLine(buffer.AsSpan(0, length), lines, add);
                    return true;
                }

                length += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int AddCompleteLines(ReadOnlySpan<byte> bytes, HistoricalTradeLineReader lines, Action<HistoricalTradePrint> add)
    {
        var start = 0;
        while (bytes[start..].IndexOfAny((byte)'\n', (byte)'\r') is >= 0 and var end)
        {
            AddLine(bytes.Slice(start, end), lines, add);
            start += end + 1;
        }

        return start;
    }

    private static void AddLine(ReadOnlySpan<byte> line, HistoricalTradeLineReader lines, Action<HistoricalTradePrint> add)
    {
        if (!line.Trim(" \t"u8).IsEmpty && lines.TryRead(line, out var trade))
            add(trade);
    }

    private static Stream Open(Func<string, Stream> openRead, string path)
    {
        var stream = openRead(path);
        return path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(stream, CompressionMode.Decompress)
            : stream;
    }

    // The extension, and the marks storage adds before it for a late or merged part of the same day.
    [GeneratedRegex(@"(\.revision-[0-9]+|\.merged-[0-9a-fA-F]{32})*\.jsonl(\.gz)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameSuffix();

    [GeneratedRegex("^[0-9]{4}", RegexOptions.CultureInvariant)]
    private static partial Regex StartsWithYear();
}
