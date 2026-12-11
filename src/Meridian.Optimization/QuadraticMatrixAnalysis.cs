using System.Numerics;
using System.Runtime.CompilerServices;
using MathNet.Numerics.Providers.LinearAlgebra;

namespace Meridian.Optimization;

/// <summary>Outcome of numerical admission; this is not a certificate of financial optimality.</summary>
public enum QuadraticMatrixStatus
{
    PositiveSemidefinite,
    Invalid,
    NotPositiveSemidefinite,
    NumericalFailure,
    EngineUnavailable,
}

/// <summary>
/// Evidence for the supplied quadratic matrix. Eigenvalues and tolerances refer to the matrix
/// divided by <see cref="EntryScale"/>, not to an altered financial covariance. No diagonal shift,
/// eigenvalue clipping, shrinkage, or replacement of the submitted matrix is performed.
/// </summary>
public sealed record QuadraticMatrixAnalysis(
    QuadraticMatrixStatus Status,
    int Dimension,
    double EntryScale,
    double? MinimumNormalizedEigenvalue,
    double? MaximumNormalizedEigenvalue,
    double? NormalizedEigenvalueTolerance,
    double? MaximumEigenpairResidual,
    double NormalizedSymmetryTolerance,
    IReadOnlyList<string> Issues)
{
    public bool Passed => Status == QuadraticMatrixStatus.PositiveSemidefinite;
    public string NumericalEngine => "Math.NET Numerics (managed symmetric EVD)";
    public string PackageVersion => QuadraticMatrixAnalyzer.PackageVersion;
    public string? RuntimeAssemblyVersion { get; init; }
    public string UpstreamCommit => QuadraticMatrixAnalyzer.UpstreamCommit;
    public double? MaximumOrthogonalityError { get; init; }
    public string Method => Passed && EntryScale == 0
        ? "Every supplied entry is exactly zero; positive semidefiniteness follows directly without loading the eigensolver."
        : "Scale by maximum absolute entry; check relative symmetry; analyze the symmetric average with managed EVD; check eigenpair residuals and orthogonality; never repair the financial matrix.";
}

/// <summary>
/// Uses Math.NET's reviewed managed eigensolver instead of a hand-written shifted Cholesky test.
/// Positive scaling cannot change definiteness, so changing return units cannot change admission.
/// The binary64 error budget is explicit and does not claim exact positive semidefiniteness.
/// </summary>
public static class QuadraticMatrixAnalyzer
{
    public const string PackageVersion = "5.0.0";
    public const string UpstreamCommit = "4435308e1b0efcb40dc483140059a4e3a2204044";
    public const double SymmetryTolerance = 1e-12;
    private const double MachineEpsilon = 2.2204460492503131e-16;

