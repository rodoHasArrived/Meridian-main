using System.Globalization;
using System.Text.Json;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests.Runner;

public static class CheckpointEvaluator
{
    public const string MatchesCapture = "<matches captured value>";

    /// <summary>Evaluates every assertion; comparisons are exact strings, so "1.10" never equals "1.1".</summary>
    /// <remarks>
    /// An expected value may reference captured variables (<c>{{name}}</c>). Those values differ between runs,
    /// so the recorded actual is a fixed marker and two runs stay comparable.
    /// </remarks>
    public static RehearsalCheckpointResult Evaluate(
        RehearsalCheckpoint checkpoint, string stepId, JsonElement response, Func<string, string>? resolve = null)
    {
        var results = new List<RehearsalAssertionResult>(checkpoint.Assert.Count);
        foreach (var assertion in checkpoint.Assert)
        {
            // The recorded path stays as written; only the lookup uses run-specific values.
            var found = JsonPath.TrySelect(response, resolve is null ? assertion.Path : resolve(assertion.Path), out var value);
            if (assertion.EqualTo is { } expected)
            {
                var actual = found ? JsonPath.Text(value) : null;
                var templated = expected.Contains("{{", StringComparison.Ordinal);
                var resolved = templated && resolve is not null ? resolve(expected) : expected;
                var equal = string.Equals(actual, resolved, StringComparison.Ordinal);
                results.Add(new(assertion.Path, $"equals '{expected}'", templated && equal ? MatchesCapture : actual, equal));
            }
            else if (assertion.Count is { } count)
            {
                var actual = found && value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : (int?)null;
                results.Add(new(assertion.Path, $"count {count}", actual?.ToString(CultureInfo.InvariantCulture), actual == count));
            }
            else if (assertion.Exists is true)
            {
                var present = found && value.ValueKind != JsonValueKind.Null;
                results.Add(new(assertion.Path, "exists", present ? "present" : null, present));
            }
            else
            {
                var missing = !found || value.ValueKind == JsonValueKind.Null;
                results.Add(new(assertion.Path, "absent", missing ? null : "present", missing));
            }
        }

        var outcome = results.All(static r => r.Passed) ? RehearsalOutcome.Passed : RehearsalOutcome.Failed;
        return new(checkpoint.Id, stepId, outcome, checkpoint.Covers, results);
    }
}
