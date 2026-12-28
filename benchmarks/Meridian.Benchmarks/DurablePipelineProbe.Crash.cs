using System.Diagnostics;
using System.Text.Json;
using Meridian.Application.Pipeline;
using Meridian.Core.Config;
using Meridian.Core.Pipeline;
using Meridian.Core.Serialization;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Columnar;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Parquet;

namespace Meridian.Benchmarks;

public static partial class DurablePipelineProbe
{
    private const int CrashRows = 1_000;

    // A child only signals after the final WAL flush. Killing a producer before admission
    // would incorrectly count events still in the in-memory queue as lost durable rows.
    private static async Task<int> CrashChildAsync(string root, int phase)
    {
        var options = new StorageConfig().ToStorageOptions(root, compress: false);
        var wal = Path.Combine(root, "_wal");
        var json = new JsonlStorageSink(options, new JsonlStoragePolicy(options), JsonlBatchOptions.Default,
            null, null, Path.Combine(wal, "sink-checkpoint.json"));
        var sink = new CompositeSink([json, new ParquetStorageSink(options)], backlogDirectory: Path.Combine(root, "_backlog"));
        await using var ledger = new PersistentDedupLedger(Path.Combine(root, "_dedup"));
        await ledger.InitializeAsync();
        await using var pipeline = new EventPipeline(sink, EventPipelinePolicy.DurableStreaming,
            wal: new WriteAheadLog(wal), dedupLedger: ledger, checkpointInterval: TimeSpan.FromHours(1));
        await pipeline.RecoverAsync();
        if (phase < 0)
            return 0;

        var events = CreateWorkload(CrashRows, 5);
        for (var i = 0; i < events.Length; i++)
        {
            await pipeline.PublishAsync(events[i]);
            if (i == 249)
                await pipeline.FlushAsync();
        }
        while (pipeline.ConsumedCount < CrashRows)
            await Task.Delay(1);

        if (phase == 1)
            await json.FlushAsync();
        if (phase == 2)
            await sink.FlushAsync();
        Console.WriteLine("KILL");
        if (phase == 3)
            await pipeline.FlushAsync();
        await Task.Delay(Timeout.Infinite);
        return 1;
    }

    private static async Task<int> CrashCheckAsync(string directory)
    {
        var expected = Enumerable.Range(1, CrashRows).Select(i => (long)i).ToArray();
        for (var run = 0; run < 20; run++)
        {
            var root = Path.Combine(directory, run.ToString());
            var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(DurablePipelineProbe).Assembly.Location);
            foreach (var arg in new[] { "--durable-pipeline", "--crash-child", root, "--phase", (run % 4).ToString() })
                start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                while (await child.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (line == "KILL")
                        break;
                }
                if (child.HasExited)
                    throw new InvalidOperationException($"Crash child exited early on run {run}.");
                if (run % 4 == 3)
                    await Task.Delay(run / 4 + 1);
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill();
                await child.WaitForExitAsync();
            }

            await CrashChildAsync(root, -1);
            var json = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                .Where(file => !file.Contains("_dedup", StringComparison.Ordinal))
                .SelectMany(File.ReadLines)
                .Select(line => JsonSerializer.Deserialize(line, MarketDataJsonContext.Default.MarketEvent)!.Sequence);
            var parquet = new List<long>();
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetExtension(path) is ".parquet" or ".parquet-part"))
            {
                await using var stream = File.OpenRead(path);
                await using var reader = await ParquetReader.CreateAsync(stream);
                var field = reader.Schema.GetDataFields().Single(f => f.Name == "SequenceNumber");
                for (var i = 0; i < reader.RowGroupCount; i++)
                {
                    using var group = reader.OpenRowGroupReader(i);
                    parquet.AddRange((long[])(await group.ReadColumnAsync(field)).Data);
                }
            }
            if (!json.Order().SequenceEqual(expected) || !parquet.Order().SequenceEqual(expected))
                throw new InvalidDataException($"Row mismatch on kill {run + 1}: JSONL {json.Count()}, Parquet {parquet.Count}");
            Console.WriteLine($"Kill {run + 1}/20: both sinks contain exactly {CrashRows} distinct rows.");
        }
        return 0;
    }
}
