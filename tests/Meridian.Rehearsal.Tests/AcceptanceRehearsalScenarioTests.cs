using FluentAssertions;
using Meridian.Rehearsal.Tests.Evidence;
using Meridian.Rehearsal.Tests.Hosting;
using Meridian.Rehearsal.Tests.Runner;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests;

/// <summary>Runs every committed scenario end to end on PostgreSQL and retains its evidence bundle.</summary>
[Trait("Category", "Integration")]
public sealed class AcceptanceRehearsalScenarioTests
{
    public static TheoryData<string> Scenarios => RehearsalScenarioLoader.ScenarioIds();

    [RehearsalDatabaseTheory]
    [MemberData(nameof(Scenarios))]
    public async Task ScenarioPassesAndRetainsAVerifiableBundle(string scenarioId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var scenario = RehearsalScenarioLoader.Load(scenarioId);

        var (result, endState) = await RehearsalSession.RunAsync(scenario, timeout.Token);
        var manifest = await new RehearsalEvidenceBundleWriter().WriteAsync(
            result, RehearsalSession.Identity(), endState, RehearsalSession.OutputDirectory(), timeout.Token);

        result.Failures.Should().BeEmpty($"scenario '{scenarioId}' must pass; bundle at {manifest.Directory}");
        endState.LedgerAuditVerified.Should().BeTrue("the ledger audit chain must verify after the run");
        manifest.Verdict.Should().Be(RehearsalEvidenceBundleWriter.VerdictPassed);
        (await RehearsalEvidenceBundleWriter.VerifyAsync(manifest.Directory, timeout.Token)).Should().BeEmpty();
    }

    [RehearsalDatabaseTheory]
    [MemberData(nameof(Scenarios))]
    public async Task TwoRunsGiveTheSameCheckpointResults(string scenarioId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var scenario = RehearsalScenarioLoader.Load(scenarioId);

        var (first, _) = await RehearsalSession.RunAsync(scenario, timeout.Token);
        var (second, _) = await RehearsalSession.RunAsync(scenario, timeout.Token);

        RehearsalRunnerTests.Comparable(second).Should().Equal(RehearsalRunnerTests.Comparable(first));
    }
}
