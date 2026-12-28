namespace Meridian.QuantScript.Api;

/// <summary>Portfolio optimisation target constraints for <see cref="PortfolioBuilder.EfficientFrontier"/>.</summary>
public sealed class EfficientFrontierConstraints
{
    /// <summary>Minimum mean daily simple return. Negative infinity omits the target.</summary>
    public double TargetReturn { get; init; }
    public double? MinWeight { get; init; } = 0.0;
    public double? MaxWeight { get; init; } = 1.0;
}

/// <summary>A legacy frontier request had no independently verified allocation. Inspect the retained report.</summary>
public sealed class PortfolioOptimizationException : InvalidOperationException
{
    internal PortfolioOptimizationException(PortfolioOptimizationReport report) : base(report.ToString()) => Report = report;

    public PortfolioOptimizationReport Report { get; }
}
