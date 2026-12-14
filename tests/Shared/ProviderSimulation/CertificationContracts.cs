using System.Text.Json.Serialization;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

internal enum CertificationOutcome
{
    Passed, Failed, Incomplete, Unsupported, NotApplicable, Cancelled, InfrastructureFailure, NotEvaluated
}

internal enum CertificationEvidenceKind { Synthetic, ReviewedReplay, LiveConnectivity }
internal enum CertificationPurpose { CapabilityCertification, NegativeControl, TransportAssessment }

internal sealed record CertificationRequirement(string Probe, bool Mandatory = true, bool Applicable = true);

/// <summary>The precise scope of a run. A different connector, adapter, schema, feed or requirement
/// revision requires another run. A synthetic run cannot establish live connectivity.</summary>
internal sealed record CertificationScope(
    string ProviderImplementation, string AdapterVersion, string? ConnectorRevision,
    string SourceSchema, string Feed, string FrameworkVersion, string CatalogVersion,
    string Environment, DateTimeOffset SimulationClock, ulong Seed,
    CertificationEvidenceKind EvidenceKind = CertificationEvidenceKind.Synthetic,
    IReadOnlyDictionary<string, string>? DependencyVersions = null,
    DateTimeOffset? ValidThroughUtc = null)
{
    public bool IsCurrentFor(CertificationScope requested, DateTimeOffset asOfUtc) =>
        asOfUtc != default && (ValidThroughUtc is null || asOfUtc <= ValidThroughUtc)
        && CertificationReportStore.ScopeDigest(this) == CertificationReportStore.ScopeDigest(requested);
}

internal sealed record CertificationScenarioReference(string Id, int Version, string Digest, ulong Seed, DateTimeOffset ClockUtc);
internal sealed record CertificationArtifactReference(string Kind, string Digest, string RelativePath);

internal sealed record CertificationEvidence(
    string Probe, CertificationOutcome Outcome, string Code, string? ScenarioDigest = null,
    string? ReceiptId = null, string? ExpectedDigest = null, string? ActualDigest = null,
    CertificationScenarioReference? Scenario = null, string? ConnectorRevision = null,
    IReadOnlyList<CertificationArtifactReference>? Artifacts = null,
    IReadOnlyList<CertificationScenarioReference>? Scenarios = null);

internal sealed record CertificationProbeDuration(string Probe, double ElapsedMilliseconds);

internal sealed record CertificationExecution(DateTimeOffset StartedAtUtc, DateTimeOffset CompletedAtUtc,
    double ElapsedMilliseconds, IReadOnlyList<CertificationProbeDuration> Probes);

internal sealed record CertificationReport(string Capability, IReadOnlyList<CertificationEvidence> Evidence,
    IReadOnlyList<CertificationRequirement>? Requirements = null, CertificationScope? Scope = null,
    CertificationPurpose Purpose = CertificationPurpose.CapabilityCertification)
{
    [JsonIgnore]
    public CertificationExecution? Execution { get; init; }

    public CertificationOutcome Outcome
    {
        get
        {
            if (Evidence is null || Evidence.Count == 0 || Evidence.Any(x => x is null || !Enum.IsDefined(x.Outcome))
                || Evidence.Select(x => x.Probe).Distinct(StringComparer.Ordinal).Count() != Evidence.Count)
                return CertificationOutcome.Incomplete;
            var requirements = Requirements ?? Evidence.Select(x => new CertificationRequirement(x.Probe)).ToArray();
            if (requirements.Count == 0 || requirements.Any(x => x is null)
                || requirements.Select(x => x.Probe).Distinct(StringComparer.Ordinal).Count() != requirements.Count
                || requirements.Any(r => !Evidence.Any(e => e.Probe == r.Probe))
                || Evidence.Any(e => !requirements.Any(r => r.Probe == e.Probe)))
                return CertificationOutcome.Incomplete;
            var required = requirements.Where(x => x.Mandatory && x.Applicable).ToArray();
            if (required.Length == 0)
                return CertificationOutcome.NotApplicable;
            var outcomes = required.Select(r => Evidence.Single(e => e.Probe == r.Probe).Outcome).ToArray();
            if (outcomes.Contains(CertificationOutcome.Failed))
                return CertificationOutcome.Failed;
            if (outcomes.Contains(CertificationOutcome.InfrastructureFailure))
                return CertificationOutcome.InfrastructureFailure;
            if (outcomes.Contains(CertificationOutcome.Cancelled))
                return CertificationOutcome.Cancelled;
            if (outcomes.All(x => x == CertificationOutcome.Unsupported))
                return CertificationOutcome.Unsupported;
            return outcomes.All(x => x == CertificationOutcome.Passed)
                ? CertificationOutcome.Passed : CertificationOutcome.Incomplete;
        }
    }
}
