using System.Diagnostics;
using Xunit.Sdk;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

internal static class OfflineProviderCertification
{
    private static readonly AsyncLocal<Action<CertificationEvidence>?> Capture = new();

    // A test returning without an exception has not necessarily executed a financial assertion.
    // It must explicitly submit exactly one typed result; absent or ambiguous evidence cannot pass.
    public static async Task<CertificationEvidence> RunTestAsync(string name, Func<Task> execute, CancellationToken ct)
    {
        var observed = new List<CertificationEvidence>();
        var previous = Capture.Value;
        Capture.Value = observed.Add;
        try
        {
            ct.ThrowIfCancellationRequested();
            await execute().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return observed.Count switch
            {
                1 => observed[0] with { Probe = name },
                0 => new(name, CertificationOutcome.NotEvaluated, "no-certification-evidence"),
                _ => new(name, CertificationOutcome.Incomplete, "ambiguous-scenario-evidence")
            };
        }
        finally { Capture.Value = previous; }
    }

    public static Task<CertificationReport> RunAsync(string capability,
        IReadOnlyList<string> required, IReadOnlyDictionary<string, Func<CancellationToken, Task<CertificationEvidence>>> probes,
        CancellationToken ct = default) => RunAsync(capability,
            required.Select(x => new CertificationRequirement(x)).ToArray(), probes, null, ct);

    public static async Task<CertificationReport> RunAsync(string capability,
        IReadOnlyList<CertificationRequirement> requirements,
        IReadOnlyDictionary<string, Func<CancellationToken, Task<CertificationEvidence>>> probes,
        CertificationScope? scope = null, CancellationToken ct = default)
    {
        if (requirements.Count is < 1 or > 256 || requirements.Any(x => x is null || !CertificationReportStore.SafeToken(x.Probe))
            || requirements.Select(x => x.Probe).Distinct(StringComparer.Ordinal).Count() != requirements.Count)
            throw new ArgumentException("Certification requirements must be bounded, nonempty and unique.");
        if (scope?.EvidenceKind == CertificationEvidenceKind.LiveConnectivity)
            throw new ArgumentException("Offline simulation cannot establish live provider connectivity.");
        if (scope is not null)
            _ = CertificationReportStore.ScopeDigest(scope);
        var started = DateTimeOffset.UtcNow;
        var watch = Stopwatch.StartNew();
        var results = new List<CertificationEvidence>();
        var durations = new List<CertificationProbeDuration>();
        foreach (var requirement in requirements)
        {
            var name = requirement.Probe;
            if (!requirement.Applicable)
            {
                results.Add(new(name, CertificationOutcome.NotApplicable, "requirement-not-applicable"));
                continue;
            }
            if (ct.IsCancellationRequested)
            {
                results.Add(new(name, CertificationOutcome.Cancelled, "execution-cancelled"));
                continue;
            }
            if (!probes.TryGetValue(name, out var execute))
            {
                results.Add(new(name, CertificationOutcome.NotEvaluated, "probe-not-registered"));
                continue;
            }
            var probeWatch = Stopwatch.StartNew();
            try
            {
                var result = await execute(ct).ConfigureAwait(false);
                results.Add(ct.IsCancellationRequested
                    ? new(name, CertificationOutcome.Cancelled, "execution-cancelled")
                    : result is null || result.Probe != name || !Enum.IsDefined(result.Outcome)
                        ? new(name, CertificationOutcome.InfrastructureFailure, "invalid-probe-result") : result);
            }
            catch (XunitException)
            {
                results.Add(new(name, CertificationOutcome.Failed, "contract-assertion"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                results.Add(new(name, CertificationOutcome.Cancelled, "execution-cancelled"));
            }
            catch (OperationCanceledException)
            {
                results.Add(new(name, CertificationOutcome.InfrastructureFailure, "unexpected-probe-cancellation"));
            }
            catch (Exception)
            {
                // Never persist exception text: it may include a URI, credential or response body.
                results.Add(new(name, CertificationOutcome.InfrastructureFailure, "probe-execution-error"));
            }
            finally { durations.Add(new(name, probeWatch.Elapsed.TotalMilliseconds)); }
        }
        return new(capability, results.AsReadOnly(), requirements.ToArray(), scope)
        {
            Execution = new(started, DateTimeOffset.UtcNow, watch.Elapsed.TotalMilliseconds, durations.AsReadOnly())
        };
    }

    public static CertificationEvidence Check(string name, ProviderSimulation simulation, bool observationMatches,
        string? receiptId = null, string? connectorRevision = null, IReadOnlyList<CertificationArtifactReference>? artifacts = null)
    {
        var passed = observationMatches && simulation.Complete;
        var evidence = new CertificationEvidence(name, passed ? CertificationOutcome.Passed : CertificationOutcome.Failed,
            passed ? "contract-satisfied" : "observation-or-transcript-mismatch", simulation.ScenarioDigest, receiptId,
            Scenario: new(simulation.Scenario.Id, simulation.Scenario.Version, simulation.ScenarioDigest,
                simulation.Scenario.Seed, simulation.Scenario.EffectiveClock),
            ConnectorRevision: connectorRevision, Artifacts: artifacts);
        Capture.Value?.Invoke(evidence);
        return evidence;
    }

    public static CertificationEvidence CheckIndependent(string name, string fixtureDigest, bool observationMatches,
        string expectedDigest, string actualDigest)
    {
        if (!CertificationReportStore.IsHex(fixtureDigest, 64) || !CertificationReportStore.IsHex(expectedDigest, 64)
            || !CertificationReportStore.IsHex(actualDigest, 64))
            throw new ArgumentException("Independent expectations require bounded content digests.");
        var evidence = new CertificationEvidence(name, observationMatches ? CertificationOutcome.Passed : CertificationOutcome.Failed,
            observationMatches ? "independent-contract-satisfied" : "independent-contract-mismatch", fixtureDigest,
            ExpectedDigest: expectedDigest, ActualDigest: actualDigest);
        Capture.Value?.Invoke(evidence);
        return evidence;
    }

    public static CertificationEvidence CheckGroup(string name, IReadOnlyList<ProviderSimulation> simulations, bool observationMatches)
    {
        var references = simulations.Select(simulation => new CertificationScenarioReference(simulation.Scenario.Id,
            simulation.Scenario.Version, simulation.ScenarioDigest, simulation.Scenario.Seed, simulation.Scenario.EffectiveClock))
            .OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var digest = CertificationReportStore.ScenarioGroupDigest(references);
        var passed = observationMatches && simulations.All(x => x.Complete);
        var evidence = new CertificationEvidence(name, passed ? CertificationOutcome.Passed : CertificationOutcome.Failed,
            passed ? "multi-scenario-contract-satisfied" : "multi-scenario-contract-mismatch", digest, Scenarios: references);
        Capture.Value?.Invoke(evidence);
        return evidence;
    }
}
