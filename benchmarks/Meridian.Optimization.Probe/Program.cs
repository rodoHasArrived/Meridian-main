using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meridian.Optimization;

if (args is ["expected-shortfall"])
{
    Environment.ExitCode = ExpectedShortfallProbe.Run();
    return;
}
if (args is ["expected-shortfall-diagnostics"])
{
    Environment.ExitCode = ExpectedShortfallProbe.RunDiagnostics();
    return;
}

var firstTimer = Stopwatch.StartNew();
var first = QuadraticMatrixAnalyzer.Analyze(new double[,] { { 2, 1 }, { 1, 2 } });
firstTimer.Stop();
if (!first.Passed)
    throw new InvalidOperationException(string.Join("; ", first.Issues));

var negativeControl = new double[,] { { 2e-12, 4e-12 }, { 4e-12, 2e-12 } };
var legacyAcceptedNegativeControl = LegacyAccept(negativeControl);
var newAcceptedNegativeControl = QuadraticMatrixAnalyzer.Analyze(negativeControl).Passed;
if (!legacyAcceptedNegativeControl || newAcceptedNegativeControl)
    throw new InvalidOperationException("The known indefinite negative control was not detected as expected.");

var measurements = new List<object>();
foreach (var dimension in new[] { 10, 50, 100, 200 })
{
    var matrix = new double[dimension, dimension];
    for (var i = 0; i < dimension; i++)
    {
        for (var j = 0; j < dimension; j++)
        {
            var factorI = (i % 7 - 3) / 3.0;
            var factorJ = (j % 7 - 3) / 3.0;
            matrix[i, j] = 1e-4 * (factorI * factorJ + (i == j ? 1 : 0));
        }
    }
    measurements.Add(Measure("legacy-shifted-cholesky", dimension, () => LegacyAccept(matrix)));
    measurements.Add(Measure("managed-evd-with-evidence", dimension, () => QuadraticMatrixAnalyzer.Analyze(matrix).Passed));
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    EvidenceScope = "Synthetic local numerical-admission microprobe; not full optimization throughput",
    Framework = RuntimeInformation.FrameworkDescription,
    OS = RuntimeInformation.OSDescription,
    Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    ProcessorCount = Environment.ProcessorCount,
    NumericalPackageVersion = first.PackageVersion,
    NumericalAssemblyVersion = first.RuntimeAssemblyVersion,
    UpstreamCommit = first.UpstreamCommit,
    FirstAdmissionMilliseconds = firstTimer.Elapsed.TotalMilliseconds,
    Repetitions = 9,
    NegativeControl = new { LegacyAccepted = legacyAcceptedNegativeControl, NewAccepted = newAcceptedNegativeControl, ExactEigenvalues = new[] { -2e-12, 6e-12 } },
    Measurements = measurements,
}, new JsonSerializerOptions { WriteIndented = true }));

static object Measure(string method, int dimension, Func<bool> check)
{
    for (var warmup = 0; warmup < 3; warmup++)
        if (!check())
            throw new InvalidOperationException("Synthetic positive covariance was rejected during warmup.");
    var durations = new double[9];
    var allocations = new long[9];
    for (var repeat = 0; repeat < durations.Length; repeat++)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var passed = check();
        durations[repeat] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocations[repeat] = GC.GetAllocatedBytesForCurrentThread() - bytes;
        if (!passed)
            throw new InvalidOperationException("Synthetic positive covariance was rejected during measurement.");
    }
    Array.Sort(durations);
    Array.Sort(allocations);
    return new
    {
        Method = method,
        Dimension = dimension,
        MedianMilliseconds = durations[4],
        MinimumMilliseconds = durations[0],
        MaximumMilliseconds = durations[^1],
        MedianAllocatedBytes = allocations[4],
    };
}

// Exact arithmetic structure of the former admitted-matrix check, retained only as a measured
// baseline. It deliberately preserves the unsafe unit floor to demonstrate the negative control.
static bool LegacyAccept(double[,] matrix)
{
    var n = matrix.GetLength(0);
    var scale = 0.0;
    for (var i = 0; i < n; i++)
        for (var j = 0; j < n; j++)
        {
            if (!double.IsFinite(matrix[i, j]))
                return false;
            scale = Math.Max(scale, Math.Abs(matrix[i, j]));
        }
    var symmetryTolerance = 1e-12 * Math.Max(1, scale);
    for (var i = 0; i < n; i++)
        for (var j = i + 1; j < n; j++)
            if (Math.Abs(matrix[i, j] - matrix[j, i]) > symmetryTolerance)
                return false;
    var trace = 0.0;
    for (var i = 0; i < n; i++)
        trace += matrix[i, i];
    var shift = 1e-10 * Math.Max(1, trace / Math.Max(1, n));
    var lower = new double[n, n];
    for (var j = 0; j < n; j++)
    {
        var diagonal = matrix[j, j] + shift;
        for (var k = 0; k < j; k++)
            diagonal -= lower[j, k] * lower[j, k];
        if (diagonal <= 0 || !double.IsFinite(diagonal))
            return false;
        lower[j, j] = Math.Sqrt(diagonal);
        for (var i = j + 1; i < n; i++)
        {
            var sum = matrix[i, j];
            for (var k = 0; k < j; k++)
                sum -= lower[i, k] * lower[j, k];
            lower[i, j] = sum / lower[j, j];
        }
    }
    return true;
}
