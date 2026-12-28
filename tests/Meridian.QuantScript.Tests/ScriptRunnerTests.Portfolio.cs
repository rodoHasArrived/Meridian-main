namespace Meridian.QuantScript.Tests;

public sealed partial class ScriptRunnerTests
{
    [Fact]
    public async Task RunAsync_IsolatedWorker_HonorsFrontierLimitsAndExposesTheVerifiedReport()
    {
        const string script = """
            var prices = new[] { 100m, 102m, 99m, 103m };
            var bars = prices.Select((p, i) => new PriceBar(new DateOnly(2025, 1, 1).AddDays(i), p, p, p, p, 10)).ToArray();
            var inputs = new[] { "A", "B", "C" }.Select(name => new PriceSeries(name, bars)).ToArray();
            try
            {
                PortfolioBuilder.EfficientFrontier(new EfficientFrontierConstraints { MaxWeight = .30 }, inputs);
                Print("unexpected portfolio");
            }
            catch (PortfolioOptimizationException failure)
            {
                Print($"frontier {failure.Report.Status}, has weights {failure.Report.Portfolio != null}");
            }
            var verified = MinimumVariance(new MinimumVarianceConstraints { MaxWeight = .40 }, inputs);
            Print($"verified {verified.Status}, constraints {verified.Result.Optimization.Verification?.Passed}");
            """;

        var result = await BuildRunner(runTimeoutSeconds: 30).RunAsync(script, NoParams);

        result.Success.Should().BeTrue("{0}", Describe(result));
        result.ConsoleOutput.Should().Contain("frontier Infeasible, has weights False");
        result.ConsoleOutput.Should().Contain("verified Optimal, constraints True");
        result.ConsoleOutput.Should().NotContain("unexpected portfolio");
    }
}
