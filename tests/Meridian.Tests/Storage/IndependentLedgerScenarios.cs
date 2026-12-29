using System.Runtime.ExceptionServices;

namespace Meridian.Tests.Storage;

/// <summary>
/// Runs the scenarios of one test concurrently when every scenario provisions its own
/// PostgreSQL schema (a new <see cref="LedgerPostgresTestDatabase"/> or equivalent fixture) and
/// shares nothing mutable with the others. Most of each scenario's time is spent waiting on
/// migrations of its fresh schema, so running a few at once overlaps that wait instead of
/// paying it serially. Every scenario still runs, in full, against its own migrated schema.
/// </summary>
internal static class IndependentLedgerScenarios
{
    /// <summary>
    /// Bounded so one test does not saturate the PostgreSQL service that the integration-gate's
    /// second test process uses at the same time.
    /// </summary>
    internal const int MaxConcurrency = 3;

    /// <summary>
    /// Starts the scenarios in list order, at most <see cref="MaxConcurrency"/> at a time, and
    /// waits for all of them. A failed scenario is rethrown with its own stack trace, wrapped
    /// with the scenario's value so the failing case is identifiable; several failures are
    /// reported together.
    /// </summary>
    public static async Task RunAsync<TScenario>(IEnumerable<TScenario> scenarios, Func<TScenario, Task> runScenario)
    {
        ArgumentNullException.ThrowIfNull(scenarios);
        ArgumentNullException.ThrowIfNull(runScenario);

        var list = scenarios.ToArray();
        if (list.Length == 0)
            throw new ArgumentException("A scenario test must declare at least one scenario.", nameof(scenarios));

        using var gate = new SemaphoreSlim(MaxConcurrency);
        var runs = list.Select(scenario => RunOneAsync(scenario, runScenario, gate)).ToArray();
        try
        {
            await Task.WhenAll(runs);
        }
        catch
        {
            // Inspected below so every failed scenario is reported, not only the first.
        }

        var failures = runs
            .Where(static run => run.IsFaulted)
            .SelectMany(static run => run.Exception!.InnerExceptions)
            .ToArray();
        if (failures.Length == 1)
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Length > 1)
            throw new AggregateException($"{failures.Length} of {list.Length} scenarios failed.", failures);
    }

    private static async Task RunOneAsync<TScenario>(TScenario scenario, Func<TScenario, Task> runScenario, SemaphoreSlim gate)
    {
        await gate.WaitAsync();
        try
        {
            await runScenario(scenario);
        }
        catch (Exception ex)
        {
            throw new ScenarioFailedException(scenario, ex);
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed class ScenarioFailedException(object? scenario, Exception inner)
        : Exception($"Scenario {scenario} failed: {inner.Message}", inner);
}
