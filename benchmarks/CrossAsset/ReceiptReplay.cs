using System.Diagnostics;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Ui.Shared.Services;

// Synthetic captures are setup only. Timed paths must never refresh the source.
int cancellations = 0;
var root = Directory.CreateTempSubdirectory();
try
{
    var store = new FileBookReceiptRunStore(root.FullName);
    var source = new SyntheticCoupons();
    var queue = new BookReceiptQueueService(source, store);
    var date = new DateOnly(2026, 11, 20);
    var scopes = new[] { new BookReceiptScopeDto("tenant", "A", Guid.NewGuid()),
        new BookReceiptScopeDto("tenant", "B", Guid.NewGuid()) };
    var runs = new List<BookReceiptRunDto>();
    foreach (var scope in scopes)
    {
        source.Due = 30m;
        runs.Add(await queue.RunAsync(new(scope, date)));
        source.Due = 35m;
        runs.Add(await queue.RunAsync(new(scope, date)));
    }
    source.Sealed = true;
    await Measure("AC-P2-list-baseline", async () =>
    {
        foreach (var run in runs)
            Verify(run, (await store.ReadAsync(run.Scope)).Single(x => x.RunId == run.RunId));
    });
    await Measure("AC-P2-direct", async () =>
    {
        foreach (var run in runs)
            Verify(run, await queue.GetRunAsync(run.Scope, run.RunId));
    });
    await Measure("AC-P3-four-readers", async () =>
    {
        var completed = 0;
        var cancelled = 0;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async reader =>
        {
            for (var i = 1; i <= 25; i++)
            {
                var run = runs[(reader + i) % runs.Count];
                using var cancellation = new CancellationTokenSource();
                var pending = queue.GetRunAsync(run.Scope, run.RunId, cancellation.Token);
                if (i % 5 == 0)
                    cancellation.Cancel();
                try
                {
                    var loaded = await pending;
                    Verify(run, loaded);
                    Interlocked.Increment(ref completed);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    Interlocked.Increment(ref cancelled);
                }
            }
        }));
        if (completed + cancelled != 100 || completed < 80)
            throw new InvalidDataException("Unexpected completion count.");
        cancellations += cancelled;
    });
    if (Directory.GetFiles(root.FullName, "*.json", SearchOption.AllDirectories).Length != 4)
        throw new InvalidDataException("Unexpected observation write.");
}
finally
{
    root.Delete(true);
}

static void Verify(BookReceiptRunDto expected, BookReceiptRunDto? actual)
{
    var due = expected.Sequence == 1 ? 30m : 35m;
    if (actual is null || actual.Scope != expected.Scope || actual.RunId != expected.RunId ||
        actual.InputHash != expected.InputHash || actual.Sequence != expected.Sequence ||
        actual.Items.Count != 100 || actual.Items.Select(i => i.ObligationKey).Distinct().Count() != 100 ||
        actual.Items.Any(i => i.ExpectedAmount != due || i.ReceivedAmount != 18m ||
            i.RemainingAmount != due - 18m || i.PostedAmount != 0m || !i.EvidenceComplete))
        throw new InvalidDataException("Scope, revision, split or cash changed.");
}

async Task Measure(string name, Func<Task> action)
{
    var samples = new List<double>();
    long allocated = 0;
    var gc = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
    cancellations = 0;
    for (var i = 0; i <= 20; i++)
    {
        var before = GC.GetTotalAllocatedBytes(true);
        var timer = Stopwatch.StartNew();
        await action();
        timer.Stop();
        if (i > 0)
            allocated += GC.GetTotalAllocatedBytes(true) - before;
        samples.Add(timer.Elapsed.TotalMilliseconds);
    }
    var warm = samples.Skip(1).Order().ToArray();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        name,
        first = samples[0],
        median = (warm[9] + warm[10]) / 2,
        p95 = warm[18],
        total = warm.Sum(),
        meanAllocated = allocated / 20,
        peak = Process.GetCurrentProcess().PeakWorkingSet64,
        cancellationsIncludingFirst = cancellations,
        gc = gc.Select((v, i) => GC.CollectionCount(i) - v)
    }));
}

sealed class SyntheticCoupons : IBookReceiptSource
{
    public bool Sealed { get; set; }
    public decimal Due { get; set; }
    private readonly Guid _security = Guid.NewGuid();
    private readonly Guid _position = Guid.NewGuid();

    public Task<BookReceiptSourceSnapshotDto> LoadAsync(BookReceiptQueryDto query, CancellationToken ct = default)
    {
        if (Sealed)
            throw new InvalidOperationException("Unexpected source load.");
        var at = new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero);
        var date = query.AsOfDate;
        var evidence = new RetainedEvidenceIdentityDto("holding", "evidence://holdings/accepted", new string('a', 64),
            "custodian", "position", "Accepted", "reviewer", at, date.AddDays(-1), 1, at, "ingestion",
            "InstrumentPosition", _position.ToString("D"));
        var obligations = Enumerable.Range(0, 100).Select(i => new BookReceiptExpectationDto(
            $"coupon-{i}", _position, _security, "Synthetic", "Coupon", date, "USD", 1000m, Due,
            Guid.NewGuid(), new string('b', 64), Guid.NewGuid(), Guid.NewGuid(), [evidence.EvidenceUri], [evidence])).ToArray();
        var payments = obligations.Chunk(2).Select((pair, i) => new BookReceiptDto($"bank-{i}", _security, date,
            "USD", 36m, "bank", $"statement-{i}", pair.Select(x => new BookReceiptAllocationDto(x.ObligationKey, 18m)).ToArray(),
            null, [$"evidence://bank/{i}"])).ToArray();
        return Task.FromResult(new BookReceiptSourceSnapshotDto(obligations, payments, [],
            [new("Holdings", true), new("Projections", true), new("Receipts", true), new("Postings", true)]));
    }
}
