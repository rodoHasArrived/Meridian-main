using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;
using Xunit.Sdk;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class CertificationIntegrityTests
{
    private static readonly string Revision = new('c', 40);
    private static readonly string Fixture = new('a', 64);
    private static readonly CertificationScope Scope = AggregateProviderCertificationTests.Scope(Revision);

    private static CertificationEvidence Pass(string name) => new(name, CertificationOutcome.Passed, "verified", Fixture);
    private static CertificationReport Report() => new("synthetic-scope", [Pass("required")],
        [new("required")], Scope);

    [Fact]
    public async Task UnobservedTestCompletion_IsNotCertificationEvidence()
    {
        var result = await OfflineProviderCertification.RunTestAsync("absent", () => Task.CompletedTask, CancellationToken.None);
        result.Outcome.Should().Be(CertificationOutcome.NotEvaluated);
        result.Code.Should().Be("no-certification-evidence");
    }

    [Fact]
    public async Task MissingMandatoryProbe_CannotBorrowOptionalSuccess()
    {
        var report = await OfflineProviderCertification.RunAsync("mandatory", [new CertificationRequirement("required"), new("optional", Mandatory: false)],
            new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>> { ["optional"] = _ => Task.FromResult(Pass("optional")) }, Scope);
        report.Outcome.Should().Be(CertificationOutcome.Incomplete);
        report.Evidence.Single(x => x.Probe == "required").Outcome.Should().Be(CertificationOutcome.NotEvaluated);
    }

    [Fact]
    public async Task OptionalUnsupportedAndInapplicableRequirements_DoNotExpandTheCertifiedScope()
    {
        var report = await OfflineProviderCertification.RunAsync("required-only",
            [new CertificationRequirement("required"), new("unsupported", Mandatory: false), new("inapplicable", Applicable: false)],
            new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>
            {
                ["required"] = _ => Task.FromResult(Pass("required")),
                ["unsupported"] = _ => Task.FromResult(new CertificationEvidence("unsupported", CertificationOutcome.Unsupported, "not-integrated"))
            }, Scope);
        report.Outcome.Should().Be(CertificationOutcome.Passed);
        report.Evidence.Single(x => x.Probe == "unsupported").Outcome.Should().Be(CertificationOutcome.Unsupported);
        report.Evidence.Single(x => x.Probe == "inapplicable").Outcome.Should().Be(CertificationOutcome.NotApplicable);
    }

    [Fact]
    public async Task InfrastructureAndContractFailures_RetainDifferentOutcomesWithoutExceptionText()
    {
        var probes = new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>
        {
            ["infrastructure"] = _ => throw new IOException("must-not-retain-sensitive-diagnostic"),
            ["contract"] = _ => throw new XunitException("must-not-retain-financial-body")
        };
        var report = await OfflineProviderCertification.RunAsync("failure-categories", ["infrastructure", "contract"], probes);
        report.Outcome.Should().Be(CertificationOutcome.Failed);
        report.Evidence[0].Outcome.Should().Be(CertificationOutcome.InfrastructureFailure);
        report.Evidence[1].Outcome.Should().Be(CertificationOutcome.Failed);
        JsonSerializer.Serialize(report).Should().NotContain("must-not-retain");
    }

    [Fact]
    public async Task CallerCancellation_DoesNotRunOrPassRemainingRequirements()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var ran = false;
        var result = await OfflineProviderCertification.RunAsync("cancelled", ["required"],
            new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>
            {
                ["required"] = _ => { ran = true; return Task.FromResult(Pass("required")); }
            }, stop.Token);
        ran.Should().BeFalse();
        result.Outcome.Should().Be(CertificationOutcome.Cancelled);
    }

    [Fact]
    public async Task WrongProbeIdentity_IsInfrastructureFailure()
    {
        var result = await OfflineProviderCertification.RunAsync("identity", ["required"],
            new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>
            { ["required"] = _ => Task.FromResult(Pass("another")) });
        result.Outcome.Should().Be(CertificationOutcome.InfrastructureFailure);
        result.Evidence.Single().Code.Should().Be("invalid-probe-result");
    }

    [Fact]
    public async Task SyntheticExecution_CannotDeclareLiveConnectivityEvidence()
    {
        Func<Task> execute = () => OfflineProviderCertification.RunAsync("live", [new CertificationRequirement("required")],
            new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>(),
            Scope with { EvidenceKind = CertificationEvidenceKind.LiveConnectivity });
        await execute.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void ChangedConnectorAdapterSchemaFeedOrCatalog_InvalidatesPreviousScope()
    {
        var current = Scope with { ConnectorRevision = new string('b', 64), ValidThroughUtc = Scope.SimulationClock.AddDays(1) };
        current.IsCurrentFor(current, Scope.SimulationClock).Should().BeTrue();
        foreach (var changed in new[]
        {
            current with { ConnectorRevision = new string('d', 64) }, current with { AdapterVersion = new string('e', 40) },
            current with { SourceSchema = "schema-v2" }, current with { Feed = "indicative" },
            current with { CatalogVersion = "catalog-v3" }, current with { Seed = 12 }
        })
            current.IsCurrentFor(changed, Scope.SimulationClock).Should().BeFalse();
        current.IsCurrentFor(current, Scope.SimulationClock.AddDays(2)).Should().BeFalse();
    }

    [Fact]
    public void AggregateScope_UsesLatestScenarioAnchorAndCommonSeedWithoutChangingTheReferences()
    {
        var earlier = new CertificationScenarioReference("earlier", 1, Fixture, 421,
            new DateTimeOffset(2026, 3, 3, 15, 30, 0, TimeSpan.Zero));
        var later = new CertificationScenarioReference("later", 1, new string('b', 64), 421,
            new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero));
        CertificationEvidence Group(params CertificationScenarioReference[] references) => new("group",
            CertificationOutcome.Passed, "verified", CertificationReportStore.ScenarioGroupDigest(references), Scenarios: references);
        var evidence = new[] { Pass("single") with { Scenario = earlier }, Group(earlier, later) };
        var scope = AggregateProviderCertificationTests.WithScenarioContext(Scope, evidence);
        scope.SimulationClock.Should().Be(new DateTimeOffset(2026, 3, 4, 0, 0, 0, TimeSpan.Zero));
        scope.Seed.Should().Be(421UL);
        evidence[0].Scenario!.ClockUtc.Should().Be(new DateTimeOffset(2026, 3, 3, 15, 30, 0, TimeSpan.Zero));

        var mixed = AggregateProviderCertificationTests.WithScenarioContext(Scope, [Group(earlier, later with { Seed = 7 })]);
        mixed.Seed.Should().Be(0UL, "mixed worlds retain their individual seeds instead of inventing a common one");
        AggregateProviderCertificationTests.WithScenarioContext(Scope, [Pass("independent")]).Should().Be(Scope);
    }

    [Fact]
    public void Scope_RecordsThePinnedLoadedFrameworkAndItsBuildIdentity()
    {
        // Independent identity from the pinned package's metadata; stale restored assets must
        // not inherit the configured package version merely because the checkout is clean.
        var versions = Scope.DependencyVersions!;
        versions["WireMock.Net.Minimal"].Should().Be("2.36.0");
        versions["WireMock.Net.Minimal.BuildMetadata"].Should().Be("1b7d8c6893d2b9be42c4215dffb704e8fe0b9bc5");
        var different = Scope with
        {
            DependencyVersions = new Dictionary<string, string>(versions)
            { ["WireMock.Net.Minimal"] = "2.35.0" }
        };
        Scope.IsCurrentFor(different, Scope.SimulationClock).Should().BeFalse();
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("enum")]
    [InlineData("scope")]
    [InlineData("outcome")]
    [InlineData("unknown")]
    [InlineData("missing-outcome")]
    public void RehashedPacket_WithInvalidSemantics_IsRejected(string defect)
    {
        InDirectory(directory =>
        {
            var original = CertificationReportStore.Write(directory, Revision, Report());
            var json = JsonNode.Parse(File.ReadAllText(original))!;
            switch (defect)
            {
                case "schema":
                    json["SchemaVersion"] = 999;
                    break;
                case "enum":
                    json["Report"]!["Evidence"]![0]!["Outcome"] = "Invented";
                    break;
                case "scope":
                    json["Report"]!["Scope"] = null;
                    break;
                case "outcome":
                    json["Report"]!["Outcome"] = "Failed";
                    break;
                case "unknown":
                    json["UnapprovedPayload"] = "synthetic-sensitive-string";
                    break;
                case "missing-outcome":
                    json["Report"]!["Evidence"]![0]!.AsObject().Remove("Outcome");
                    break;
            }
            var bytes = Encoding.UTF8.GetBytes(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            var path = Path.Combine(directory, CertificationReportStore.Digest(bytes) + ".json");
            File.WriteAllBytes(path, bytes);
            Action read = () => CertificationReportStore.ReadVerified(path);
            read.Should().Throw<InvalidDataException>();
        });
    }

    [Fact]
    public void RealRunTimings_DoNotChangeStableFinancialResultIdentity()
    {
        InDirectory(directory =>
        {
            var start = Scope.SimulationClock;
            var report = Report() with { Execution = new(start, start.AddSeconds(1), 1000, [new("required", 1000)]) };
            var first = CertificationReportStore.Write(directory, Revision, report);
            var second = CertificationReportStore.Write(directory, Revision, report with
            { Execution = new(start.AddMinutes(1), start.AddMinutes(1).AddSeconds(2), 2000, [new("required", 2000)]) });
            first.Should().NotBe(second);
            CertificationReportStore.ReadVerified(first).ResultDigest.Should().Be(CertificationReportStore.ReadVerified(second).ResultDigest);
        });
    }

    [Fact]
    public void RetainedArtifacts_MustResolveAndRemainUnchanged()
    {
        InDirectory(directory =>
        {
            var artifact = CertificationReportStore.WriteArtifact(directory, "connector-revision", Encoding.UTF8.GetBytes("{\"synthetic\":true}"));
            var report = Report() with
            {
                Evidence = [Pass("required") with { ConnectorRevision = "sha256:" + Fixture, Artifacts = [artifact] }],
                Scope = Scope with { ConnectorRevision = "sha256:" + Fixture }
            };
            var path = CertificationReportStore.Write(directory, Revision, report);
            CertificationReportStore.ReadVerified(path).Report.Evidence.Single().Artifacts.Should().ContainSingle();
            CertificationReportStore.ReadVerified(path).Report.Evidence.Single().ConnectorRevision.Should().Be("sha256:" + Fixture);
            File.WriteAllText(Path.Combine(directory, artifact.RelativePath), "{}");
            Action read = () => CertificationReportStore.ReadVerified(path);
            read.Should().Throw<InvalidDataException>();
        });
    }

    [Fact]
    public void PassingEvidence_WithoutFixtureIdentity_CannotBeRetained()
    {
        InDirectory(directory =>
        {
            var report = Report() with { Evidence = [Pass("required") with { ScenarioDigest = null }] };
            Action write = () => CertificationReportStore.Write(directory, Revision, report);
            write.Should().Throw<InvalidDataException>();
        });
    }

    private static void InDirectory(Action<string> action)
    {
        var directory = Path.Combine(Path.GetTempPath(), "meridian-certification-integrity", Guid.NewGuid().ToString("N"));
        try
        { Directory.CreateDirectory(directory); action(directory); }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
