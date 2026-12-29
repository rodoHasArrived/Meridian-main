using System.Text.Json;
using System.Diagnostics;
using System.Globalization;
using Meridian.Ui.Shared.Services.InvestmentReview;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var day = new DateOnly(2024, 1, 1);
var known = new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.Zero);
var rng = new Random(413);
var periods = Enumerable.Range(1, 80).Select(i =>
{
    var end = day.AddMonths(3 * i - 240);
    return new DividendPeriod(i.ToString(), end, end, end, 10000, true, 0, 0, null, null, 0, null);
}).ToArray();
var series = Enumerable.Range(0, 1000).Select(i => new Preferred(25, 1, 10000, .06m, true,
    day.AddYears(-20), null, null, null, 0, 0, 0, periods, null, "none", 0, 0, 0, 0)).ToArray();
// Sparse, backdated declaration revisions transfer the first period to declared, without cash.
var corrected = periods.ToArray();
corrected[0] = periods[0] with { DeclaredPerShare = .375m };
for (int i = 0; i < series.Length; i += 100)
    series[i] = series[i] with { History = corrected };
var lots = Enumerable.Range(0, 10000).Select(i => new Bullet("AC", "FV", 1000, 0, 100, .05m, 50, 1000,
    12, 12, i % 100 == 0 ? 1 : 0, 0, 25, 250, 0, 0, false, 740, 750, 740)).ToArray();
var loans = Enumerable.Range(0, 2000).Select(i => new Mortgage(i.ToString(), true, day, 120000, .06m,
    0, 360, rng.Next(60, 361), [], 0, 0, 0, null, null, 10, .75m, null, day, 1.25m, null, 0, 0, null)).ToArray();
var notices = Enumerable.Range(0, 100).Select(i => new Notice(i.ToString(), day, day.AddDays(i),
    "investment", true, 1, i == 0)).ToArray();
var interests = Enumerable.Range(0, 5000).Select(i => new Interest(i.ToString(), "fund", 2020, "A",
    "agreement", "tranche", 1000, 0, notices, [], day, 500, null, true)).ToArray();
var previous = notices.Select(n => n with { Cancelled = false }).ToArray();
for (int i = 1; i < interests.Length; i++)
    interests[i] = interests[i] with { Notices = previous };
var pools = Enumerable.Range(0, 50000).Select(i => new Inventory("owner", "a", "location", i.ToString(),
    10000, 0, null, "gross", [new("a", "bank", "pledge", 0, 2000, i == 0 ? 1 : 0, null, ["sale"], false),
    new("b", "options", "cover", 2500, 3000, 0, null, ["sale"], false)], 100, true, ["allowed", "allowed", "allowed", "allowed", "allowed", "allowed"], known.AddDays(1))).ToArray();
var unavailable = Enumerable.Range(0, 2000).Union(Enumerable.Range(2500, 3000)).Count();

var beforeRelease = pools[0] with { Claims = [pools[0].Claims[0] with { Released = 0 }, pools[0].Claims[1]] };
var ledger = Enumerable.Repeat(3750m, 80).Sum();
static decimal Get(Review r, string name) => decimal.Parse(r.Lines.Single(x => x.Label == name).Value);
void Project(int family, int i)
{
    var r = new Review();
    switch (family)
    {
        case 0:
            series[i].Project(r, day);
            Review.Require(Get(r, "Issuer outstanding at current size") == ledger);
            Review.Require(Get(r, "Issuer accumulation at current size") == ledger - (i % 100 == 0 ? 3750 : 0));
            break;
        case 1:
            lots[i].Project(r);
            Review.Require(Get(r, "Closing cost") - Get(r, "Disposed basis") == (i % 100 == 0 ? 999 : 1000)
                && Get(r, "Cost unexplained") == (i % 100 == 0 ? .75m : 0));
            break;
        case 2:
            loans[i].Project(r, day, default);
            Review.Require(Get(r, "Regular principal total") + Get(r, "Contract balloon") == 120000);
            break;
        case 3:
            interests[i].Project(r, day);
            Review.Require(Get(r, "Uncalled") == (i == 0 ? 901 : 900));
            break;
        case 4:
            pools[i].Project(r, day, known, default);
            Review.Require(Get(r, "sale free") == 10000 - unavailable + (i == 0 ? 1 : 0));
            break;
    }
}

