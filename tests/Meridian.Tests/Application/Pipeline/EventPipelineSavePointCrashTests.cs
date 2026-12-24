using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.ProcessTestHelper;
using Meridian.Storage.Archival;
using Xunit;
using Xunit.Abstractions;

namespace Meridian.Tests.Application.Pipeline;

/// <summary>
/// Kills a real process while a save-point window is open, then checks that recovery leaves every
/// durable event in the day files exactly once and in order.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EventPipelineSavePointCrashTests(ITestOutputHelper output) : IDisposable
{
    private static readonly TimeSpan NoSavePoint = TimeSpan.FromHours(1);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-save-point-crash-").FullName;

    [Fact]
    public async Task KilledBeforeTheSavePoint_RecoveryStoresEachDurableEventOnce()
    {
        await RunUntilKilledAsync(first: 1, count: 500, NoSavePoint, runFor: TimeSpan.Zero);
        var beforeRecovery = ReadStored();
        beforeRecovery.Should().NotBeEmpty("part of the window had reached the files");
        beforeRecovery.Count.Should().BeLessThan(500, "the rest was still in memory");

        (await RecoverAsync()).Should().Be(beforeRecovery.Count);

        ReadStored().Should().BeEquivalentTo(Enumerable.Range(1, 500).Select(i => (long)i));
        (await RecoverAsync()).Should().Be(0);
        ReadStored().Should().HaveCount(500, "a second start has nothing to replay");
    }

    [Fact]
    public async Task KilledRepeatedlyWhileIngesting_NothingIsLostOrStoredTwice()
    {
        // Raise to soak: MERIDIAN_CRASH_ROUNDS=100.
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("MERIDIAN_CRASH_ROUNDS"), out var configured) ? configured : 3;
        var random = new Random(42);
        long next = 1;
        long suppressed = 0;
        var roundsWithStoredEventsToSkip = 0;
        for (var round = 0; round < rounds; round++)
        {
            await RunUntilKilledAsync(next, count: 0, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(random.Next(0, 250)));
            var durable = await ReadWalSequencesAsync();
            var skipped = await RecoverAsync();
            suppressed += skipped;
            roundsWithStoredEventsToSkip += skipped > 0 ? 1 : 0;

            var stored = ReadStored();
            stored.Should().OnlyHaveUniqueItems($"round {round} must not store an event twice");
            durable.Except(stored).Should().BeEmpty($"round {round} must keep every event its log made durable");
            stored.Count.Should().BeGreaterThanOrEqualTo((int)next, $"round {round} must have interrupted a pipeline that was storing events");
            next = stored.Count + 1;
            stored.Order().Should().Equal(Enumerable.Range(1, stored.Count).Select(i => (long)i), "events are admitted in order, so what survives is a prefix");
        }

        output.WriteLine($"{rounds} kills, {next - 1} events stored, {suppressed} replayed events skipped across {roundsWithStoredEventsToSkip} kills");
    }

    /// <summary>Recovers and returns how many replayed events the files already held.</summary>
    private async Task<long> RecoverAsync()
    {
        await using var recovered = await SavePointPipeline.OpenAsync(_root, NoSavePoint);
        return recovered.Sink.ReplayEventsSuppressed;
    }

    // Also asserts per-file order, which replay depends on.
    private List<long> ReadStored()
    {
        var stored = new List<long>();
        var data = Path.Combine(_root, "data");
        if (!Directory.Exists(data))
            return stored;
        foreach (var file in Directory.GetFiles(data, "*.jsonl", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var complete = text[..(text.LastIndexOf('\n') + 1)];
            var sequences = complete.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("sequence").GetInt64()).ToList();
            sequences.Should().BeInAscendingOrder();
            stored.AddRange(sequences);
        }

        return stored;
    }

    // Read without opening the log, so recovery still starts from exactly what the crash left.
    private async Task<List<long>> ReadWalSequencesAsync()
    {
        var sequences = new List<long>();
        foreach (var segment in Directory.GetFiles(Path.Combine(_root, "wal"), "*.wal"))
        {
            var text = await File.ReadAllTextAsync(segment);
            foreach (var line in text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                var fields = line.Split('|', 5);
                if (fields[2] != "COMMIT")
                    sequences.Add(new WalRecord { Payload = fields[4] }.DeserializePayload<Meridian.Domain.Events.MarketEvent>()!.Sequence);
            }
        }

        return sequences.Distinct().ToList();
    }

    private async Task RunUntilKilledAsync(long first, long count, TimeSpan interval, TimeSpan runFor)
    {
        var ready = Path.Combine(_root, "ready");
        File.Delete(ready);
        var testAssembly = typeof(EventPipelineSavePointCrashTests).Assembly.GetName().Name;
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[]
        {
            "exec", "--depsfile", Path.Combine(AppContext.BaseDirectory, $"{testAssembly}.deps.json"),
            "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, $"{testAssembly}.runtimeconfig.json"),
            typeof(ProcessTestHelperMarker).Assembly.Location, "save-point-crash", _root, ready,
            first.ToString(CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture),
            ((long)interval.TotalMilliseconds).ToString(CultureInfo.InvariantCulture)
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
                await Task.Delay(10, timeout.Token);
            }

            await Task.Delay(runFor, timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
