using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.DataIntegration.Historical;
using Xunit;

namespace Meridian.Tests.DataIntegration.Historical;

/// <summary>
/// Bars must stay exactly what <see cref="HistoricalBarsOracle"/> returns, down to how a price is written.
/// </summary>
public sealed class HistoricalBarsEquivalenceTests : IDisposable
{
    private const string Symbol = "AAPL";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-bars-equivalence-" + Guid.NewGuid().ToString("N"));

    public HistoricalBarsEquivalenceTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task GetBarsAsync_ReturnsTheReferenceBarsForRandomFiles()
    {
        var fromMemory = 0;
        for (var seed = 1; seed <= 60; seed++)
        {
            var random = new Random(seed);
            var root = Path.Combine(_root, seed.ToString(Inv));
            WriteRandomFiles(root, random);
            var opened = 0;
            // Tomorrow, so that the files just written count as left alone.
            var service = new HistoricalDataQueryService(root, null, path =>
            {
                Interlocked.Increment(ref opened);
                return File.OpenRead(path);
            }, new LaterClock(TimeSpan.FromDays(1)));
            var oracle = new HistoricalBarsOracle(root);

            foreach (var interval in new[] { 1, 5, 7, 60, 390, 1440, 10_080 })
            {
                foreach (var forDisplay in new[] { false, true, true })
                {
                    var query = new HistoricalBarsQuery(
                        Symbol, interval,
                        random.Next(3) == 0 ? null : new DateOnly(2024, 6, random.Next(1, 4)),
                        random.Next(3) == 0 ? null : new DateOnly(2024, 6, random.Next(4, 7)),
                        MaxBars: random.Next(3) == 0 ? random.Next(1, 40) : null,
                        ForDisplay: forDisplay);
                    var before = opened;

                    var expected = await oracle.GetBarsAsync(query);
                    var actual = await service.GetBarsAsync(query);

                    Describe(actual).Should().Be(Describe(expected), "seed {0}, {1}", seed, query);
                    if (forDisplay && expected.FilesProcessed > opened - before)
                        fromMemory++;
                }
            }
        }

        fromMemory.Should().BePositive("the comparison must also cover bars taken from memory");
    }