void Measure(string label, Action run)
{
    var times = new List<double>();
    var bytes = new List<long>();
    var collections = GC.CollectionCount(0);
    var retained = GC.GetTotalMemory(true);
    var cold = 0d;
    for (int i = 0; i <= 20; i++)
    {
        var start = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        run();
        watch.Stop();
        if (i == 0)
            cold = watch.Elapsed.TotalMilliseconds;
        else
        {
            times.Add(watch.Elapsed.TotalMilliseconds);
            bytes.Add(GC.GetAllocatedBytesForCurrentThread() - start);
        }
    }
    times.Sort();
    bytes.Sort();
    Console.WriteLine($"{label} {cold:F2} {(times[9] + times[10]) / 2:F2} {times[18]:F2} {bytes[10]} {GC.CollectionCount(0) - collections} {Process.GetCurrentProcess().PeakWorkingSet64} {GC.GetTotalMemory(true) - retained}");
}

#if POSTGRES
PostgresBench.Run(args, day, known, series, lots, loans, interests, pools, Measure);
#else
int[] counts = [1000, 10000, 2000, 5000, 50000];
for (int f = 0; f < counts.Length; f++)
    Measure("EFGHK"[f].ToString(), () =>
    {
        for (int i = 0; i < counts[f]; i++)
            Project(f, i);
    });

Measure("E-drill", () => Project(0, 0));
Measure("E-ledger", () =>
{
    foreach (var item in series)
    {
        decimal outstanding = 0;
        foreach (var period in item.History)
            outstanding += 3750 - period.PaidPerShare * 10000;
        Review.Require(outstanding == ledger);
    }
});

// The immutable pre-correction result is shared only by unchanged inputs at the same index.
// Checkpoint construction is outside timed reads. Full recalculation remains the parity oracle.
void Replay<T>(string label, T[] before, T[] after, Func<T, decimal> evaluate) where T : class
{
    var checkpoint = before.Select(evaluate).ToArray();
    var expected = after.Select(evaluate).ToArray();
    var changes = before.Zip(after).Count(pair => !ReferenceEquals(pair.First, pair.Second));
    Console.WriteLine($"{label} invalidated={changes}/{after.Length}");
    foreach (bool incremental in new[] { false, true })
        Measure(label + (incremental ? "-checkpoint" : "-full"), () =>
        {
            for (int i = 0; i < after.Length; i++)
            {
                var value = incremental && ReferenceEquals(before[i], after[i]) ? checkpoint[i] : evaluate(after[i]);
                Review.Require(value == expected[i]);
            }
        });
}

Replay("F", lots.Select(x => x.BasisReduction == 0 ? x : x with { BasisReduction = 0 }).ToArray(), lots, lot =>
{
    var report = new Review();
    lot.Project(report);
    return Get(report, "Cost unexplained");
});
Replay("H", interests.Select((x, i) => i == 0 ? x with { Notices = previous } : x).ToArray(), interests, item =>
{
    var report = new Review();
    item.Project(report, day);
    return Get(report, "Uncalled");
});
var balloons = loans.Select(x =>
{
    var report = new Review();
    x.Project(report, day, default);
    return Get(report, "Contract balloon");
}).ToArray();
Measure("G-stream", () =>
{
    for (int i = 0; i < loans.Length; i++)
    {
        decimal total = 0, balloon = 0;
        foreach (var row in loans[i].Schedule(default))
        {
            total += row.Principal;
            balloon += row.Balloon;
        }
        Review.Require(total + balloon == 120000 && balloon == balloons[i]);
    }
});
Measure("K-release", () =>
{
    var report = new Review();
    beforeRelease.Project(report, day, known, default);
    Review.Require(Get(report, "sale free") == 5000);
    Project(4, 0);
});
var upcoming = interests.SelectMany(x => x.Notices.Where(n => !n.Cancelled)
    .Select(n => (x.Investor, n.Due, n.Id))).OrderBy(x => x.Due).ThenBy(x => x.Investor, StringComparer.Ordinal)
    .ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
