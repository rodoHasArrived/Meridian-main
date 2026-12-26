using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;

// make <folder> <symbols> <dates>        writes 100 synthetic kept replays
// first|current <folder> [lists]         lists them once per list, all at the same time, and reports the cost
if (args is not ["make" or "first" or "current", var root, ..])
{
    Console.Error.WriteLine("Usage: make <folder> <symbols> <dates> | first|current <folder> [lists]");
    return 1;
}

var folder = Path.Combine(root, "risk", "holdings-replays", "whole-book");
if (args[0] == "make")
{
    Directory.CreateDirectory(folder);
    var random = new Random(7);
    for (var i = 0; i < 100; i++)
        Write(Study(i, int.Parse(args[2], CultureInfo.InvariantCulture), int.Parse(args[3], CultureInfo.InvariantCulture), random));
    var files = new DirectoryInfo(folder).GetFiles();
    Console.WriteLine($"{files.Length} files, largest {files.Max(static file => file.Length) / 1048576d:F2} MiB, {files.Sum(static file => file.Length) / 1048576d:F0} MiB in all");
    return 0;
}

var lists = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 1;
Func<Task<HoldingsReplayRecordListDto>> list = args[0] == "first" ? FirstVersionAsync : () => new HoldingsReplayRecordService(null!, root).ListAsync(null);
var (allocated, collections, peak, done) = (GC.GetTotalAllocatedBytes(true), GC.CollectionCount(2), 0L, false);
// Includes garbage not collected yet. DOTNET_GCHeapHardLimit shows what is really needed.
var sampler = new Thread(() =>
{
    while (!Volatile.Read(ref done))
    {
        peak = Math.Max(peak, GC.GetTotalMemory(false));
        Thread.Sleep(1);
    }
});
sampler.Start();
var timer = Stopwatch.StartNew();
try
{
    var answers = await Task.WhenAll(Enumerable.Range(0, lists).Select(_ => Task.Run(list)));
    timer.Stop();
    var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
    var digests = answers.Select(static answer => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(answer))[..12]).Distinct();
    Console.WriteLine($"{args[0]} lists={lists} rows={answers[0].Records.Count} answer={string.Join(',', digests)} ms={timer.ElapsedMilliseconds} allocatedMB={bytes / 1048576} peakHeapMB={peak / 1048576} gen2={GC.CollectionCount(2) - collections}");
    return 0;
}
catch (OutOfMemoryException)
{
    Console.WriteLine($"{args[0]} lists={lists} out of memory");
    return 2;
}
finally
{
    Volatile.Write(ref done, true);
    sampler.Join();
}

// What #4826 did: every envelope as text, parsed to check it and again to list it. Do not optimize it.
async Task<HoldingsReplayRecordListDto> FirstVersionAsync()
{
    static HoldingsReplayRecordContent? Parse(Envelope file) => JsonSerializer.Deserialize<HoldingsReplayRecordContent>(file.Content, JsonSerializerOptions.Web);
    var store = new WriteOnceJsonStore<Envelope>(folder, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<Envelope>)JsonSerializerOptions.Web.GetTypeInfo(typeof(Envelope)), "kept replay",
        static file => file.Format == HoldingsReplayRecordService.RecordFormat && file.ContentDigest == Sha256Digest.ComputeUtf8(file.Content) && Parse(file) is { FundAccountId: null });
    var (files, unreadable, total) = await store.ListAsync(HoldingsScenarioRecordService.MaximumListed);
    var studies = files.Select(static file => Parse(file)!).ToArray();
    return new([.. studies.Select(static study => study.Record).OrderByDescending(static record => record.KeptAt).Select(static record => new HoldingsReplayRecordSummaryDto(
        record.RecordId, record.Name, record.Note, record.KeptAt, record.KeptBy, record.Source, record.Result.Assumptions, record.Result.From, record.Result.To, record.Result.Currency,
        record.Result.Current?.EndChange, record.Result.Current?.WorstChange, record.Result.Holdings.Count(static holding => holding.Quantity != 0m && holding.Excluded is not null)))],
        unreadable, total - files.Count - unreadable);
}

void Write(HoldingsReplayRecordContent study)
{
    var content = JsonSerializer.Serialize(study, JsonSerializerOptions.Web);
    var file = new Envelope(HoldingsReplayRecordService.RecordFormat, Sha256Digest.ComputeUtf8(content), content);
    File.WriteAllBytes(Path.Combine(folder, $"{study.Record.RecordId}.json"), JsonSerializer.SerializeToUtf8Bytes(file, JsonSerializerOptions.Web));
}

static HoldingsReplayRecordContent Study(int index, int symbolCount, int dateCount, Random random)
{
    var at = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero).AddMinutes(index);
    DateOnly[] dates = [.. Enumerable.Range(0, dateCount).Select(static i => new DateOnly(2010, 1, 4).AddDays(i))];
    string[] symbols = [.. Enumerable.Range(0, symbolCount).Select(static i => $"SYM{i:D4}")];
    var closes = symbols.Select(symbol =>
    {
        var price = 50 + 100 * random.NextDouble();
        return new KeptCloses(symbol, "alpha", "FullyAdjusted", [.. dates.Select(_ => price *= 1 + (random.NextDouble() - 0.5) * 0.03)], null);
    }).ToArray();
    var request = new HoldingsPeriodReplayRequest(dates[0], dates[^1], StandIns: [], Trades: []);
    var measure = new HoldingsReplayMeasureDto(-4_000.12m, -0.04m, -8_000.55m, -0.08m, dates[2], 8_000m, dates[0], dates[2], null);
    var result = new HoldingsPeriodReplayDto(
        HoldingsPeriodReplayTokens.StatusReplayed, "Synthetic", "holdings-period-replay/1", at, "USD", 1_000_000m, request, dates[0], dates[^1], dateCount - 1, 0, 1m, measure, null, null,
        [.. dates.Select(date => new HoldingsReplayPointDto(date, Math.Round((decimal)random.NextDouble() * -9_000m, 8), null))],
        [.. symbols.Select(static symbol => new HoldingsReplayHoldingDto(
            symbol, 100m, 20_000m, "share", symbol, null, "alpha", "FullyAdjusted", ["alpha"], -0.2, -0.4, -4_000m, -8_000m, null, null, null, [], null, null))],
        null, [], [], [], new string('a', 64));
    var book = new HoldingsScenarioBaseline(at, "USD", 1_000_000m, 0m,
        [.. symbols.Select(static symbol => new HoldingsScenarioPosition(symbol, 100m, 1m, 20_000m))],
        symbols.ToDictionary(static symbol => symbol, static _ => (ScenarioMark?)null),
        symbols.ToDictionary(static symbol => symbol, static _ => (HoldingReference?)new HoldingReference("Equity", "USD")));
    var record = new HoldingsReplayRecordDto(index.ToString("x32", CultureInfo.InvariantCulture), $"Kept {index}", null, at, "ops", HoldingsScenarioRecordTokens.SourcePaper, result, "");
    return new(null, record, new HoldingsReplayBaseline(book, dates, closes));
}

internal sealed record Envelope(string Format, string ContentDigest, string Content);