    public static TheoryData<string> OddLines() => new()
    {
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":100.00,"size":10}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"aapl","type":"TRADE","payload":{"price":1e2,"size":10}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":10,"payload":{"kind":"Trade","price":1.50,"size":0}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3.0,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":"100.00","size":" 7 "}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":"abc","size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1.0}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1e1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":-1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":0,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1e40,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":99999999999999999999}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":null,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":null}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":null,"type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","Symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"Price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"\u0041APL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","s\u0079mbol":"AAPL","type":3,"payload":{"pric\u0065":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"\ud800","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":2,"symbol":"MSFT","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"price":2,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1},"payload":{"price":3,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1},"payload":null}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"source":"IB","source":null,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"source":"\u0041LPACA","payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"source":" unknown","payload":{"price":1,"size":1,"isAdjusted":"true"}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"source":"unknown","payload":{"price":1,"size":1,"isAdjusted":false}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"source":"börse","payload":{"price":1,"size":1,"extra":{"price":9,"size":[1,2]}}}""",
        """{"timestamp":"2024-06-03","symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00","symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00.1234567+05:30","symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"06/03/2024 14:30","symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"timestamp":"bad","price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"timestamp":"2024-06-03T15:30:00Z","price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"timestamp":1717426200000,"price":1,"size":1}}""",
        """{"timestamp":1717426200,"symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":9223372036854775807,"symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":{"at":1},"symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1}} trailing""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1},}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"si""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":01,"size":1}}""",
        """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1},"note":"\q"}""",
        """  {"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}  """,
        "[]", "3", "null", "\"text\"", "{}", "{", "not json", "\u00a0", "\0\0\0"
    };

    [Theory]
    [MemberData(nameof(OddLines))]
    public void TryRead_TreatsAnOddLineAsTheDocumentReaderDoes(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line);

        var actual = Outcome(() => new HistoricalTradeLineReader(Symbol).TryRead(bytes, out var trade) ? trade : null);

        actual.Should().Be(Outcome(() => HistoricalTradeLineReader.TryReadDocument(line, Symbol, out var trade) ? trade : null));
    }

    [Theory]
    [InlineData("symbol\":\"AAPL", "symbol\":\"AAPL\u0001")]
    [InlineData("source\":\"IB", "source\":\"I\u0001B")]
    [InlineData("14:30:00Z\"", "14:30:00Z\u0001\"")]
    [InlineData("note", "no\u0001te")]
    [InlineData(":100", ":\u0001100")]
    public void TryRead_TreatsBytesThatAreNotUtf8AsTheDocumentReaderDoes(string original, string damaged)
    {
        const string line = """{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"source":"IB","payload":{"price":100,"size":1},"note":1}""";
        var bytes = Encoding.UTF8.GetBytes(line.Replace(original, damaged, StringComparison.Ordinal));
        bytes.Should().Contain((byte)1);
        // The start of a three-byte character with nothing after it.
        bytes.AsSpan().Replace((byte)1, (byte)0xE2);

        var actual = Outcome(() => new HistoricalTradeLineReader(Symbol).TryRead(bytes, out var trade) ? trade : null);

        actual.Should().Be(Outcome(() =>
            HistoricalTradeLineReader.TryReadDocument(Encoding.UTF8.GetString(bytes), Symbol, out var trade) ? trade : null));
    }

    [Fact]
    public void MinuteAfterATradeWhoseValueOverflowed_SetsTheRegimeAsATradeDoes()
    {
        var (byTrade, byMinute) = (new HistoricalBarAccumulator(default), new HistoricalBarAccumulator(default));
        foreach (var bar in new[] { byTrade, byMinute })
            bar.Invoking(each => each.Add(decimal.MaxValue, 7, "IB", null)).Should().Throw<OverflowException>();

        byTrade.Add(1m, 1, "IB", true);
        AddAsMinute(byMinute, new HistoricalTradePrint(default, 1m, 1, "IB", true));

        byMinute.ToPoint().Should().Be(byTrade.ToPoint());
        byMinute.ToPoint().IsAdjusted.Should().BeTrue();
    }

    [Fact]
    public void MinuteAfterTradesWithMoreDecimals_IsStillExact()
    {
        var bar = new HistoricalBarAccumulator(default);
        bar.Add(1.2345m, 1, "IB", null);

        AddAsMinute(bar, new HistoricalTradePrint(default, 2m, 1, "IB", null));

        bar.IsExact.Should().BeTrue("nothing was rounded, so the minute's file need not be read again");
    }

    private static void AddAsMinute(HistoricalBarAccumulator bar, HistoricalTradePrint trade)
    {
        var minutes = new HistoricalMinuteBars.Builder();
        minutes.Add(trade);
        var built = minutes.Build(readAsText: false);
        bar.AddMinute(built.Minutes.Single(), built.Sources, fileIndex: 1);
    }

    private static string Outcome(Func<HistoricalTradePrint?> read)
    {
        try
        {
            return read() is { } trade ? FormattableString.Invariant($"{trade}") : "no trade";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static string Describe(HistoricalBarsResult result) => JsonSerializer.Serialize(new
    {
        result.Success,
        result.IsPartial,
        result.FileFailures,
        result.TotalBars,
        result.Sources,
        result.Bars
    });

    private static void WriteRandomFiles(string root, Random random)
    {
        // Ordinary files and files that must be added up by trade, next to each other in some data sets.
        var oddFiles = random.Next(4) switch { 0 => 0, 1 => 1, _ => 5 };
        var (sources, decimals) = (new[] { "ALPACA", "IB", "POLYGON" }, 4);
        var trades = Path.Combine(root, Symbol, "Trade");
        Directory.CreateDirectory(trades);
        for (var day = 1; day <= 6; day++)
        {
            // One label in two letter cases or, now and then, in the other case than the file before.
            sources = oddFiles > 0 && random.Next(oddFiles) == 0 ? ["ALPACA", "alpaca", "IB"]
                : random.Next(6) == 0 ? ["alpaca", "ib"]
                : ["ALPACA", "IB", "POLYGON"];
            // Few decimals, as exchanges print them, or so many that sums and products are rounded.
            decimals = oddFiles > 0 && random.Next(oddFiles) == 0 ? 26 : 4;
            var lines = Enumerable.Range(0, random.Next(0, 400)).Select(_ => RandomLine(random, day, sources, decimals)).ToList();
            WriteFile(Path.Combine(trades, $"2024-06-0{day}.jsonl"), lines, random);

            // Quotes in their own directory never add to a bar.
            var quotes = Path.Combine(root, Symbol, "BboQuote");
            Directory.CreateDirectory(quotes);
            File.WriteAllText(Path.Combine(quotes, $"2024-06-0{day}.jsonl"), Quote(At(random, day)) + "\n");
        }

        // A flat file for two symbols and one without a date.
        File.WriteAllLines(Path.Combine(root, "MSFT_AAPL_2024-06-03.jsonl"),
            Enumerable.Range(0, 20).Select(index => index % 2 == 0 ? RandomLine(random, 3, sources, decimals) : Trade(random, At(random, 3), "MSFT", "IB", 2)));
        File.WriteAllLines(Path.Combine(root, "AAPL_import.jsonl"), [Trade(random, At(random, 2), Symbol, "IB", 2)]);
    }

    private static void WriteFile(string path, List<string> lines, Random random)
    {
        var bytes = new List<byte>();
        var kind = random.Next(12);
        if (kind == 0)
            bytes.AddRange(Encoding.UTF8.Preamble.ToArray());
        if (kind == 1)
            bytes.AddRange(Encoding.Unicode.Preamble.ToArray());
        foreach (var line in lines)
        {
            var text = line + random.Next(20) switch { 0 => "\r\n", 1 => "\r", 2 => "\n\n", 3 => "\n \t\n", _ => "\n" };
            bytes.AddRange(kind == 1 ? Encoding.Unicode.GetBytes(text) : Encoding.UTF8.GetBytes(text));
            if (kind != 1 && random.Next(60) == 0)
            {
                // A byte that is not UTF-8, inside the source label.
                bytes.AddRange("""{"timestamp":"2024-06-03T14:30:00Z","symbol":"AAPL","type":3,"source":"X"""u8.ToArray());
                bytes.Add(0xFF);
                bytes.AddRange("\",\"payload\":{\"price\":5,\"size\":1}}\n"u8.ToArray());
            }
        }

        if (kind == 2 && lines.Count > 0)
            bytes.RemoveRange(bytes.Count - 12, 12);
        var content = bytes.ToArray();
        if (random.Next(2) == 0)
        {
            File.WriteAllBytes(path, content);
            return;
        }

        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(content);
        var archive = compressed.ToArray();
        if (kind == 3 && archive.Length > 200)
            archive.AsSpan(archive.Length / 2, 40).Fill(0xA5);
        if (kind == 4 && archive.Length > 200)
            archive = archive[..(archive.Length / 2)];
        File.WriteAllBytes(path + ".gz", archive);
    }

    private static string RandomLine(Random random, int day, string[] sources, int decimals)
    {
        var at = At(random, day);
        return random.Next(400) switch
        {
            < 40 => Quote(at),
            < 48 => "{\"timestamp\":\"" + at.ToString("o", Inv),
            < 54 => "not json",
            < 58 => $$$"""{"timestamp":{{{at.ToUnixTimeMilliseconds()}}},"symbol":"AAPL","type":"Trade","payload":{"price":"101.5","size":"3"}}""",
            // A numeric timestamp out of range, and a line that is not an object, make the read fail there.
            58 => """{"timestamp":9223372036854775807,"symbol":"AAPL","type":3,"payload":{"price":1,"size":1}}""",
            59 when random.Next(3) == 0 => "[1]",
            < 64 => $$$"""{"timestamp":"{{{at:o}}}","symbol":"AAPL","type":3,"payload":{"price":3,"size":{{{long.MaxValue}}}}}""",
            65 when random.Next(3) == 0 => $$$"""{"timestamp":"{{{at:o}}}","symbol":"AAPL","type":3,"payload":{"price":79228162514264337593543950335,"size":7}}""",
            < 76 => Trade(random, at, "aapl", null, decimals),
            < 80 => Trade(random, at, "TSLA", "IB", decimals),
            _ => Trade(random, at, Symbol, random.Next(20) == 0 ? null : sources[Math.Min(random.Next(12), sources.Length - 1)], decimals)
        };
    }

    // Mostly the regular session, sometimes across the day's edge, never in order, with two UTC offsets.
    private static DateTimeOffset At(Random random, int day)
    {
        var seconds = random.Next(8) == 0 ? random.Next(-7200, 93_600) : random.Next(48_600, 72_000);
        var at = new DateTimeOffset(2024, 6, day, 0, 0, 0, TimeSpan.Zero).AddSeconds(seconds).AddTicks(random.Next(10_000_000));
        return random.Next(2) == 0 ? at : at.ToOffset(TimeSpan.FromHours(-4));
    }

    private static string Trade(Random random, DateTimeOffset at, string symbol, string? source, int decimals)
    {
        // The same price written with more or fewer zeros is a different text in the result.
        var price = decimals > 10
            ? 1m + new decimal(random.Next(), random.Next(), random.Next(1_000_000), false, 26)
            : random.Next(98, 103) + new decimal(random.Next(0, 4) * 2500, 0, 0, false, 4);
        var text = random.Next(3) == 0 ? price.ToString("0.############################", Inv) : price.ToString(Inv);
        var adjusted = random.Next(10) switch { 0 => ",\"isAdjusted\":true", 1 => ",\"isAdjusted\":null", _ => ",\"isAdjusted\":false" };
        var label = source is null ? "" : $"\"source\":\"{source}\",";
        var own = random.Next(5) == 0 ? "" : $"\"timestamp\":\"{at:o}\",";
        return $$$"""{"timestamp":"{{{at:o}}}","symbol":"{{{symbol}}}","type":3,{{{label}}}"payload":{"kind":"trade",{{{own}}}"symbol":"{{{symbol}}}","price":{{{text}}},"size":{{{random.Next(0, 500)}}}{{{adjusted}}}},"sequence":7}""";
    }

    private static string Quote(DateTimeOffset at) =>
        $$$"""{"timestamp":"{{{at:o}}}","symbol":"AAPL","type":2,"payload":{"kind":"bbo","timestamp":"{{{at:o}}}","bidPrice":99,"askPrice":101,"price":100,"size":5}}""";

    /// <summary>The system clock moved ahead.</summary>
    internal sealed class LaterClock(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + ahead;
    }
}
