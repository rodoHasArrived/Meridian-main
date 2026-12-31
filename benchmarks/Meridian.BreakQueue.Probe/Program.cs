using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging.Abstractions;

// Publishes synthetic statement breaks into an empty file queue the way statement intake does, then
// publishes the same breaks again (a retry), then assigns one case.
//   single <breaks>   one create call per break
//   batch <breaks>    one call for all of them
// Set MERIDIAN_BREAK_QUEUE_PROBE_CONNECTION_STRING to measure the PostgreSQL store on a disposable database.
if (args is not ["single" or "batch", var countText, ..] || !int.TryParse(countText, CultureInfo.InvariantCulture, out var count))
{
    Console.Error.WriteLine("Usage: single|batch <breaks> [cases already retained]");
    return 1;
}

var batch = args[0] == "batch";
var retained = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 0;
var scope = new ReconciliationBreakQueueScope("tenant-synthetic", "company-synthetic");
var start = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
var folder = Directory.CreateTempSubdirectory("meridian-break-queue-probe-").FullName;
var connection = Environment.GetEnvironmentVariable("MERIDIAN_BREAK_QUEUE_PROBE_CONNECTION_STRING");
var schema = "probe_" + Guid.NewGuid().ToString("N")[..12];
try
{
    // The first run warms the JIT on a separate queue; only the second is reported.
    await RunAsync(Path.Combine(folder, "warm"), schema + "_w", 20, 0, report: false);
    await RunAsync(Path.Combine(folder, "measured"), schema, count, retained, report: true);
    return 0;
}
finally
{
    Directory.Delete(folder, recursive: true);
}

async Task RunAsync(string path, string queueSchema, int breaks, int already, bool report)
{
    var queue = Open(path, queueSchema);
    var earlier = Enumerable.Range(1_000_000, already).Select(Item).ToArray();
    if (already > 0)
        await PublishBatchAsync(queue, earlier);
    var items = Enumerable.Range(0, breaks).Select(Item).ToArray();
    await MeasureAsync("publish", () => PublishAsync(queue, items));
    var first = await DigestAsync(Open(path, queueSchema));
    await MeasureAsync("retry", () => PublishAsync(queue, items));
    var version = (await queue.GetByIdAsync(scope, items[0].BreakId))!.Version;
    await MeasureAsync("assign one", async () =>
    {
        var result = await queue.ApplyCaseworkCommandAsync(scope, new ReconciliationCaseworkCommand(
            items[0].BreakId, ReconciliationCaseworkAction.Assign, "alice", "probe-assign", "probe-assign", "probe", version,
            Reason: "Owner", Assignee: "bob"));
        if (result.Status != ReconciliationBreakQueueTransitionStatus.Success)
            throw new InvalidOperationException(result.Error);
    });
    if (report)
        Console.WriteLine($"{args[0]} breaks={breaks} earlier={already} cases/audit after publish={first}");

    async Task MeasureAsync(string name, Func<Task> work)
    {
        GC.Collect();
        var process = Process.GetCurrentProcess();
        var (allocated, cpu) = (GC.GetTotalAllocatedBytes(true), process.TotalProcessorTime);
        var timer = Stopwatch.StartNew();
        await work();
        timer.Stop();
        process.Refresh();
        if (report)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{args[0]} breaks={breaks} earlier={already} {name}: ms={timer.Elapsed.TotalMilliseconds:F1} cpuMs={(process.TotalProcessorTime - cpu).TotalMilliseconds:F0} allocatedMB={(GC.GetTotalAllocatedBytes(true) - allocated) / 1048576d:F1} peakRssMB={process.PeakWorkingSet64 / 1048576}"));
    }
}

IReconciliationBreakQueueRepository Open(string path, string queueSchema)
    => string.IsNullOrWhiteSpace(connection)
        ? new FileReconciliationBreakQueueRepository(path, NullLogger<FileReconciliationBreakQueueRepository>.Instance)
        : new PostgresReconciliationBreakQueueRepository(
            new ReconciliationBreakQueueStoreOptions { ConnectionString = connection, Schema = queueSchema },
            NullLogger<PostgresReconciliationBreakQueueRepository>.Instance);

async Task PublishAsync(IReconciliationBreakQueueRepository queue, ReconciliationBreakQueueItem[] items)
{
    if (batch)
    {
        await PublishBatchAsync(queue, items);
        return;
    }
    foreach (var item in items)
        await queue.CreateIfMissingAsync(scope, item);
}

[MethodImpl(MethodImplOptions.NoInlining)]
Task PublishBatchAsync(IReconciliationBreakQueueRepository queue, ReconciliationBreakQueueItem[] items)
    => queue.CreateOrMigrateManyAsync(scope, [.. items.Select(static item => new ReconciliationBreakQueueAdmission(item))]);

// Everything a reader can see except random event ids and the time the queue recorded the case.
async Task<string> DigestAsync(IReconciliationBreakQueueRepository queue)
{
    var cases = (await queue.GetAllAsync(scope)).OrderBy(static item => item.BreakId, StringComparer.Ordinal)
        .Select(static item => item with { RecordedAt = null, LastUpdatedAt = default, SlaState = default }).ToArray();
    var audit = new List<object>();
    foreach (var item in cases)
        audit.AddRange((await queue.GetAuditHistoryAsync(scope, item.BreakId)).Select(static entry => new
        {
            entry.BreakId,
            entry.EventType,
            entry.Sequence,
            entry.OccurredAt,
            entry.NewStatus,
            entry.NewLifecycleState,
            entry.Source,
            entry.Reason,
            entry.TenantId,
            entry.CompanyId,
            entry.CommandId
        }));
    return $"{cases.Length} {Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(cases) + JsonSerializer.Serialize(audit))[..16]}";
}

ReconciliationBreakQueueItem Item(int index) => new(
    $"statement:run-2026-06:{index:D7}", "run-2026-06", "Custodian statement", ReconciliationBreakCategory.CashMismatch,
    ReconciliationBreakQueueStatus.Open, 0.01m * (index % 997 + 1), $"Statement cash line {index} has no matching ledger entry.",
    null, start, start.AddSeconds(index % 3600), SourceType: "statement", SourceSystem: "statement-import",
    SourceReference: $"statement-line:{index}", SourceImportId: "run-2026-06", SourceBreakId: $"line-{index}",
    SourceFingerprint: Sha256Digest.ComputeUtf8(index.ToString(CultureInfo.InvariantCulture)),
    FundAccountId: "33333333-3333-3333-3333-333333333333", ExternalAccountId: "synthetic-account",
    LedgerBookId: Guid.Parse("44444444-4444-4444-4444-444444444444"), AccountingPeriodId: "55555555-5555-5555-5555-555555555555",
    AsOfDate: new DateOnly(2026, 6, 30), EvidenceLinks: ["statement-run:run-2026-06"], EvidenceCount: 1,
    BlockedOutputs: ["PeriodClose", "FinalReport"],
    Measures: [new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, 0m, 0.01m * (index % 997 + 1),
        0.01m * (index % 997 + 1), 0m, "USD")])
{
    TenantId = scope.TenantId,
    CompanyId = scope.CompanyId,
    FundProfileId = "synthetic-fund"
};
