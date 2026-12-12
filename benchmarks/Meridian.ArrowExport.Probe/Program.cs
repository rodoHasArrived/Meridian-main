using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meridian.Storage.Export;

if (args.Length != 1)
    throw new ArgumentException("Usage: dotnet run --project benchmarks/Meridian.ArrowExport.Probe -- <new-output-directory>");
var output = Path.GetFullPath(args[0]);
if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
    throw new IOException("Use a new output directory so retained probe evidence cannot be overwritten.");
Directory.CreateDirectory(output);
var source = Path.Combine(output, "source");
var artifacts = Path.Combine(output, "fixtures");
Directory.CreateDirectory(source);
var syntheticRows = new Dictionary<string, string[]>
{
    ["SYN-USD"] =
    [
        "{\"Symbol\":\"SYN-USD\",\"Amount\":9007199254740993.125,\"Quantity\":0.00000001,\"Sequence\":9007199254740993,\"Currency\":\"USD\",\"Synthetic\":true}",
        "{\"Symbol\":\"SYN-USD\",\"Amount\":null,\"Quantity\":0,\"Sequence\":null,\"Currency\":\"USD\",\"Synthetic\":true}"
    ],
    ["SYN-MAX"] = ["{\"Symbol\":\"SYN-MAX\",\"Amount\":79228162514264337593543950335,\"Quantity\":1,\"Sequence\":9223372036854775807,\"Currency\":\"EUR\",\"Synthetic\":true}"],
    ["SYN-TINY"] = ["{\"Symbol\":\"SYN-TINY\",\"Amount\":1e-28,\"Quantity\":1e-28,\"Sequence\":-9223372036854775808,\"Currency\":\"USD\",\"Synthetic\":true}"],
    ["SYN-INT"] = ["{\"Symbol\":\"SYN-INT\",\"Amount\":9223372036854775807,\"Quantity\":9223372036854775807,\"Sequence\":1,\"Currency\":\"JPY\",\"Synthetic\":true}"],
    ["SYN-EMPTY"] = []
};
foreach (var (symbol, rows) in syntheticRows)
    await File.WriteAllLinesAsync(Path.Combine(source, $"{symbol}.Trade.jsonl"), rows);

using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var request = Request(artifacts, syntheticRows.Keys.ToArray());
var fixtureResult = await new AnalysisExportService(source).ExportAsync(request, cancellation.Token);
if (!fixtureResult.Success || fixtureResult.TotalRecords != 5)
    throw new InvalidOperationException($"Synthetic IPC fixture export failed: {fixtureResult.Error}");

var measurements = new List<object>();
foreach (var count in new[] { 10_000, 100_000 })
{
    var caseRoot = Path.Combine(output, $"rows-{count}");
    var caseSource = Path.Combine(caseRoot, "source");
    var caseOutput = Path.Combine(caseRoot, "export");
    Directory.CreateDirectory(caseSource);
    await using (var writer = new StreamWriter(Path.Combine(caseSource, "SYN.Trade.jsonl")))
    {
        for (var i = 0; i < count; i++)
            await writer.WriteLineAsync("{\"Amount\":9007199254740993.125,\"Quantity\":0.00000001,\"Sequence\":"
                + i.ToString(CultureInfo.InvariantCulture) + ",\"Currency\":\"USD\",\"Synthetic\":true}");
    }
    var service = new AnalysisExportService(caseSource);
    var caseRequest = Request(caseOutput, ["SYN"]);
    caseRequest.CustomProfile = new ExportProfile
    {
        Id = "arrow-probe",
        Name = "Exact Arrow resource probe",
        Format = ExportFormat.Arrow,
        IncludeLoaderScript = false,
        IncludeDataDictionary = false
    };
    caseRequest.IncludeManifest = false;
    caseRequest.OverwriteExisting = true;
    var runs = new List<object>();
    for (var run = -1; run < 5; run++)
    {
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        var result = await service.ExportAsync(caseRequest, cancellation.Token);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        if (!result.Success || result.TotalRecords != count)
            throw new InvalidOperationException($"Resource probe failed: {result.Error}");
        if (run >= 0)
            runs.Add(new { elapsedMilliseconds = elapsed, allocatedBytes = bytes, outputBytes = result.TotalBytes });
    }
    measurements.Add(new { rows = count, warmups = 1, measuredRuns = runs });
}
var receipt = new
{
    schema = "meridian.arrow-export-probe.v1",
    synthetic = true,
    runtime = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    logicalProcessors = Environment.ProcessorCount,
    arrowAssembly = typeof(Apache.Arrow.RecordBatch).Assembly.GetName().Version?.ToString(),
    processPeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
    scope = "After-only warm local filesystem costs include source JSON parsing, exact admission, schema, IPC and staged replacement. No baseline speedup or production capacity claim.",
    fixtureRows = fixtureResult.TotalRecords,
    fixtureFiles = fixtureResult.Files.Select(file => new { name = Path.GetFileName(file.Path), file.RecordCount, file.ChecksumSha256 }),
    measurements
};
var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(Path.Combine(output, "measurements.json"), json, cancellation.Token);
Console.WriteLine(json);

static ExportRequest Request(string output, string[] symbols) => new()
{
    ProfileId = "arrow-feather",
    OutputDirectory = output,
    Symbols = symbols,
    EventTypes = ["Trade"],
    StartDate = new DateTime(2026, 1, 1),
    EndDate = new DateTime(2026, 1, 5),
    ValidateBeforeExport = false,
    IncludeManifest = true
};
