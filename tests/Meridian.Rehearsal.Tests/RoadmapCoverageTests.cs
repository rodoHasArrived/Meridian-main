using FluentAssertions;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests;

public sealed class RoadmapCoverageTests
{
    [Fact]
    public void TheRegistryReaderCountsExitCriteriaPerItem()
    {
        var registry = RoadmapExitCriteria.Parse("""
            items:
              - id: W1-A-001
                title: A
                exit_criteria:
                  - First.
                  - "Second: quoted."
                source_modules:
                  - SRC-APP
              - id: W1-B-001
                status_note: >-
                  folded
                  text
                exit_criteria:
                  - Only.
                evidence:
                  - type: test
                    path: x
            """.Split('\n'));

        registry.Should().Equal(new Dictionary<string, int> { ["W1-A-001"] = 2, ["W1-B-001"] = 1 });
    }

    [Fact]
    public void AnUnknownItemOrCriterionIsAViolation()
    {
        var scenario = RehearsalRunnerTests.Scenario();

        RoadmapExitCriteria.Violations(scenario, new Dictionary<string, int> { ["W9-REHEARSAL-012"] = 3 })
            .Should().ContainSingle().Which.Should().Contain("has 3 exit criteria, not 4");
        RoadmapExitCriteria.Violations(scenario, new Dictionary<string, int>()).Should().HaveCount(3);
    }

    [Fact]
    public void EveryCommittedScenarioCitesRealItemsAndCriteria()
    {
        var registry = RoadmapExitCriteria.Load();
        registry.Should().ContainKey("W9-REHEARSAL-012");

        RehearsalScenarioLoader.LoadAll().SelectMany(s => RoadmapExitCriteria.Violations(s, registry)).Should().BeEmpty();
    }
}
