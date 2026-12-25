using FluentAssertions;
using Meridian.Application.Backfill;
using Serilog.Core;
using Xunit;

namespace Meridian.Tests.Application.Backfill;

public sealed class BackfillStorageCheckerTests : IDisposable
{
    private const long Gb = 1024L * 1024 * 1024;
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-storage-check-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    // The readiness threshold is 2 GB.
    [InlineData(2 * Gb, false)]
    [InlineData((2 * Gb) - 1, true)]
    public void WarnsOnlyBelowTheReadinessThreshold(long free, bool low)
    {
        var check = BackfillStorageChecker.Evaluate(free, [], Now);
        check.IsLow.Should().Be(low);
        check.EstimatedDaysUntilFull.Should().BeNull("there is no trend to measure");
    }

    [Fact]
    public void UnmeasuredSpace_IsNeitherLowNorFine()
    {
        var check = BackfillStorageChecker.Check(_root, Now, Logger.None, _ => null);
        check.FreeBytes.Should().BeNull();
        check.IsLow.Should().BeFalse();
        check.Message.Should().Contain("could not be measured");
        Directory.EnumerateFileSystemEntries(_root).Should().BeEmpty("nothing was measured, so nothing is recorded");
    }

    [Fact]
    public void Trend_ComesFromRecordedReadingsAndIsLabelledAnEstimate()
    {
        // 100 GB, then 80 GB five days later: 4 GB a day, so 80 / 4 = 20 days.
        BackfillStorageChecker.Check(_root, Now.AddDays(-5), Logger.None, _ => 100 * Gb).EstimatedDaysUntilFull.Should().BeNull();
        var check = BackfillStorageChecker.Check(_root, Now, Logger.None, _ => 80 * Gb);
        check.EstimatedDaysUntilFull.Should().BeApproximately(20, 0.0001);
        check.TrendSinceUtc.Should().Be(Now.AddDays(-5));
        check.Message.Should().Contain("Estimate: full in about 20 days").And.NotContain(_root);
    }

    [Theory]
    // Two days is too short to be a trend; growing space never fills.
    [InlineData(-2, 100, 80)]
    [InlineData(-5, 80, 100)]
    // Older than the window.
    [InlineData(-31, 100, 80)]
    public void NoFigureIsGivenWithoutAUsableTrend(int daysAgo, long then, long now)
    {
        BackfillStorageChecker.Check(_root, Now.AddDays(daysAgo), Logger.None, _ => then * Gb);
        BackfillStorageChecker.Check(_root, Now, Logger.None, _ => now * Gb).EstimatedDaysUntilFull.Should().BeNull();
    }

    [Fact]
    public void DamagedReadings_DoNotFailTheCheck()
    {
        Directory.CreateDirectory(Path.Combine(_root, "_status"));
        File.WriteAllText(Path.Combine(_root, "_status", "free-space-readings.json"), "not json");
        BackfillStorageChecker.Check(_root, Now, Logger.None, _ => 80 * Gb).FreeBytes.Should().Be(80 * Gb);
    }
}
