using System.Diagnostics;
using System.IO.Compression;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Xunit;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Storage;

/// <summary>
/// Runs the script in the operator guide on files the real writers left, then lets the older version's
/// writers add to the same data root: every day must still be readable.
/// </summary>
public sealed class RollbackGuideScriptTests : IDisposable
{
    private static readonly DateTimeOffset Day = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"meridian-rollback-{Guid.NewGuid():N}");

    private string Root => Path.Combine(_base, "data");
    private string Aside => Path.Combine(_base, "aside");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Script_ConvertsLiveDaysAndOnDemandBars_AndLeavesFilesTheOlderVersionKeepsPlain(bool? compress)
    {
        if (!OperatingSystem.IsLinux())
            return; // The documented script is for Linux.

        var current = new StorageConfig().ToStorageOptions(Root, compress);
        var trades = Enumerable.Range(0, 3).Select(day => Trade(day + 1, Day.AddDays(day))).ToArray();
        var converted = new List<string>();
        foreach (var trade in trades)
            converted.Add(await StoreAsync(current, trade));
        var onDemand = new[] { DataGranularity.Daily, DataGranularity.Weekly, DataGranularity.Minute1 };
        foreach (var granularity in onDemand)
            converted.Add(await StoreAsync(OnDemand(current, granularity), Bar(100)));
        var scheduled = new JsonlBackfillBarWriter(Root);
        var keptPlain = new List<string>();
        foreach (var granularity in new[] { DataGranularity.Daily, DataGranularity.Minute1 })
            keptPlain.Add(await scheduled.WriteAsync(granularity, [Payload(200)], "TEST"));
        keptPlain.Add(await ImportCsvAsync("QQQ"));

        // The older version already started an archive for one day; an interrupted run had finished another.
        await StoreAsync(Older(current), Trade(4, trades[1].Timestamp.AddMinutes(5)));
        File.Exists(converted[1] + ".gz").Should().BeTrue("the older version writes its archive beside the plain file");
        await ArchiveAsync(converted[2]);

        await RunScriptAsync();
        await RunScriptAsync();

        foreach (var path in converted)
        {
            File.Exists(path).Should().BeFalse($"an older version would start {Path.GetFileName(path)}.gz beside it");
            File.Exists(path + ".gz").Should().BeTrue();
            File.Exists(Aside + path).Should().BeTrue("the original is kept");
        }

        foreach (var path in keptPlain)
        {
            File.Exists(path).Should().BeTrue($"every version appends to {Path.GetFileName(path)} as a plain file");
            File.Exists(path + ".gz").Should().BeFalse();
        }

        // The older version now writes to every one of these days again.
        await StoreAsync(Older(current), Trade(5, trades[0].Timestamp.AddMinutes(5)));
        foreach (var granularity in onDemand)
            await StoreAsync(Older(OnDemand(current, granularity)), Bar(101));
        await scheduled.WriteAsync(DataGranularity.Daily, [Payload(201)], "TEST");

        foreach (var path in converted.Concat(keptPlain))
            await ReadStrictlyAsync(path);
        var live = new List<long>();
        await foreach (var evt in new JsonlReplayer(Root).ReadEventsAsync())
        {
            if (evt.Type == MarketEventType.Trade)
                live.Add(evt.Sequence);
        }

        live.Order().Should().Equal(1, 2, 3, 4, 5);
    }

    /// <summary>The older version compressed from the first event under the default profile, whatever "Compress" said.</summary>
    private static StorageOptions Older(StorageOptions options) =>
        options with { Compress = true, CompressWhenClosed = false, CompressionCodec = CompressionCodec.Gzip };

    private static StorageOptions OnDemand(StorageOptions options, DataGranularity granularity) =>
        BackfillCoordinator.CreateStorageOptionsForRequest(options, new BackfillRequest("stooq", ["SPY"],
            DateOnly.FromDateTime(Day.UtcDateTime), DateOnly.FromDateTime(Day.UtcDateTime), granularity));

    // Built as BackfillCoordinator builds it: no batching and no checkpoint.
    private static async Task<string> StoreAsync(StorageOptions options, MarketEvent evt)
    {
        var policy = new JsonlStoragePolicy(options);
        await using var sink = new JsonlStorageSink(options, policy);
        await sink.AppendAsync(evt);
        await sink.FlushAsync();
        return Path.GetFullPath(policy.GetPath(evt));
    }

    private async Task<string> ImportCsvAsync(string symbol)
    {
        var csv = Path.Combine(_base, "bars.csv");
        await File.WriteAllTextAsync(csv, "date,open,high,low,close,volume\n2026-11-02,100,110,90,105,1000\n");
        return (await CsvHistoricalBarImporter.ImportAsync(csv, Root, symbol)).Path;
    }

    private static async Task ReadStrictlyAsync(string path)
    {
        await using var capture = await JsonlCapture.OpenAsync(path, CancellationToken.None);
        using var reader = new StreamReader(capture.Content);
        (await reader.ReadToEndAsync()).Should().EndWith("\n");
    }

    private static async Task ArchiveAsync(string path)
    {
        await using var source = File.OpenRead(path);
        await using var archive = new GZipStream(File.Create(path + ".gz"), CompressionMode.Compress);
        await source.CopyToAsync(archive);
    }

    private async Task RunScriptAsync()
    {
        var guide = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "docs", "operators", "failover-and-recovery.md"));
        var section = guide[guide.IndexOf("### Return to a version that gzips live market data", StringComparison.Ordinal)..];
        var start = section.IndexOf("```bash\n", StringComparison.Ordinal) + "```bash\n".Length;
        var script = Path.Combine(_base, "rollback.sh");
        await File.WriteAllTextAsync(script, section[start..section.IndexOf("\n```", start, StringComparison.Ordinal)] + "\n");

        var info = new ProcessStartInfo("bash", [script]) { RedirectStandardError = true };
        info.Environment["DATA_ROOT"] = Root;
        info.Environment["ASIDE"] = Aside;
        using var process = Process.Start(info)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, errors);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The test output is not inside the repository.");
    }

    private static MarketEvent Bar(long sequence)
    {
        var bar = Payload(sequence);
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, "TEST", sequence);
    }

    private static HistoricalBar Payload(long sequence) =>
        new("SPY", DateOnly.FromDateTime(Day.UtcDateTime), 100m, 110m, 90m, 105m, 1_000, "TEST", sequence);

    private static MarketEvent Trade(long sequence, DateTimeOffset at) => MarketEvent.Trade(at, "SPY",
        new Trade(at, "SPY", 500m, 10, AggressorSide.Buy, sequence, "S", "XNAS"), source: "TEST", seq: sequence);

    public void Dispose()
    {
        if (Directory.Exists(_base))
            Directory.Delete(_base, recursive: true);
    }
}
