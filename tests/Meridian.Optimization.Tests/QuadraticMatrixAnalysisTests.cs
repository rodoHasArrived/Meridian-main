using MathNet.Numerics.Providers.LinearAlgebra;
using Meridian.Optimization;
using System.Reflection;
using System.Runtime.Loader;

namespace Meridian.Optimization.Tests;

/// <summary>Hand-derived spectra and reproducible Gram matrices verify the acquired numerical component.</summary>
public sealed class QuadraticMatrixAnalysisTests
{
    [Theory]
    [InlineData(1e-300)]
    [InlineData(1e-100)]
    [InlineData(1e-12)]
    [InlineData(1)]
    [InlineData(1e12)]
    [InlineData(1e300)]
    public void Analyze_RepresentableRescaling_PreservesSpectrumAndOriginalCoefficients(double scale)
    {
        // Eigenvalues of [[2s,s],[s,2s]] are s,3s. Dividing by max entry 2s gives 0.5,1.5.
        var matrix = new double[,] { { 2 * scale, scale }, { scale, 2 * scale } };
        var before = (double[,])matrix.Clone();

        var result = QuadraticMatrixAnalyzer.Analyze(matrix);

        result.Passed.Should().BeTrue(string.Join("; ", result.Issues));
        result.MinimumNormalizedEigenvalue.Should().BeApproximately(0.5, 1e-14);
        result.MaximumNormalizedEigenvalue.Should().BeApproximately(1.5, 1e-14);
        result.MaximumEigenpairResidual.Should().BeLessThan(1e-14);
        result.MaximumOrthogonalityError.Should().BeLessThan(1e-14);
        matrix.Cast<double>().Should().Equal(before.Cast<double>(), "numerical admission must not repair financial coefficients");
    }

    [Theory]
    [InlineData(1e-300)]
    [InlineData(1)]
    [InlineData(1e300)]
    public void Analyze_PerfectlyCorrelatedAssets_AcceptsSingularCovariance(double scale)
    {
        // Identical risk factors have spectrum 0,2s; singular does not mean indefinite.
        var result = QuadraticMatrixAnalyzer.Analyze(new double[,] { { scale, scale }, { scale, scale } });

        result.Passed.Should().BeTrue(string.Join("; ", result.Issues));
        result.MinimumNormalizedEigenvalue.Should().BeApproximately(0, 1e-14);
        result.MaximumNormalizedEigenvalue.Should().BeApproximately(2, 1e-14);
    }

    [Fact]
    public void Analyze_ZeroMatrix_ReportsExactShortcutWithoutAnEngineRun()
    {
        var result = QuadraticMatrixAnalyzer.Analyze(new double[3, 3]);

        result.Passed.Should().BeTrue();
        result.EntryScale.Should().Be(0);
        result.MinimumNormalizedEigenvalue.Should().Be(0);
        result.NormalizedEigenvalueTolerance.Should().Be(0);
        result.RuntimeAssemblyVersion.Should().BeNull();
        result.Method.Should().Contain("without loading the eigensolver");
    }

    [Fact]
    public void Analyze_MaximumFiniteCoefficients_AveragesAfterScaling()
    {
        var maximum = double.MaxValue;
        var result = QuadraticMatrixAnalyzer.Analyze(new double[,] { { maximum, maximum / 2 }, { maximum / 2, maximum } });

        result.Passed.Should().BeTrue(string.Join("; ", result.Issues));
        result.EntryScale.Should().Be(maximum);
        result.MinimumNormalizedEigenvalue.Should().BeApproximately(0.5, 1e-14);
    }

    [Fact]
    public void Analyze_SubnormalNonzeroMatrix_DoesNotRoundToAnAllZeroInput()
    {
        var scale = double.Epsilon * 64;
        var result = QuadraticMatrixAnalyzer.Analyze(new double[,] { { 2 * scale, scale }, { scale, 2 * scale } });

        result.Passed.Should().BeTrue(string.Join("; ", result.Issues));
        result.EntryScale.Should().BeGreaterThan(0);
        result.MinimumNormalizedEigenvalue.Should().BeApproximately(0.5, 1e-14);
        result.RuntimeAssemblyVersion.Should().Be("5.0.0.0");
    }

