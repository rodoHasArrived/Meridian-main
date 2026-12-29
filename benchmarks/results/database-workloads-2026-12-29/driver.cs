using System.Diagnostics;
using System.Text.Json;
using Meridian.Benchmarks;
using Npgsql;

if (!args.Contains("--db"))
    return await WorkflowProbe.RunAsync(args);
var cs = Environment.GetEnvironmentVariable("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING")!;
await using var admin = new NpgsqlConnection(cs);
await admin.OpenAsync();
async Task<object?> Sql(string sql)
{
    await using var cmd = new NpgsqlCommand(sql, admin);
    return await cmd.ExecuteScalarAsync();
}
await Sql("create extension if not exists pg_stat_statements");
async Task Measure(string kind, int population, int pass, string name, Func<Task> action)
{
    await Sql("select pg_stat_statements_reset()");
    var alloc = GC.GetTotalAllocatedBytes(true);
    var start = Stopwatch.GetTimestamp();
    await action();
    var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    var allocated = GC.GetTotalAllocatedBytes(true) - alloc;
    var calls = Convert.ToInt64(await Sql("select coalesce(sum(calls),0) from pg_stat_statements where query not ilike '%pg_stat_statements%' and dbid=(select oid from pg_database where datname=current_database())"));
    Console.WriteLine(JsonSerializer.Serialize(new { kind, population, pass, name, elapsedMs, allocated, calls }));
}
async Task SampleLock(string kind, int population, string name, Func<Task> action)
{
    await using var monitor = new NpgsqlConnection(cs);
    await monitor.OpenAsync();
    long first = 0, last = 0;
    int held = 0, waiting = 0, samples = 0;
    var start = Stopwatch.GetTimestamp();
    var task = action();
    while (!task.IsCompleted)
    {
        await using var command = new NpgsqlCommand("select count(*) filter (where granted), count(*) filter (where not granted) from pg_locks where locktype='advisory' and database=(select oid from pg_database where datname=current_database())", monitor);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        if (reader.GetInt64(0) > 0)
        { if (first == 0) first = Stopwatch.GetTimestamp(); last = Stopwatch.GetTimestamp(); held++; }
        if (reader.GetInt64(1) > 0)
            waiting++;
        samples++;
        await Task.Delay(1);
    }
    await task;
    Console.WriteLine(JsonSerializer.Serialize(new { kind, population, name, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, observedHoldLowerBoundMs = first == 0 ? 0 : Stopwatch.GetElapsedTime(first, last).TotalMilliseconds, held, waiting, samples }));
}
foreach (var n in new[] { 1000, 5000 })
{
    var b = new SecurityMasterReadBenchmarks { Securities = n };
    await b.Setup();
    try
    {
        var workloads = new (string Name, Func<Task> Action)[] {
            ("load-all",async()=>{_ = await b.LoadAll();}),
            ("full-conflicts",async()=>{_ = await b.RefreshOpenConflicts();}),
            ("stored-conflict",async()=>{_ = await b.ReadStoredConflict();}),
            ("recheck-1",b.RecheckOneProjection),("recheck-10",b.RecheckTenProjections),("recheck-100",b.RecheckHundredProjections),
            ("details-individual-100",async()=>{_ = await b.IndividualScopedDetails();}),
            ("details-batch-100",async()=>{_ = await b.BatchedScopedDetails();})
        };
        foreach (var w in workloads)
            await w.Action();
        for (var pass = 0; pass < 3; pass++)
            foreach (var w in workloads.Skip(pass).Concat(workloads.Take(pass)))
                await Measure("security-master", n, pass, w.Name, w.Action);
        foreach (var w in workloads.Where(w => w.Name == "full-conflicts" || w.Name.StartsWith("recheck-")))
            await SampleLock("security-master-lock", n, w.Name, w.Action);
    }
    finally { await b.Cleanup(); }
}
foreach (var n in new[] { 1000, 10000 })
{
    var b = new LedgerPostingAuditBenchmarks { Journals = n };
    await b.Setup();
    try
    {
        for (var pass = 0; pass < 3; pass++)
        {
            await Measure("ledger", n, pass, "full-batch-10", b.FullVerificationBatch);
            await Measure("ledger", n, pass, "newest-batch-10", b.NewestLinkVerificationBatch);
        }
    }
    finally { await b.Cleanup(); }
}
return 0;
