using System.Globalization;

namespace Meridian.QuantScript.Tests.Indicators;

/// <summary>
/// Replays QuantConnect LEAN's own indicator test vectors (copied from LEAN <c>Tests/TestData</c> at
/// the pinned commit, see <c>LeanVectors/README.md</c>) through the Meridian ports, with LEAN's
/// comparison rule: once the port has a value and the file has an expected value, they agree within
/// LEAN's tolerance. Each test also requires the port to have a value on every expected row after
/// its warm-up, so a port that returned null everywhere could not pass.
/// </summary>
public sealed class LeanIndicatorParityTests
{
    private const double LeanDefaultTolerance = 1e-3;

    [Fact]
    public void MassIndex_MatchesLeanVector()
    {
        var (series, expected) = Load("spy_mass_index_25.txt", "MassIndex");
        AssertParity(series.MassIndex(9, 25).Select(r => r.MassIndex).ToList(), expected, warmUp: 41, LeanDefaultTolerance, expectedCompared: 406);
    }

    [Fact]
    public void KnowSureThing_MatchesLeanVector_ForKstAndSignal()
    {
        // LEAN's test parameters: KnowSureThing(5, 5, 10, 5, 15, 5, 25, 10, 9, Simple).
        var (series, kstExpected) = Load("spy_with_kst.csv", "kst");
        var (_, signalExpected) = Load("spy_with_kst.csv", "signal");
        var result = series.KnowSureThing(5, 5, 10, 5, 15, 5, 25, 10, 9);

        AssertParity(result.Select(r => r.Kst).ToList(), kstExpected, warmUp: 35, LeanDefaultTolerance, expectedCompared: 466);
        AssertParity(result.Select(r => r.Signal).ToList(), signalExpected, warmUp: 43, LeanDefaultTolerance, expectedCompared: 458);
    }

    [Fact]
    public void RogersSatchellVolatility_MatchesLeanVector()
    {
        var (series, expected) = Load("spy_with_rsv.csv", "RSV9");
        AssertParity(series.RogersSatchellVolatility(9).Select(r => r.Volatility).ToList(), expected, warmUp: 9, LeanDefaultTolerance, expectedCompared: 492);
    }

    [Fact]
    public void InternalBarStrength_MatchesLeanVector()
    {
        var (series, expected) = Load("spy_with_ibs.csv", "IBS");
        AssertParity(series.InternalBarStrength().Select(r => r.Ibs).ToList(), expected, warmUp: 1, LeanDefaultTolerance, expectedCompared: 500);
    }

    [Fact]
    public void NormalizedAverageTrueRange_MatchesLeanVector()
    {
        var (series, expected) = Load("spy_natr.txt", "NATR_5");
        AssertParity(series.NormalizedAverageTrueRange(5).Select(r => r.NatrPercent).ToList(), expected, warmUp: 6, LeanDefaultTolerance, expectedCompared: 495);
    }

    [Fact]
    public void TimeSeriesForecast_MatchesLeanVector()
    {
        var (series, expected) = Load("spy_tsf.csv", "tsf");
        AssertParity(series.TimeSeriesForecast(5).Select(r => r.Forecast).ToList(), expected, warmUp: 5, LeanDefaultTolerance, expectedCompared: 396);
    }

    [Fact]
    public void TimeSeriesForecast_MatchesLeanTulipCase()
    {
        // LEAN TimeSeriesForecastTests.ComputesCorrectly (source: tulipindicators.org/tsf), rounded to cents.
        decimal[] closes = [81.59m, 81.06m, 82.87m, 83.00m, 83.61m, 83.15m, 82.84m, 83.99m, 84.55m, 84.36m, 85.53m, 86.54m, 86.89m, 87.77m, 87.29m];
        decimal[] expected = [84.22m, 84.21m, 83.12m, 83.68m, 84.44m, 85.02m, 85.98m, 86.82m, 87.63m, 88.67m, 88.23m];
        var result = CloseSeries(closes).TimeSeriesForecast(5);

        result.Take(4).Should().OnlyContain(r => r.Forecast == null);
        result.Skip(4).Select(r => Math.Round((decimal)r.Forecast!.Value, 2)).Should().Equal(expected);
    }

