using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Reconciliation;

namespace Meridian.Ui.Tests.Services;

public sealed class CaseworkActionAvailabilityTests
{
    private static readonly ReconciliationPermittedCommandDto[] Published =
    [
        new("Assign", true, null),
        new("Waive", true, null),
        new("SignOff", false, "Only resolved cases can be signed off."),
        new("Reopen", false, null)
    ];

    [Fact]
    public void Evaluate_WithoutPublishedPermissions_OffersNothing()
    {
        var decision = CaseworkActionAvailability.Evaluate(null, "Assign", missingInput: null);

        decision.Enabled.Should().BeFalse("a case the server published no permissions for is not assumed allowed");
        decision.Reason.Should().Be(CaseworkActionAvailability.NotPublished);
    }

    [Fact]
    public void Evaluate_ServerRefusalWinsOverACompleteForm_AndKeepsTheServersWords()
    {
        CaseworkActionAvailability.Evaluate(Published, "SignOff", null)
            .Should().Be(new CaseworkActionDecision("SignOff", false, "Only resolved cases can be signed off."));
        CaseworkActionAvailability.Evaluate(Published, "Reopen", null).Reason.Should().Be("Reopen is not permitted for this case.");
        CaseworkActionAvailability.Evaluate(Published, "Supersede", null).Reason.Should().Be("The server does not offer Supersede for this case.");
    }

    [Fact]
    public void Evaluate_PermittedAction_StillNeedsTheForm()
    {
        CaseworkActionAvailability.Evaluate(Published, "Assign", "Enter an assignee.")
            .Should().Be(new CaseworkActionDecision("Assign", false, "Enter an assignee."));
        CaseworkActionAvailability.Evaluate(Published, "Assign", "  ").Enabled.Should().BeTrue();
    }

    [Fact]
    public void Describe_ListsOnlyUnavailableDecisions_WithReadableNames()
    {
        var text = CaseworkActionAvailability.Describe(
        [
            new("Assign", true, string.Empty),
            new("SignOff", false, "Only resolved cases can be signed off."),
            new("Waive", false, "Enter a reason.")
        ]);

        text.Should().Be($"Sign-off: Only resolved cases can be signed off.{Environment.NewLine}Waive: Enter a reason.");
        CaseworkActionAvailability.Describe([new("Assign", true, string.Empty)]).Should().Be("Every casework decision shown is available.");
    }

    [Fact]
    public void Compare_ReportsOnlyChangedFields_AndShowsMissingValuesAsNotRecorded()
    {
        var before = new CaseworkCaseSnapshot("break-1", "Open", "Open", null, 3, "Unset", "Unset", null, null);
        var after = before with { Status = "Resolved", LifecycleState = "Resolved", Version = 4, ResolvedBy = "ops-1" };

        CaseworkChanges.Compare(before, after).Should().Equal(
            new CaseworkChange("Status", "Open", "Resolved"),
            new CaseworkChange("Lifecycle", "Open", "Resolved"),
            new CaseworkChange("Resolved by", CaseworkChanges.NotRecorded, "ops-1"),
            new CaseworkChange("Version", "3", "4"));
    }

    [Fact]
    public void Compare_RefusesToDiffDifferentCases()
    {
        var before = new CaseworkCaseSnapshot("break-1", "Open", "Open", null, 3, null, null, null, null);

        var act = () => CaseworkChanges.Compare(before, before with { BreakId = "break-2" });

        act.Should().Throw<InvalidOperationException>();
    }
}
