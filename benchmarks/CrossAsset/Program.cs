using System.Diagnostics;
using Meridian.Tests.SyntheticFinance.Treasury;
using Meridian.Contracts.AssetOperations;
using Meridian.Storage.FixedIncome;
using System.Text.Json;

async Task Measure(string name, int count, Func<Task> action)
{
    var runs = new List<double>();
    long alloc = 0;
    var gc = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
    for (int i = 0; i <= 20; i++)
    {
        long before = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        await action();
        sw.Stop();
        if (i > 0)
            alloc += GC.GetTotalAllocatedBytes(true) - before;
        runs.Add(sw.Elapsed.TotalMilliseconds);
    }
    var warm = runs.Skip(1).Order().ToArray();
    var median = (warm[9] + warm[10]) / 2;
    Console.WriteLine(JsonSerializer.Serialize(new { name, count, first = runs[0], median, p95 = warm[18], total = warm.Sum(), perSecond = count * 1000d / median, allocated = alloc / 20, peak = Process.GetCurrentProcess().PeakWorkingSet64, gc = gc.Select((v, i) => GC.CollectionCount(i) - v), errors = 0 }));
}
foreach (int size in new[] { 25, 100 })
{
    string root = Directory.CreateTempSubdirectory().FullName;
    var store = new BondWorkspaceSnapshotStore(root);
    var old = new BaselineStore(root);
    var scopes = new[] { new AccountCashForecastScopeDto("t", "c", "a", "book", "USD"), new AccountCashForecastScopeDto("t", "c", "b", "book", "EUR") };
    foreach (var scope in scopes)
        for (int j = 0; j < size; j++)
            await store.RetainAsync(scope, "run", j.ToString(), new Item(scope.AccountId, j, new string('x', 2048)));
    foreach (int readers in new[] { 1, 4, 8 })
        foreach (bool candidate in new[] { false, true })
            await Measure($"IT5-{size}-{readers}-{candidate}", size * readers, () => Task.WhenAll(Enumerable.Range(0, readers).Select(async i =>
            {
                var scope = scopes[i % 2];
                var rows = candidate ? await store.ListProjectedAsync<Item, (string, int)>(scope, "run", x => (x.Owner, x.Id)) :
                    (await old.ListAsync<Item>(scope, "run")).Select(r => (r.Id, Value: (r.Value.Owner, r.Value.Id))).ToArray();
                if (rows.Count != size || rows.Any(r => r.Value.Item1 != scope.AccountId || r.Id != r.Value.Item2.ToString()) || rows.Distinct().Count() != size)
                    throw new Exception();
                var reopen = await new BondWorkspaceSnapshotStore(root).ReadAsync<Item>(scope, "run", "0");
                if (reopen?.Owner != scope.AccountId)
                    throw new Exception();
            })));
    Directory.Delete(root, true);
}
var reference = CrossAssetSearch.Run(false);
Console.Error.WriteLine(reference);
foreach (bool incremental in new[] { false, true })
    await Measure($"IT3-{incremental}", 10000, () =>
    {
        if (CrossAssetSearch.Run(incremental, incremental) != reference)
            throw new Exception("Search disagreement");
        return Task.CompletedTask;
    });
await Measure("IT1-ladder", 24000, () =>
{
    for (int w = 0; w < 1000; w++)
        for (int r = 0; r < 3; r++)
            for (int n = 0; n < 4; n++)
                foreach (bool stress in new[] { false, true })
                {
                    var result = CrossAssetDecision.Evaluate(n, r, stress, w);
                    if (result.FinalCash != (stress ? new[] { 38, 34, 33, 32 } : new[] { 38, 38, 41, 44 })[n] - (r == 2 ? 5 : 0) || result.DayOne != new[] { 15, 85, 55, 25 }[n] - (r == 2 ? 5 : 0))
                        throw new Exception(result.ToString());
                }
    return Task.CompletedTask;
});
foreach (var (name, count, months) in new[] { ("IT2", 2000, 120), ("N", 5000, 360), ("M", 10000, 120) })
{
    if (!Runoff.Project(100, months, false, false, true).SequenceEqual(Runoff.Project(100, months, true, false, false)))
        throw new InvalidOperationException("Independent prepayment disagreement");
    var original = Runoff.Project(count, months, false, false, false);
    var amended = Runoff.Project(count, months, false, true, false);
    if (amended.Sum() - original.Sum() != 15000)
        throw new InvalidOperationException("Correction missing");
    await Measure(name + "-principal", count * months * 3, () =>
    {
        if (!amended.SequenceEqual(Runoff.Project(count, months, true, true, false)))
            throw new InvalidOperationException("Unstable ordering");
        return Task.CompletedTask;
    });
}
record Item(string Owner, int Id, string Data);
