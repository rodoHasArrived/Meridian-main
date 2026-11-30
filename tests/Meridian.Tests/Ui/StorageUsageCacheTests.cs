using FluentAssertions;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// <c>/api/health/storage</c> is polled every five seconds by the WPF System Health page. It used
/// to walk the whole data root on every call; the cache scans once and reuses the result for
/// <see cref="StorageUsageCache.MaxAge"/> (performance-005).
/// </summary>
public sealed class StorageUsageCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-storage-usage-{Guid.NewGuid():N}");
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

    public StorageUsageCacheTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "SPY", "trades"));
        File.WriteAllBytes(Path.Combine(_root, "SPY", "trades", "2026-11-27.jsonl"), new byte[100]);
        File.WriteAllBytes(Path.Combine(_root, "SPY", "2026-11-27.wal"), new byte[50]);
    }

    [Fact]
    public async Task GetAsync_CountsNestedFilesAndBytes()
    {
        var cache = new StorageUsageCache(_clock);

        var usage = await cache.GetAsync(_root);

        usage.FileCount.Should().Be(2);
        usage.TotalBytes.Should().Be(150);
        usage.ScannedAt.Should().Be(_clock.GetUtcNow());
    }

    [Fact]
    public async Task GetAsync_ReusesTheScanUntilItExpires()
    {
        var cache = new StorageUsageCache(_clock);
        await cache.GetAsync(_root);
        File.WriteAllBytes(Path.Combine(_root, "SPY", "2026-11-28.wal"), new byte[25]);

        _clock.Advance(StorageUsageCache.MaxAge - TimeSpan.FromSeconds(1));
        var cached = await cache.GetAsync(_root);

        cached.FileCount.Should().Be(2, "a poll inside the window must not walk the data root again");
        cache.ScanCount.Should().Be(1);

        _clock.Advance(TimeSpan.FromSeconds(1));
        var refreshed = await cache.GetAsync(_root);

        refreshed.FileCount.Should().Be(3);
        refreshed.TotalBytes.Should().Be(175);
        cache.ScanCount.Should().Be(2);
    }

    [Fact]
    public async Task GetAsync_ConcurrentCallersShareOneScan()
    {
        var cache = new StorageUsageCache(_clock);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetAsync(_root)));

        results.Should().OnlyContain(r => r.FileCount == 2 && r.TotalBytes == 150);
        cache.ScanCount.Should().Be(1);
    }

    [Fact]
    public async Task GetAsync_KeepsTheLastSnapshotWhenTheRootDisappears()
    {
        var cache = new StorageUsageCache(_clock);
        await cache.GetAsync(_root);
        Directory.Delete(_root, recursive: true);

        _clock.Advance(StorageUsageCache.MaxAge);
        var usage = await cache.GetAsync(_root);

        usage.FileCount.Should().Be(2, "a failed refresh serves the last good scan instead of reporting an empty root");
        usage.TotalBytes.Should().Be(150);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
