using System.Text.Json;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests.Runner;

/// <summary>
/// Runs a scenario's steps in order. A failed step stops the run and leaves later checkpoints
/// <see cref="RehearsalOutcome.NotReached"/>; a failed checkpoint does not stop it, so one run
/// reports every failing criterion.
/// </summary>
public sealed class RehearsalRunner(IEnumerable<IRehearsalStepHandler> handlers)
{
    private readonly Dictionary<string, IRehearsalStepHandler> _handlers = handlers.ToDictionary(static h => h.Kind, StringComparer.Ordinal);

    public static RehearsalRunner CreateDefault() => new([new HttpStepHandler(), new AdvanceClockStepHandler()]);

    public async Task<RehearsalRunResult> RunAsync(RehearsalContext context, CancellationToken ct)
    {
        var scenario = context.Scenario;
        var checkpointsById = scenario.Checkpoints.ToDictionary(static c => c.Id, StringComparer.Ordinal);
        var steps = new List<RehearsalStepResult>(scenario.Steps.Count);
        var checkpoints = new List<RehearsalCheckpointResult>(scenario.Checkpoints.Count);
        var retained = new List<RehearsalRetainedArtifact>();
        var stopped = false;

        foreach (var step in scenario.Steps)
        {
            if (stopped)
            {
                steps.Add(new(step.Id, step.Kind, RehearsalOutcome.NotReached));
                AddNotReached(step);
                continue;
            }

            ct.ThrowIfCancellationRequested();
            RehearsalStepResult result;
            try
            {
                result = _handlers.TryGetValue(step.Kind, out var handler)
                    ? await handler.ExecuteAsync(step, context, ct).ConfigureAwait(false)
                    : new(step.Id, step.Kind, RehearsalOutcome.Failed, Failure: $"no handler for kind '{step.Kind}'");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new(step.Id, step.Kind, RehearsalOutcome.Failed, Failure: $"{ex.GetType().Name}: {ex.Message}");
            }

            steps.Add(result);
            if (result.Outcome != RehearsalOutcome.Passed)
            {
                stopped = true;
                AddNotReached(step);
                continue;
            }

            if (step.Retains is { } retains)
                retained.Add(new(context.Resolve(retains.ArtifactId), context.Resolve(retains.ContentHashSha256)));

            if (step.Checkpoints is not { Count: > 0 })
                continue;

            JsonElement response;
            try
            {
                using var document = JsonDocument.Parse(result.ResponseBody ?? string.Empty);
                response = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                steps[^1] = result with { Outcome = RehearsalOutcome.Failed, Failure = $"response is not JSON, so checkpoints cannot be evaluated: {ex.Message}" };
                stopped = true;
                AddNotReached(step);
                continue;
            }

            foreach (var checkpointId in step.Checkpoints)
                checkpoints.Add(CheckpointEvaluator.Evaluate(checkpointsById[checkpointId], step.Id, response, context.Resolve));
        }

        return new(scenario, steps, checkpoints, retained);

        void AddNotReached(RehearsalStep step)
        {
            foreach (var checkpointId in step.Checkpoints ?? [])
            {
                var checkpoint = checkpointsById[checkpointId];
                checkpoints.Add(new(checkpoint.Id, step.Id, RehearsalOutcome.NotReached, checkpoint.Covers, []));
            }
        }
    }
}