foreach (var size in new[] { 25, 100 })
{
    Measure($"H-page-{size}", () =>
    {
        var page = upcoming.AsSpan(size, size).ToArray();
        Review.Require(page.Length == size && page.All(x => x.Due == day));
    });
    var snapshots = Enumerable.Range(0, 5).Select(i =>
    {
        object input = (i % 5) switch { 0 => series[i], 1 => lots[i], 2 => loans[i], 3 => interests[i], _ => pools[i] };
        return new ReviewSnapshot(new ReviewScope("t", "c", "e", "a", "revision", i.ToString(), "USD",
            "EFGHK"[i % 5].ToString()), day, known, "retained", 1, null, "example", JsonSerializer.SerializeToElement(input));
    }).ToArray();
    var correctedLot = snapshots[1] with
    {
        Revision = 2,
        Replaces = 1,
        Known = known.AddHours(1),
        Facts = JsonSerializer.SerializeToElement(lots[1] with { RemainingCleanMark = 743 })
    };
    var expected = snapshots.Select(x => Review.Calculate(x, default).Lines).ToArray();
    var second = snapshots[0] with { Scope = snapshots[0].Scope with { Account = "b" } };
    var source = new LocalRead(snapshots.Append(second).ToDictionary(x => x.Scope), correctedLot);
    var reader = new ReviewReader(source.Items.Keys.Select(x => new ReviewGrant("actor", x, x.Population)), source);
    // One complete authorized review per family. Pages are slices of the same responses,
    // as in the browser, so increasing visible lines never issues one request per line.
    var isolated = expected.Take(5).SelectMany((lines, i) => lines.Take(i == 0 ? size - 20 : 5)).ToArray();
    var isolatedCorrection = Review.Calculate(correctedLot, default).Lines;
    Measure($"Mixed-{size}", () =>
    {
        source.Calls = 0;
        var page = new List<ReviewLine>(size);
        for (int i = 0; i < 5; i++)
        {
            var answer = reader.ReadAsync("actor", snapshots[i].Scope, day, known, default).GetAwaiter().GetResult();
            Review.Require(answer!.Lines.SequenceEqual(expected[i]));
            page.AddRange(answer.Lines.Take(i == 0 ? size - 20 : 5));
        }
        Review.Require(page.Count == size && page.SequenceEqual(isolated));
        for (int i = 0; i < 5; i++)
        {
            var drill = reader.ReadAsync("actor", snapshots[i].Scope, day, known, default).GetAwaiter().GetResult();
            Review.Require(drill!.Lines.SequenceEqual(expected[i]));
        }
        var switched = reader.ReadAsync("actor", second.Scope, day, known, default).GetAwaiter().GetResult();
        Review.Require(switched!.Snapshot.Scope.Account == "b" && switched.Lines.SequenceEqual(expected[0]));
        var replay = reader.ReadAsync("actor", correctedLot.Scope, day, correctedLot.Known, default).GetAwaiter().GetResult();
        Review.Require(replay!.Lines.Single(x => x.Label == "Policy overlay").Value == "-7");
        Review.Require(replay.Lines.SequenceEqual(isolatedCorrection) && source.Calls == 24);
    });
    Measure($"Cancel-{size}", () =>
    {
        using var stop = new CancellationTokenSource();
        source.Delay = true;
        var slow = reader.ReadAsync("actor", snapshots[0].Scope, day, known, stop.Token);
        stop.Cancel();
        try
        {
            slow.GetAwaiter().GetResult();
            throw new InvalidOperationException("Cancellation ignored");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            source.Delay = false;
        }
    });
}

internal sealed class LocalRead(Dictionary<ReviewScope, ReviewSnapshot> items, ReviewSnapshot fix) : IReviewSource
{
    public Dictionary<ReviewScope, ReviewSnapshot> Items => items;
    public int Calls { get; set; }
    public bool Delay { get; set; }

    public async Task<ReviewResult> ReadAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
    {
        Calls++;
        if (Delay)
            await Task.Delay(Timeout.Infinite, ct);
        var selected = fix.Scope == grant.Scope && fix.Known <= cutoff ? fix : items[grant.Scope];
        return new(selected, cutoff, Review.Calculate(selected, ct, cutoff).Lines);
    }
}
#endif