    [Fact]
    public void TargetDownsideDeviation_MatchesLeanVector()
    {
        // LEAN's TargetDownsideDeviationTests use period 3 and a 1e-6 tolerance.
        var (series, expected) = Load("spy_tdd.csv", "tdd");
        AssertParity(series.TargetDownsideDeviation(3).Select(r => r.DownsideDeviation).ToList(), expected, warmUp: 4, 1e-6, expectedCompared: 397);
    }

    [Fact]
    public void Breadth_MatchesLeanArmsVector_AndRefusesLeanZeroDeclineSubstitution()
    {
        // arms_data.txt has one row per symbol per date; LEAN's value after the last symbol of a
        // date is the value for that date.
        var rows = ReadCsv("arms_data.txt");
        var universe = rows
            .GroupBy(r => r["Symbol"])
            .Select(g => new PriceSeries(g.Key, [.. g.Select(r => new PriceBar(
                ParseDate(r["Date"]), Dec(r["Open"]), Dec(r["High"]), Dec(r["Low"]), Dec(r["Close"]), (long)Dec(r["Volume"])))]))
            .ToList();
        var lastRowPerDate = rows.GroupBy(r => ParseDate(r["Date"])).ToDictionary(g => g.Key, g => g.Last());

        var observations = MarketBreadth.Observe(universe);
        var ratio = MarketBreadth.AdvanceDeclineRatio(observations);
        var volumeRatio = MarketBreadth.AdvanceDeclineVolumeRatio(observations);
        var trin = MarketBreadth.ArmsIndex(observations);
        var difference = MarketBreadth.AdvanceDeclineDifference(observations);

        observations.Should().HaveCount(lastRowPerDate.Count);
        observations[0].IsComplete.Should().BeFalse("the first date has no previous period to compare with");

        int compared = 0, comparedTrin = 0, zeroDecline = 0, zeroAdvance = 0;
        for (var i = 1; i < observations.Count; i++)
        {
            var o = observations[i];
            var leanRow = lastRowPerDate[o.Date];
            o.IsComplete.Should().BeTrue();
            difference[i].Difference.Should().BeApproximately(double.Parse(leanRow["A/D Difference"], CultureInfo.InvariantCulture), 1e-9);

            if (o.Declining == 0)
            {
                // LEAN substitutes the advancer count (and advancing volume) for an undefined ratio.
                zeroDecline++;
                ratio[i].Ratio.Should().BeNull();
                volumeRatio[i].Ratio.Should().BeNull();
                trin[i].Trin.Should().BeNull();
                double.Parse(leanRow["A/D Ratio"], CultureInfo.InvariantCulture).Should().Be(o.Advancing);
                continue;
            }

            compared++;
            ratio[i].Ratio.Should().BeApproximately(double.Parse(leanRow["A/D Ratio"], CultureInfo.InvariantCulture), LeanDefaultTolerance, $"A/D ratio on {o.Date}");
            volumeRatio[i].Ratio.Should().BeApproximately(double.Parse(leanRow["A/D Volume Ratio"], CultureInfo.InvariantCulture), LeanDefaultTolerance, $"A/D volume ratio on {o.Date}");
            if (o.Advancing == 0)
            {
                // TRIN is 0 / 0 with no advancers; LEAN returns 0 for a zero volume ratio.
                zeroAdvance++;
                trin[i].Trin.Should().BeNull();
                double.Parse(leanRow["TRIN"].Trim(), CultureInfo.InvariantCulture).Should().Be(0d);
                continue;
            }

            trin[i].Trin.Should().BeApproximately(double.Parse(leanRow["TRIN"].Trim(), CultureInfo.InvariantCulture), LeanDefaultTolerance, $"TRIN on {o.Date}");
            comparedTrin++;
        }

        compared.Should().BeGreaterThan(150);
        comparedTrin.Should().BeGreaterThan(100);
        zeroAdvance.Should().BeGreaterThan(0, "the vector contains all-declining dates, where TRIN is 0 / 0");
        zeroDecline.Should().BeGreaterThan(0, "the vector contains all-advancing dates, which exercise the documented divergence");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static void AssertParity(
        IReadOnlyList<double?> actual,
        IReadOnlyList<double?> expected,
        int warmUp,
        double tolerance,
        int expectedCompared)
    {
        actual.Should().HaveCount(expected.Count);
        actual.Take(warmUp - 1).Should().OnlyContain(v => v == null, "the port is null until it is ready");
        actual[warmUp - 1].Should().NotBeNull("the port is ready on its declared warm-up bar");

        var compared = 0;
        for (var i = 0; i < expected.Count; i++)
        {
            if (expected[i] is not { } leanValue || i < warmUp - 1)
            {
                continue;
            }

            actual[i].Should().NotBeNull($"row {i} has an expected value after warm-up");
            actual[i]!.Value.Should().BeApproximately(leanValue, tolerance, $"row {i}");
            compared++;
        }

        compared.Should().Be(expectedCompared, "every expected row after warm-up is compared");
    }

    private static (PriceSeries Series, List<double?> Expected) Load(string file, string column)
    {
        var rows = ReadCsv(file);
        var bars = new List<PriceBar>(rows.Count);
        var expected = new List<double?>(rows.Count);
        foreach (var row in rows)
        {
            var date = row.TryGetValue("Date", out var d) ? d : row["date"];
            var close = Dec(Field(row, "Close"));
            bars.Add(new PriceBar(
                ParseDate(date),
                row.ContainsKey("Open") || row.ContainsKey("open") ? Dec(Field(row, "Open")) : close,
                row.ContainsKey("High") || row.ContainsKey("high") ? Dec(Field(row, "High")) : close,
                row.ContainsKey("Low") || row.ContainsKey("low") ? Dec(Field(row, "Low")) : close,
                close,
                row.ContainsKey("Volume") || row.ContainsKey("volume") ? (long)Dec(Field(row, "Volume")) : 0L));
            var raw = row[column].Trim();
            expected.Add(raw.Length == 0 ? null : double.Parse(raw, CultureInfo.InvariantCulture));
        }

        return (new PriceSeries("SPY", bars), expected);
    }

    private static string Field(IReadOnlyDictionary<string, string> row, string name) =>
        row.TryGetValue(name, out var value) ? value : row[name.ToLowerInvariant()];

    private static decimal Dec(string value) => decimal.Parse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static DateOnly ParseDate(string value)
    {
        var text = value.Trim();
        var space = text.IndexOf(' ');
        var datePart = space > 0 ? text[..space] : text;
        return DateOnly.ParseExact(datePart, ["M/d/yyyy", "MM/dd/yyyy", "yyyyMMdd"], CultureInfo.InvariantCulture);
    }

    private static List<Dictionary<string, string>> ReadCsv(string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Indicators", "LeanVectors", file);
        var lines = File.ReadAllLines(path);
        var header = lines[0].Split(',');
        return [.. lines.Skip(1)
            .Where(static l => l.Length > 0)
            .Select(l =>
            {
                var cells = l.Split(',');
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var c = 0; c < header.Length; c++)
                {
                    row[header[c]] = c < cells.Length ? cells[c] : string.Empty;
                }

                return row;
            })];
    }

    private static PriceSeries CloseSeries(IReadOnlyList<decimal> closes)
    {
        var start = new DateOnly(2026, 1, 2);
        return new PriceSeries("TEST", [.. closes.Select((c, i) => new PriceBar(start.AddDays(i), c, c, c, c, 0L))]);
    }
}
