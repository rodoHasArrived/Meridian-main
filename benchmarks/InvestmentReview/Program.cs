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
var lots = Enumerable.Range(0, 10000).Select(i => new Bullet("AC", "FV", 1000, 0, 100, .05m, 50, 1000,
    12, 12, i % 100 == 0 ? 1 : 0, 0, 25, 250, 0, 0, false, 740, 750, 740)).ToArray();
var loans = Enumerable.Range(0, 2000).Select(i => new Mortgage(i.ToString(), true, day, 120000, .06m,
    0, 360, rng.Next(60, 361), [], 0, 0, 0, null, null, 10, .75m, null, day, 1.25m, null, 0, 0, null)).ToArray();
var notices = Enumerable.Range(0, 100).Select(i => new Notice(i.ToString(), day, day.AddDays(i),
    "investment", true, 1, i == 0)).ToArray();
var interests = Enumerable.Range(0, 5000).Select(i => new Interest(i.ToString(), "fund", 2020, "A",
    "agreement", "tranche", 1000, 0, notices, [], day, 500, null, true)).ToArray();
var pools = Enumerable.Range(0, 50000).Select(i => new Inventory("owner", "a", "location", i.ToString(),
    10000, 0, null, "gross", [new("a", "bank", "pledge", 0, 2000, i == 0 ? 1 : 0, null, ["sale"], false),
    new("b", "options", "cover", 1500, 3000, 0, null, ["sale"], false)], 100, true, [], known)).ToArray();
var unavailable = Enumerable.Range(0, 2000).Union(Enumerable.Range(1500, 3000)).Count();

static decimal Get(Review r, string name) => decimal.Parse(r.Lines.Single(x => x.Label == name).Value);
void Project(int family, int i)
{
    var r = new Review();
    switch (family)
    {
        case 0:
            series[i].Project(r, day);
            Review.Require(Get(r, "Issuer outstanding at current size") == 300000);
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
            Review.Require(Get(r, "Uncalled") == 901);
            break;
        case 4:
            pools[i].Project(r, day, known, default);
            Review.Require(Get(r, "sale free") == 10000 - unavailable);
            break;
    }
}

void Measure(string label, Action run)
{
    var times = new List<double>();
    var bytes = new List<long>();
    var collections = GC.CollectionCount(0);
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
    Console.WriteLine($"{label} {cold:F2} {(times[9] + times[10]) / 2:F2} {times[18]:F2} {bytes[10]} {GC.CollectionCount(0) - collections} {Process.GetCurrentProcess().PeakWorkingSet64}");
}

int[] counts = [1000, 10000, 2000, 5000, 50000];
for (int f = 0; f < counts.Length; f++)
    Measure("EFGHK"[f].ToString(), () =>
    {
        for (int i = 0; i < counts[f]; i++)
            Project(f, i);
    });
Measure("Mixed", () =>
{
    foreach (var count in new[] { 25, 100 })
    {
        for (int i = 0; i < count; i++)
            Project(i % 5, i);
        for (int i = 0; i < 5; i++)
            Project(i, 0);
    }
});
