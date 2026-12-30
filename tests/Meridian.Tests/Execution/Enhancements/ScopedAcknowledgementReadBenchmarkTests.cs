using System.Diagnostics;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Meridian.Tests.Execution.Enhancements;

public sealed class ScopedAcknowledgementReadBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SyntheticBoundedReadBenchmark()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var account = Guid.NewGuid();
        var context = new TradeFillLedgerPostingContext("benchmark/v2", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            ExpectedPeriodVersion: 1, AccountingProtocolVersion: 2);
        var view = new TradeFillAcknowledgementView();
        var options = new TradeFillPostingStoreOptions(root, context);
        var keys = new List<Guid>();
        var writes = new List<double>();
        try
        {
            await using (var writer = new WalTradeFillPostingStore(options, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view })
            {
                for (var i = 0; i < 100; i++)
                {
                    var fill = Guid.NewGuid();
                    var order = $"order-{i}";
                    var evt = new TradeExecutedEvent(fill, order, "ABC", OrderSide.Buy, 30m, 11m, 1.5m,
                        0m, 0m, DateTimeOffset.UtcNow, account.ToString("D"), StrategyId: "strategy", RunId: "run")
                    {
                        AccountingRunId = "run",
                        Origin = new("local-paper:benchmark", order, Guid.NewGuid(), account, "run", "strategy", null,
                            Sha256Digest.ComputeUtf8(order), 1.5m, 0m)
                    };
                    var started = Stopwatch.GetTimestamp();
                    await writer.AcceptAsync(evt);
                    await writer.MarkPostedWithEvidenceAsync(fill, [new(Guid.NewGuid(), "trade", $"trade-{i}")]);
                    writes.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    keys.Add(fill);
                }
            }
            var cold = Stopwatch.GetTimestamp();
            await using var reopened = new WalTradeFillPostingStore(options, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view };
            (await reopened.LoadPendingAsync()).Should().BeEmpty();
            output.WriteLine($"Cold reopen: {Stopwatch.GetElapsedTime(cold).TotalMilliseconds:F3} ms");
            keys.AddRange(Enumerable.Range(0, 400).Select(_ => Guid.NewGuid()));
            async Task Read()
            {
                var evidence = await view.ReadAsync(account, context.LedgerBookId, keys);
                evidence!.Acknowledged.Should().HaveCount(100);
                evidence.Pending.Should().BeEmpty();
            }

            foreach (var concurrency in new[] { 1, 8, 32 })
            {
                for (var warmup = 0; warmup < 5; warmup++)
                    await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Read()));
                var samples = new List<double>();
                var allocatedBefore = GC.GetTotalAllocatedBytes(true);
                for (var i = 0; i < 30; i++)
                {
                    var started = Stopwatch.GetTimestamp();
                    await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Read()));
                    samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                output.WriteLine($"Readers {concurrency}, 500 keys (100 receipts): p50={Percentile(samples, .50):F3}ms p95={Percentile(samples, .95):F3}ms p99={Percentile(samples, .99):F3}ms; process allocated bytes total={GC.GetTotalAllocatedBytes(true) - allocatedBefore}");
            }
            output.WriteLine($"Acceptance+ack: p95={Percentile(writes, .95):F3}ms; receipt files: {Directory.EnumerateFiles(options.ScopeDirectory, "ack-*.json").Count()}; bytes: {Directory.EnumerateFiles(options.ScopeDirectory, "ack-*.json").Sum(path => new FileInfo(path).Length)}");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static double Percentile(List<double> values, double percentile)
        => values.Order().ElementAt((int)Math.Ceiling(percentile * values.Count) - 1);
}
