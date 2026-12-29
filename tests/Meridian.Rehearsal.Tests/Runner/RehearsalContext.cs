using System.Text.RegularExpressions;
using Meridian.Rehearsal.Tests.Scenarios;
using Microsoft.Extensions.Time.Testing;

namespace Meridian.Rehearsal.Tests.Runner;

/// <summary>Mutable state of one scenario run: the clock, the per-actor clients and captured values.</summary>
public sealed partial class RehearsalContext(
    RehearsalScenario scenario, FakeTimeProvider clock, Func<string, HttpClient> clientFor)
{
    private readonly Dictionary<string, string> _variables = new(StringComparer.Ordinal);

    public RehearsalScenario Scenario { get; } = scenario;

    public FakeTimeProvider Clock { get; } = clock;

    public HttpClient ClientFor(string actor) => clientFor(actor);

    public IReadOnlyDictionary<string, string> Variables => _variables;

    public void Capture(string name, string value) => _variables[name] = value;

    /// <summary>Replaces every <c>{{name}}</c>; an unknown name is an error, never an empty string.</summary>
    public string Resolve(string template)
        => VariablePattern().Replace(template, match =>
            _variables.TryGetValue(match.Groups[1].Value, out var value)
                ? value
                : throw new InvalidOperationException($"Scenario '{Scenario.Id}' references '{{{{{match.Groups[1].Value}}}}}' before any step captured it."));

    [GeneratedRegex(@"\{\{([A-Za-z0-9_.-]+)\}\}")]
    private static partial Regex VariablePattern();
}

public interface IRehearsalStepHandler
{
    string Kind { get; }

    Task<RehearsalStepResult> ExecuteAsync(RehearsalStep step, RehearsalContext context, CancellationToken ct);
}
