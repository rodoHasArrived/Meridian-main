using System.Diagnostics;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Core.Pipeline;
using Meridian.ProcessTestHelper;
using Meridian.Storage.Archival;
using Meridian.Storage.Sinks;
using Xunit;

namespace Meridian.Tests.Application.Pipeline;

/// <summary>
/// Kills a real process at each persistence boundary while one of two sinks is unavailable, then
/// checks what both sinks hold once a new process has recovered.
/// </summary>
public sealed class CompositeSinkCrashRecoveryTests
{
    // Fits one pipeline batch or several; the assertions hold either way.
    private const int EventCount = 50;

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(CompositeCrashPoint.AfterSinkAppend)]
    [InlineData(CompositeCrashPoint.AfterSinkFlush)]
    [InlineData(CompositeCrashPoint.AfterWalCommit)]
    public async Task KilledDuringASinkOutage_RecoveryGivesBothSinksEveryDurableEvent(CompositeCrashPoint crashPoint)
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-composite-crash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await RunUntilKilledAsync(root, crashPoint);
            var walDirectory = Path.Combine(root, "wal");
            var durable = await ReadWalSequencesAsync(walDirectory);
            durable.Should().NotBeEmpty();

            await using (var ledger = new PersistentDedupLedger(Path.Combine(root, "dedup")))
            {
                await ledger.InitializeAsync();
                await using var pipeline = new EventPipeline(
                    new CompositeSink(
                        [new SequenceFileSink(Path.Combine(root, "healthy.txt")), new SequenceFileSink(Path.Combine(root, "flaky.txt"))],
                        backlogDirectory: Path.Combine(walDirectory, "undelivered")),
                    EventPipelinePolicy.DurableStreaming,
                    enablePeriodicFlush: false,
                    wal: new WriteAheadLog(walDirectory),
                    dedupLedger: ledger);
                await pipeline.RecoverAsync();
            }

            var healthy = await File.ReadAllLinesAsync(Path.Combine(root, "healthy.txt"));
            var flaky = await File.ReadAllLinesAsync(Path.Combine(root, "flaky.txt"));
            healthy.Distinct().Should().BeEquivalentTo(durable);
            flaky.Distinct().Should().BeEquivalentTo(durable);
            if (crashPoint == CompositeCrashPoint.AfterWalCommit)
            {
                durable.Should().HaveCount(EventCount);
                healthy.Should().OnlyHaveUniqueItems("a committed event is not replayed to the sink that stored it");
                flaky.Should().OnlyHaveUniqueItems();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Read without opening the log, so recovery still starts from exactly what the crash left.
    private static async Task<HashSet<string>> ReadWalSequencesAsync(string walDirectory)
    {
        var sequences = new HashSet<string>();
        foreach (var segment in Directory.GetFiles(walDirectory, "*.wal"))
        {
            foreach (var line in (await File.ReadAllLinesAsync(segment)).Skip(1))
            {
                var fields = line.Split('|', 5);
                if (fields[2] == "COMMIT")
                    continue;
                var record = new WalRecord { Payload = fields[4] };
                sequences.Add(record.DeserializePayload<Meridian.Domain.Events.MarketEvent>()!.Sequence.ToString());
            }
        }

        return sequences;
    }

    private static async Task RunUntilKilledAsync(string root, CompositeCrashPoint crashPoint)
    {
        var ready = Path.Combine(root, "ready");
        var testAssembly = typeof(CompositeSinkCrashRecoveryTests).Assembly.GetName().Name;
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "exec", "--depsfile", Path.Combine(AppContext.BaseDirectory, $"{testAssembly}.deps.json"),
            "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, $"{testAssembly}.runtimeconfig.json"),
            typeof(ProcessTestHelperMarker).Assembly.Location, "composite-pipeline-crash", root, ready, crashPoint.ToString(),
            EventCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
        })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Pipeline process did not start.");
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            while (!File.Exists(ready))
            {
                Assert.False(process.HasExited, process.HasExited ? await errors : "");
                await Task.Delay(20, timeout.Token);
            }
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
}
