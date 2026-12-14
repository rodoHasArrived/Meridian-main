using System.Text.Json;
using FluentAssertions;
using Meridian.Rehearsal.Tests.Evidence;
using Meridian.Rehearsal.Tests.Runner;

namespace Meridian.Rehearsal.Tests;

public sealed class RehearsalEvidenceBundleWriterTests : IDisposable
{
    private static readonly RehearsalRunIdentity Identity = new("0123456789abcdef0123456789abcdef01234567", Dirty: false);
    private static readonly RehearsalEndState Verified = new(true, JsonDocument.Parse("""{ "isValid": true }""").RootElement, [new("artifact-b", "bb"), new("artifact-a", "aa")]);
    private readonly string _output = Directory.CreateTempSubdirectory("rehearsal-bundle").FullName;

    public void Dispose() => Directory.Delete(_output, recursive: true);

    private static Task<RehearsalRunResult> RunAsync(RehearsalRunnerTests.StubApi? api = null)
    {
        var scenario = RehearsalRunnerTests.Scenario();
        return RehearsalRunner.CreateDefault().RunAsync(RehearsalRunnerTests.Context(scenario, api ?? new()), CancellationToken.None);
    }

    [Fact]
    public async Task TheManifestBindsTheScenarioCommitFilesAndCoverage()
    {
        var manifest = await new RehearsalEvidenceBundleWriter().WriteAsync(await RunAsync(), Identity, Verified, _output, CancellationToken.None);

        manifest.Verdict.Should().Be(RehearsalEvidenceBundleWriter.VerdictPassed);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(manifest.ManifestPath));
        var root = json.RootElement;
        root.GetProperty("commit").GetString().Should().Be(Identity.Commit);
        root.GetProperty("evidenceLabel").GetString().Should().Be("synthetic-verified");
        root.GetProperty("scenarioId").GetString().Should().Be("three-steps");
        root.EnumerateObject().Select(p => p.Name).Should().BeInAscendingOrder(StringComparer.Ordinal);
        root.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString())
            .Should().Contain(["scenario.json", "summary.md", "steps/001-create.request.json", "steps/001-create.response.json", "steps/003-read.response.json"]);
        root.GetProperty("vaultArtifacts").EnumerateArray().Select(a => a.GetProperty("artifactId").GetString()).Should().Equal("artifact-a", "artifact-b");
        root.GetProperty("checkpoints").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "amount")
            .GetProperty("covers")[0].GetProperty("criteria").EnumerateArray().Select(c => c.GetInt32()).Should().Equal(2, 4);
        (await RehearsalEvidenceBundleWriter.VerifyAsync(manifest.Directory, CancellationToken.None)).Should().BeEmpty();
        (await File.ReadAllTextAsync(Path.Combine(manifest.Directory, "summary.md"))).Should().Contain("| W9-REHEARSAL-012 | 4 | amount | passed |");
    }

    [Fact]
    public async Task WritingTheSameRunTwiceGivesTheSameManifest()
    {
        var run = await RunAsync();
        var writer = new RehearsalEvidenceBundleWriter();

        var first = await writer.WriteAsync(run, Identity, Verified, _output, CancellationToken.None);
        var second = await writer.WriteAsync(run, Identity, Verified, _output, CancellationToken.None);

        second.ManifestSha256.Should().Be(first.ManifestSha256);
    }

    [Fact]
    public async Task AChangedFileIsDetected()
    {
        var manifest = await new RehearsalEvidenceBundleWriter().WriteAsync(await RunAsync(), Identity, Verified, _output, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(manifest.Directory, "steps", "003-read.response.json"), """{ "id": "thing-1", "total": "99.99" }""");

        var mismatches = await RehearsalEvidenceBundleWriter.VerifyAsync(manifest.Directory, CancellationToken.None);

        mismatches.Should().Equal("steps/003-read.response.json");
    }

    [Fact]
    public async Task AFailedCheckpointOrAnUnverifiedAuditChainGivesAFailedVerdict()
    {
        var writer = new RehearsalEvidenceBundleWriter();

        var failedCheckpoint = await writer.WriteAsync(await RunAsync(new() { Total = "0.00" }), Identity, Verified, _output, CancellationToken.None);
        failedCheckpoint.Verdict.Should().Be(RehearsalEvidenceBundleWriter.VerdictFailed);

        var brokenChain = await writer.WriteAsync(await RunAsync(), Identity, Verified with { LedgerAuditVerified = false }, _output, CancellationToken.None);
        brokenChain.Verdict.Should().Be(RehearsalEvidenceBundleWriter.VerdictFailed);
    }
}
