using Microsoft.Extensions.Logging.Abstractions;
using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Tests;

public sealed partial class BatchBacktestServiceTests
{
    [Fact]
    public async Task SlippageSweep_RetainsEffectiveRequestForSuccessAndFailureBeforeReportingCompletion()
    {
        var executed = new List<decimal>();
        var retained = new List<BatchBacktestRun>();
        var original = CreateBaseRequest() with { SlippageBasisPoints = 5m };
        var service = new BatchBacktestService(
            NullLogger<BatchBacktestService>.Instance,
            _ => null!,
            (_, actual, _, _) =>
            {
                executed.Add(actual.SlippageBasisPoints);
                if (actual.SlippageBasisPoints == 10m)
                    throw new InvalidOperationException("synthetic execution failure");
                return Task.FromResult(CreateResult(actual, 1m));
            });
        var summary = await service.RunBatchAsync(new BatchBacktestRequest
        {
            BaseRequest = original,
            ParameterGrid = [
                new() { [nameof(BacktestRequest.SlippageBasisPoints)] = 0m },
                new() { [nameof(BacktestRequest.SlippageBasisPoints)] = 10m }
            ],
            StrategyDescriptor = "synthetic slippage sweep", MaxConcurrency = 1,
            StrategyFactory = _ => new ParameterizedTestStrategy(1m),
            RetainRunAsync = run => { retained.Add(run); return Task.CompletedTask; }
        }, null!, CancellationToken.None);

        Assert.Equal(new[] { 0m, 10m }, executed);
        Assert.Equal(new[] { 0m, 10m }, retained.Select(r => r.EffectiveRequest!.SlippageBasisPoints));
        Assert.Equal(5m, original.SlippageBasisPoints);
        Assert.Equal(summary.Runs, retained);
        Assert.NotNull(retained[0].Result);
        Assert.Null(retained[1].Result);
        Assert.Equal("synthetic execution failure", retained[1].ErrorMessage);
    }

    [Fact]
    public async Task EvidenceWriteFailure_DoesNotReportASuccessfulBatch()
    {
        var service = new BatchBacktestService(
            NullLogger<BatchBacktestService>.Instance, _ => null!,
            (_, actual, _, _) => Task.FromResult(CreateResult(actual, 1m)));
        var request = new BatchBacktestRequest
        {
            BaseRequest = CreateBaseRequest(),
            ParameterGrid = [new() { [nameof(BacktestRequest.SlippageBasisPoints)] = 0m }],
            StrategyDescriptor = "synthetic", StrategyFactory = _ => new ParameterizedTestStrategy(1m),
            RetainRunAsync = _ => throw new IOException("synthetic evidence write failure")
        };
        await Assert.ThrowsAsync<IOException>(() => service.RunBatchAsync(request, null!, CancellationToken.None));
    }
}
