using System.Diagnostics;
using Meridian.Contracts.SecurityMaster;
using Meridian.Strategies.Services;

var service = new SecurityMasterAccountingEventService();
var date = new DateOnly(2026, 1, 31);
foreach (var (count, distinct, accounts) in new[]
{
    (1, 1, 1), (8, 8, 1), (100, 100, 1), (1000, 1000, 1), (1000, 1, 1), (1000, 1, 1000)
})
{
    var securities = Enumerable.Range(1, distinct).Select(i => new SecurityMasterAccountingSecurity(
        new Guid(i, 0, 0, new byte[8]), $"BOND{i}", "Bond", "USD",
        new SecurityFixedIncomeTerms(0.06m, "Fixed", "ACT/365", 2, new DateOnly(2025, 1, 1),
            NextCouponDate: date, MaturityDate: new DateOnly(2030, 1, 1), AccrualStartDate: date.AddDays(-30), CurrentFactor: 1m)
        { CouponRateUnit = RateUnit.Fraction },
        new SecurityAccountingRule("AvailableForSale", "GAAP"))).ToArray();
    var positions = Enumerable.Range(0, count).Select(i => securities[i % distinct])
        .Select((s, i) => new SecurityMasterAccountingPosition(s.Symbol, s.SecurityId, $"acct{i % accounts}", 100000m, 0.94m)).ToArray();
    decimal amount = 3000m * distinct * accounts / count;
    var rows = positions.Select(p => new SecurityActualCashActivity("bank", null, p.AccountId, p.SecurityId,
        p.Symbol, amount, 0m, amount, date, "Income")).ToArray();
    var request = new SecurityMasterAccountingEventRequest("perf", date.AddDays(-30), date.AddDays(1),
        securities, positions, ActualActivity: rows);
    var sample = service.Generate(request);
    if (sample.Issues.Count != 0 || sample.ExpectedEvents.Count != 2 * count)
        throw new InvalidOperationException($"Unexpected fixture: {sample.ExpectedEvents.Count}, {sample.Issues.FirstOrDefault()}");

    int iterations = Math.Max(1, 2000 / count);
    var times = new List<double>();
    var bytes = new List<long>();
    for (int round = -4; round < 11; round++)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
            service.Generate(request);
        double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds / iterations;
        long allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
        if (round >= 0)
        {
            times.Add(us);
            bytes.Add(allocated);
        }
    }
    Console.WriteLine($"{count}/{distinct}/{accounts} {times.Order().ElementAt(5):F2} us {bytes.Order().ElementAt(5)} B");
}
