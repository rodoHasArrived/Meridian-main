#:property PublishAot=false
#:project ../../src/Meridian.Backtesting/Meridian.Backtesting.csproj
using System.Diagnostics;
using Meridian.Backtesting.Interop;

// Run from the repository root with MERIDIAN_NAUTILUS_PYTHON pointing to the pinned environment.
var scenario = SyntheticEngineScenarios.RoundTrip();
var worker = new NautilusWorkerClient(new NautilusWorkerOptions
{
    WorkerScriptPath = Path.GetFullPath("tools/interop/nautilus_worker.py"),
    PythonExecutable = Environment.GetEnvironmentVariable(NautilusWorkerOptions.PythonEnvironmentVariable) ?? "python3"
});

await Measure("meridian", () => NativeScenarioRunner.RunAsync(scenario));
await Measure("nautilus", () => worker.RunAsync(scenario));

static async Task Measure(string name, Func<Task<EngineRunResult>> run)
{
    for (var iteration = 0; iteration <= 5; iteration++)
    {
        var start = Stopwatch.GetTimestamp();
        var result = await run();
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (result.Status != EngineRunStatus.Completed || result.Fills.Count != 2)
            throw new InvalidOperationException($"{name}: {result.Status}, expected two round-trip fills.");
        if (iteration > 0)
            Console.WriteLine(FormattableString.Invariant($"{name},{iteration},{elapsed.TotalMilliseconds:F3}"));
    }
}