    [Theory]
    [InlineData(1e-200, true)]
    [InlineData(-1e-200, false)]
    public void Analyze_SingleAssetVariance_PreservesItsSign(double variance, bool expected)
    {
        var result = QuadraticMatrixAnalyzer.Analyze(new double[,] { { variance } });

        result.Passed.Should().Be(expected);
        result.MinimumNormalizedEigenvalue.Should().Be(Math.Sign(variance));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Analyze_NonFiniteCoefficient_RefusesSpectralEvidence(double coefficient)
    {
        var result = QuadraticMatrixAnalyzer.Analyze(new double[,] { { coefficient } });

        result.Status.Should().Be(QuadraticMatrixStatus.Invalid);
        result.MinimumNormalizedEigenvalue.Should().BeNull();
        result.RuntimeAssemblyVersion.Should().BeNull();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 3)]
    public void Analyze_InvalidDimensions_ReturnsExplicitInvalidOutcome(int rows, int columns)
    {
        var result = QuadraticMatrixAnalyzer.Analyze(new double[rows, columns]);

        result.Status.Should().Be(QuadraticMatrixStatus.Invalid);
        result.Passed.Should().BeFalse();
    }

    [Fact]
    public void Analyze_SeededFactorCovariances_AcceptsPositiveAndRankDeficientModels()
    {
        // Σ=BᵀB implies wᵀΣw=||Bw||²≥0, independent of the implementation under test.
        // Factors fewer than assets intentionally generate rank-deficient covariance matrices.
        var random = new Random(416203);
        for (var scenario = 0; scenario < 48; scenario++)
        {
            var assets = 2 + scenario % 9;
            var factors = 1 + scenario % assets;
            var factor = new double[factors, assets];
            for (var k = 0; k < factors; k++)
                for (var i = 0; i < assets; i++)
                    factor[k, i] = random.Next(-20, 21);
            var covariance = new double[assets, assets];
            for (var i = 0; i < assets; i++)
                for (var j = 0; j < assets; j++)
                    for (var k = 0; k < factors; k++)
                        covariance[i, j] += factor[k, i] * factor[k, j];

            var result = QuadraticMatrixAnalyzer.Analyze(covariance);

            result.Passed.Should().BeTrue($"seed 416203 scenario {scenario}: {string.Join("; ", result.Issues)}");
        }
    }

    [Fact]
    public void Analyze_RuntimeVersionAndSource_ArePinnedForReproducibleReview()
    {
        var result = QuadraticMatrixAnalyzer.Analyze(new double[,] { { 1 } });

        typeof(ManagedLinearAlgebraProvider).Assembly.GetName().Version.Should().Be(new Version(5, 0, 0, 0));
        result.PackageVersion.Should().Be("5.0.0");
        result.RuntimeAssemblyVersion.Should().Be("5.0.0.0");
        result.UpstreamCommit.Should().Be("4435308e1b0efcb40dc483140059a4e3a2204044");
        result.NumericalEngine.Should().Contain("managed");
    }

    [Fact]
    public void Analyze_MissingMathNetAssembly_ReturnsActionableUnavailableOutcome()
    {
        // Load the actual optimization assembly in isolation and deny its Math.NET dependency.
        // This exercises the real JIT/load boundary rather than mocking the analyzer's result.
        var context = new MissingMathNetContext();
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(QuadraticMatrixAnalyzer).Assembly.Location);
            var type = assembly.GetType(typeof(QuadraticMatrixAnalyzer).FullName!, throwOnError: true)!;
            var result = type.GetMethod(nameof(QuadraticMatrixAnalyzer.Analyze))!
                .Invoke(null, [new double[,] { { 1 } }, "Synthetic covariance"])!;

            result.GetType().GetProperty(nameof(QuadraticMatrixAnalysis.Status))!.GetValue(result)!.ToString()
                .Should().Be(nameof(QuadraticMatrixStatus.EngineUnavailable));
            var issues = (IReadOnlyList<string>)result.GetType().GetProperty(nameof(QuadraticMatrixAnalysis.Issues))!.GetValue(result)!;
            issues.Should().ContainSingle(d => d.Contains("restore the pinned package", StringComparison.Ordinal));
        }
        finally
        {
            context.Unload();
        }
    }

    private sealed class MissingMathNetContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == "MathNet.Numerics")
                throw new FileNotFoundException("Synthetic missing numerical package.");
            return null;
        }
    }
}