    public static QuadraticMatrixAnalysis Analyze(double[,] matrix, string label = "Quadratic matrix")
    {
        ArgumentNullException.ThrowIfNull(matrix);
        var n = matrix.GetLength(0);
        var scale = 0.0;
        if (n == 0 || matrix.GetLength(1) != n)
            return Failure(QuadraticMatrixStatus.Invalid, $"{label} must be a nonempty square matrix.");

        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++)
            {
                if (!double.IsFinite(matrix[i, j]))
                    return Failure(QuadraticMatrixStatus.Invalid, $"{label} has a non-finite entry at ({i},{j}).");
                scale = Math.Max(scale, Math.Abs(matrix[i, j]));
            }
        }

        if (scale == 0)
            return new(QuadraticMatrixStatus.PositiveSemidefinite, n, 0, 0, 0, 0, 0, SymmetryTolerance, []) { MaximumOrthogonalityError = 0 };

        // Divide before averaging so even finite coefficients near Double.MaxValue cannot overflow.
        var normalized = new double[matrix.Length];
        for (var j = 0; j < n; j++)
        {
            for (var i = 0; i < n; i++)
            {
                var a = matrix[i, j] / scale;
                var b = matrix[j, i] / scale;
                if (Math.Abs(a - b) > SymmetryTolerance)
                    return Failure(QuadraticMatrixStatus.Invalid, $"{label} is not symmetric at ({i},{j}) after normalization by its own scale.");
                normalized[j * n + i] = 0.5 * a + 0.5 * b;
            }
        }

        try
        {
            return Decompose(normalized, n, scale, label);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            return Failure(QuadraticMatrixStatus.EngineUnavailable,
                $"Math.NET Numerics {PackageVersion} could not be loaded ({ex.GetType().Name}); restore the pinned package before quadratic optimization.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return Failure(QuadraticMatrixStatus.NumericalFailure,
                $"{label} eigendecomposition failed ({ex.GetType().Name}); no convexity claim is made.");
        }

        QuadraticMatrixAnalysis Failure(QuadraticMatrixStatus status, string message) =>
            new(status, n, scale, null, null, null, null, SymmetryTolerance, [message]);
    }

    // Keep the optional assembly load inside Analyze's exception boundary. Do not select Math.NET's
    // process-global provider or load MKL/OpenBLAS; the reviewed managed implementation is explicit.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static QuadraticMatrixAnalysis Decompose(double[] matrix, int n, double scale, string label)
    {
        var runtimeVersion = typeof(ManagedLinearAlgebraProvider).Assembly.GetName().Version;
        if (runtimeVersion != new Version(5, 0, 0, 0))
            return new(QuadraticMatrixStatus.EngineUnavailable, n, scale, null, null, null, null, SymmetryTolerance,
                [$"Math.NET assembly {runtimeVersion} is not the reviewed 5.0.0.0; restore MathNet.Numerics {PackageVersion}."])
            { RuntimeAssemblyVersion = runtimeVersion?.ToString() };
        var vectors = new double[matrix.Length];
        var eigenvalues = new Complex[n];
        var diagonal = new double[matrix.Length];
        ManagedLinearAlgebraProvider.Instance.EigenDecomp(true, n, matrix, vectors, eigenvalues, diagonal);
        if (eigenvalues.Any(static v => !double.IsFinite(v.Real) || v.Imaginary != 0)
            || vectors.Any(static v => !double.IsFinite(v)))
            return Failed("The managed eigensolver returned non-finite or non-real spectral evidence.");

        var minimum = eigenvalues.Min(static v => v.Real);
        var maximum = eigenvalues.Max(static v => v.Real);
        var radius = Math.Max(Math.Abs(minimum), Math.Abs(maximum));
        var tolerance = 64 * MachineEpsilon * n * Math.Max(1, radius);
        var maxResidual = 0.0;
        var maxOrthogonalityError = 0.0;
        for (var column = 0; column < n; column++)
        {
            var normSquared = 0.0;
            for (var row = 0; row < n; row++)
            {
                var actual = 0.0;
                for (var k = 0; k < n; k++)
                    actual += matrix[k * n + row] * vectors[column * n + k];
                var vectorEntry = vectors[column * n + row];
                maxResidual = Math.Max(maxResidual, Math.Abs(actual - eigenvalues[column].Real * vectorEntry));
                normSquared += vectorEntry * vectorEntry;
            }
            if (!double.IsFinite(normSquared) || Math.Abs(normSquared - 1) > 2 * tolerance)
                return Failed("The managed eigensolver did not return normalized eigenvectors.");
            maxOrthogonalityError = Math.Max(maxOrthogonalityError, Math.Abs(normSquared - 1));
            for (var other = 0; other < column; other++)
            {
                var dot = 0.0;
                for (var row = 0; row < n; row++)
                    dot += vectors[column * n + row] * vectors[other * n + row];
                maxOrthogonalityError = Math.Max(maxOrthogonalityError, Math.Abs(dot));
            }
        }
        if (!double.IsFinite(maxResidual) || maxResidual > 2 * tolerance)
            return Failed("The managed eigensolver residual exceeds the declared numerical error budget.");
        if (!double.IsFinite(maxOrthogonalityError) || maxOrthogonalityError > 2 * tolerance)
            return Failed("The managed eigensolver did not return an orthonormal eigenbasis.");

        var passed = minimum >= -tolerance;
        return new(passed ? QuadraticMatrixStatus.PositiveSemidefinite : QuadraticMatrixStatus.NotPositiveSemidefinite,
            n, scale, minimum, maximum, tolerance, maxResidual, SymmetryTolerance,
            passed ? [] : [$"{label} is not positive semidefinite: normalized minimum eigenvalue {minimum:R} is below {-tolerance:R} (entry scale {scale:R}); no diagonal repair was applied."])
        { RuntimeAssemblyVersion = runtimeVersion.ToString(), MaximumOrthogonalityError = maxOrthogonalityError };

        QuadraticMatrixAnalysis Failed(string reason) =>
            new(QuadraticMatrixStatus.NumericalFailure, n, scale, null, null, null, null, SymmetryTolerance, [$"{label}: {reason}"])
            { RuntimeAssemblyVersion = runtimeVersion.ToString() };
    }

    private static bool IsLoadFailure(Exception ex) => ex is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException or MissingMethodException
        || ex is TypeInitializationException { InnerException: { } inner } && IsLoadFailure(inner);
}
