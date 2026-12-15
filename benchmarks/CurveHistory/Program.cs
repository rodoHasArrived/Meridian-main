using System.Diagnostics;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Npgsql;

var options = new SecurityMasterOptions
{
    ConnectionString = Environment.GetEnvironmentVariable("CURVE_BENCH_DB")
        ?? throw new InvalidOperationException("Set CURVE_BENCH_DB to a disposable PostgreSQL database."),
    Schema = "curve_bench_" + Guid.NewGuid().ToString("N")
};
await new SecurityMasterMigrationRunner(options).EnsureMigratedAsync();
var store = new PostgresSecurityCurveStore(options);
var fixtures = new Dictionary<int, Guid>();
var date = new DateOnly(2026, 1, 1);
foreach (var size in new[] { 30, 365, 3650 })
{
    var curve = await store.DefineAsync(new($"BENCH-{size}", SecurityCurveKind.Discount, "USD",
        null, null, "ACT/360", SecurityCurveInterpolation.Linear, "synthetic", null, "bench"));
    fixtures.Add(size, curve.CurveId);
    for (int version = 1; version <= 200; version++)
    {
        var asOf = date.AddDays((version - 1) / 2);
        var points = Enumerable.Range(1, size).Select(i => new SecurityCurvePointDto(
            asOf.AddDays(i), 1m - i / 10000m - version * 0.00000000000000000001m)).ToArray();
        var request = new PublishSecurityCurveVersionRequest(curve.CurveId, asOf, points, "synthetic", null, "bench");
        var saved = await store.PublishVersionAsync(request);
        if (saved.Version != version || !saved.Points.SequenceEqual(points) ||
            saved.ContentSha256 != SecurityCurveRules.ContentSha256(asOf, points))
            throw new InvalidOperationException("Publication round trip failed");
        if (version == 200 && (await store.PublishVersionAsync(request)).CurveVersionId != saved.CurveVersionId)
            throw new InvalidOperationException("Duplicate publication");
    }
    Console.WriteLine($"Published {size}");
}

var schema = options.Schema;
await using var db = new NpgsqlConnection(options.ConnectionString);
await db.OpenAsync();
await new NpgsqlCommand($"analyze {schema}.security_curve_versions; analyze {schema}.security_curves", db).ExecuteNonQueryAsync();
var from = $"""
    from {schema}.security_curve_versions v join {schema}.security_curves c on c.curve_id = v.curve_id
    where v.curve_id = @id
    """;
var columns = "v.curve_version_id, v.curve_id, c.curve_key, v.version, v.as_of, v.recorded_at, v.sourced_at, v.source, v.published_by";
var full = $"select {columns}, v.points::text, v.content_sha256 {from}";
var summary = $"select curve_version_id, curve_id, version, as_of, recorded_at, point_count, content_sha256 from {schema}.security_curve_versions where curve_id = @id";

foreach (var (size, id) in fixtures)
{
    var reads = new Dictionary<string, string>
    {
        ["definition"] = $"select curve_id, curve_key, kind, currency, index_name, tenor, day_count, interpolation, source, description, created_by, created_at, rate_policy from {schema}.security_curves where curve_id = @id",
        ["full"] = full + " order by v.version",
        ["summary"] = summary + " order by version",
        ["left"] = full + " and v.version = 199",
        ["right"] = full + " and v.version = 200"
    };
    foreach (var (label, sql) in reads)
    {
        for (var trial = 0; trial <= 5; trial++)
        {
            await using var explain = new NpgsqlCommand("explain (analyze, buffers, serialize text) " + sql, db);
            explain.Parameters.AddWithValue("id", id);
            await using var plan = await explain.ExecuteReaderAsync();
            while (await plan.ReadAsync())
            {
                var line = plan.GetString(0);
                if (trial == 1 || line.StartsWith("Execution Time", StringComparison.Ordinal))
                    Console.WriteLine($"{size} {label} {trial} {line.Replace(schema, "fixture")}");
            }
        }
    }

    // Hold the read in PostgreSQL, even for the smallest projection.
    foreach (var phase in new[] { "full", "summary", "detail" })
    {
        await using var tx = await db.BeginTransactionAsync();
        await new NpgsqlCommand($"lock table {schema}.security_curve_versions in access exclusive mode", db, tx).ExecuteNonQueryAsync();
        using var cancel = new CancellationTokenSource();
        Task pending = phase switch
        {
            "full" => store.ListVersionsAsync(id, cancel.Token),
            "summary" => store.ListVersionSummariesAsync(id, ct: cancel.Token),
            _ => store.GetVersionAsync(id, 199, cancel.Token)
        };
        var timer = Stopwatch.StartNew();
        await using var waiting = new NpgsqlCommand("select exists(select from pg_locks where relation = @table::regclass and not granted)", db, tx);
        waiting.Parameters.AddWithValue("table", $"{schema}.security_curve_versions");
        while (!(bool)(await waiting.ExecuteScalarAsync())!)
        {
            if (timer.ElapsedMilliseconds > 5000)
                throw new TimeoutException(phase);
            await Task.Delay(1);
        }
        timer.Restart();
        cancel.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("Cancellation ignored");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.WriteLine($"{size} {phase} cancel {timer.Elapsed.TotalMilliseconds:F3}");
        }
        await tx.RollbackAsync();
    }
}

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
var app = builder.Build();
var json = Meridian.Ui.Shared.Endpoints.FixedIncomeHttpJson.Options(new(System.Text.Json.JsonSerializerDefaults.Web));
var token = Guid.NewGuid().ToString("N");
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Headers["X-Bench-Session"] != token)
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next();
});
app.MapGet("/", () => Results.Content("<body><script type=module src=/bench.js></script>", "text/html"));
app.MapGet("/bench.js", () => Results.File(Path.GetFullPath("obj/bench.js"), "text/javascript"));
app.MapGet("/allocated", () => GC.GetTotalAllocatedBytes(true));
const string route = "/api/security-master/curves";
app.MapGet(route, async (CancellationToken ct) => Results.Json(await store.ListDefinitionsAsync(ct: ct), json));
app.MapGet(route + "/{id:guid}/versions", async (Guid id, bool? summaries, DateTimeOffset? knownAt, CancellationToken ct) =>
{
    if (!fixtures.ContainsValue(id) || await store.GetDefinitionAsync(id, ct) is null)
        return Results.NotFound();
    if (summaries == true)
        return Results.Json(await store.ListVersionSummariesAsync(id, knownAt: knownAt, ct: ct), json);
    var rows = await store.ListVersionsAsync(id, ct);
    return Results.Json(knownAt.HasValue ? rows.Where(v => v.RecordedAt <= knownAt.Value).ToList() : rows, json);
});
app.MapGet(route + "/{id:guid}/versions/{version:long}", async (Guid id, long version, CancellationToken ct) =>
    fixtures.ContainsValue(id) && await store.GetVersionAsync(id, version, ct) is { } row
        ? Results.Json(row, json) : Results.NotFound());
app.Urls.Add("http://127.0.0.1:5319");
await app.StartAsync();
Console.WriteLine($"SESSION {token}");
await app.WaitForShutdownAsync();
