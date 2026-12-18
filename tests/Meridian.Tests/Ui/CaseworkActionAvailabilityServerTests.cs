using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Ui.Services.Services.Reconciliation;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The desktop's casework gate fed with the permissions the server actually publishes, so the
/// operator sees the server's own refusal text rather than a client-side guess from lifecycle state.
/// </summary>
public sealed class CaseworkActionAvailabilityServerTests
{
    [Fact]
    public void OpenCase_SignOffIsRefusedWithTheServersReason_EvenWhenTheFormIsComplete()
    {
        var open = Item(ReconciliationBreakQueueStatus.Open) with { LifecycleState = ReconciliationCaseLifecycleState.Open };
        var permitted = ReconciliationBreakQueueRepository.GetPermittedCommands(open, "bob", canMutate: true, humanOperator: true, privileged: false);

        var signOff = CaseworkActionAvailability.Evaluate(permitted, "SignOff", missingInput: null);
        var waive = CaseworkActionAvailability.Evaluate(permitted, "Waive", missingInput: null);

        signOff.Enabled.Should().BeFalse();
        signOff.Reason.Should().Be("Only resolved cases can be signed off.");
        waive.Enabled.Should().BeTrue("an open case may be waived once the form is complete");
    }

    [Fact]
    public void ResolverWithoutPrivilege_IsToldToAskAnotherOperator()
    {
        var resolved = Item(ReconciliationBreakQueueStatus.Resolved) with
        {
            LifecycleState = ReconciliationCaseLifecycleState.Resolved,
            ResolvedBy = "alice"
        };

        var asResolver = CaseworkActionAvailability.Evaluate(
            ReconciliationBreakQueueRepository.GetPermittedCommands(resolved, "alice", true, true, privileged: false), "SignOff", null);
        var asOther = CaseworkActionAvailability.Evaluate(
            ReconciliationBreakQueueRepository.GetPermittedCommands(resolved, "bob", true, true, privileged: false), "SignOff", null);

        asResolver.Enabled.Should().BeFalse();
        asResolver.Reason.Should().Be("You resolved this case. Ask another operator to sign it off.");
        asOther.Enabled.Should().BeTrue();
    }

    [Fact]
    public void UserWithoutMutationPermission_SeesThePermissionReasonForEveryDecision()
    {
        var open = Item(ReconciliationBreakQueueStatus.Open);
        var permitted = ReconciliationBreakQueueRepository.GetPermittedCommands(open, "viewer", canMutate: false, humanOperator: true, privileged: false);

        foreach (var action in new[] { "Assign", "Waive", "Supersede", "SignOff", "Reopen" })
        {
            var decision = CaseworkActionAvailability.Evaluate(permitted, action, null);
            decision.Enabled.Should().BeFalse();
            decision.Reason.Should().Contain("permission");
        }
    }

    private static ReconciliationBreakQueueItem Item(ReconciliationBreakQueueStatus status)
    {
        var detected = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
        return new ReconciliationBreakQueueItem(
            BreakId: "break-1",
            RunId: "run-1",
            StrategyName: "strat",
            Category: ReconciliationBreakCategory.CashMismatch,
            Status: status,
            Variance: 10m,
            Reason: "variance",
            AssignedTo: null,
            DetectedAt: detected,
            LastUpdatedAt: detected,
            SignoffStatus: "pending");
    }
}
