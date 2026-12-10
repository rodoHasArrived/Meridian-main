using Xunit.Sdk;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

internal enum CertificationOutcome { Passed, Failed, Incomplete, Unsupported }

internal sealed record CertificationEvidence(
    string Probe, CertificationOutcome Outcome, string Code, string? ScenarioDigest = null,
    string? ReceiptId = null);

internal sealed record CertificationReport(string Capability, IReadOnlyList<CertificationEvidence> Evidence)
{
    public CertificationOutcome Outcome => Evidence.Any(e => e.Outcome == CertificationOutcome.Failed)
        ? CertificationOutcome.Failed
        : Evidence.Count == 0 || Evidence.Any(e => e.Outcome == CertificationOutcome.Incomplete)
            ? CertificationOutcome.Incomplete
            : Evidence.All(e => e.Outcome == CertificationOutcome.Unsupported)
                ? CertificationOutcome.Unsupported
                : Evidence.Any(e => e.Outcome == CertificationOutcome.Unsupported)
                    ? CertificationOutcome.Incomplete : CertificationOutcome.Passed;
}

internal static class OfflineProviderCertification
{
    private static readonly AsyncLocal<Action<CertificationEvidence>?> Capture = new();

    // Adapt an existing real-adapter xUnit test without duplicating its fixture. When it calls
    // Check, carry the actual digest and receipt link into the durable aggregate report.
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
            if (observed.Count == 1)
                return observed[0] with { Probe = name };
            if (observed.Count > 1)
                return new(name, CertificationOutcome.Incomplete, "ambiguous-scenario-evidence");
            return new(name, CertificationOutcome.Passed, "contract-assertions-satisfied");
        }
        finally { Capture.Value = previous; }
    }

    // A missing probe cannot pass. A contractual assertion fails; an infrastructure error
    // or interruption is incomplete. Do not export exception messages or response bodies.
    public static async Task<CertificationReport> RunAsync(string capability,
        IReadOnlyList<string> required, IReadOnlyDictionary<string, Func<CancellationToken, Task<CertificationEvidence>>> probes,
        CancellationToken ct = default)
    {
        if (required.Count == 0 || required.Distinct(StringComparer.Ordinal).Count() != required.Count)
            throw new ArgumentException("Required certification probes must be nonempty and unique.");
        var results = new List<CertificationEvidence>();
        foreach (var name in required)
        {
            if (ct.IsCancellationRequested || !probes.TryGetValue(name, out var execute))
            {
                results.Add(new(name, CertificationOutcome.Incomplete, "not-executed"));
                continue;
            }
            try
            {
                var result = await execute(ct).ConfigureAwait(false);
                results.Add(ct.IsCancellationRequested
                    ? new(name, CertificationOutcome.Incomplete, "interrupted")
                    : result.Probe == name ? result : new(name, CertificationOutcome.Incomplete, "wrong-probe-identity"));
            }
            catch (XunitException)
            {
                results.Add(new(name, CertificationOutcome.Failed, "contract-assertion"));
            }
            catch (OperationCanceledException)
            {
                results.Add(new(name, CertificationOutcome.Incomplete, "interrupted"));
            }
            catch (Exception)
            {
                results.Add(new(name, CertificationOutcome.Incomplete, "execution-error"));
            }
        }
        return new(capability, results.AsReadOnly());
    }

    public static CertificationEvidence Check(string name, ProviderSimulation simulation, bool observationMatches, string? receiptId = null)
    {
        var passed = observationMatches && simulation.Complete;
        var evidence = new CertificationEvidence(name, passed ? CertificationOutcome.Passed : CertificationOutcome.Failed,
            passed ? "contract-satisfied" : "observation-or-transcript-mismatch", simulation.ScenarioDigest, receiptId);
        Capture.Value?.Invoke(evidence);
        return evidence;
    }
}
