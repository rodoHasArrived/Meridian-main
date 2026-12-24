using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// The F# transition tables name states by token. A state added or renamed on the C# side must be
/// given its steps in the table, otherwise every transition from it is refused.
/// </summary>
public sealed class WorkflowTransitionVocabularyTests
{
    [Fact]
    public void JournalApprovalStates_MatchTheEnum() =>
        JournalApprovalTransitions.States.Should().BeEquivalentTo(Enum.GetNames<AutomatedJournalApprovalStatus>());

    [Fact]
    public void LedgerReportPackStates_MatchTheEnum() =>
        LedgerReportPackTransitions.States.Should().BeEquivalentTo(Enum.GetNames<LedgerReportPackLifecycleStatus>());

    [Fact]
    public void ReportPackWorkflowStates_MatchTheEnum() =>
        ReportPackWorkflowTransitions.States.Should().BeEquivalentTo(Enum.GetNames<ReportPackWorkflowStateDto>());

    [Fact]
    public void CorporateActionStatesAndTargets_MatchTheConstants()
    {
        var constants = typeof(CorporateActionCaseStates)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.IsLiteral)
            .Select(static field => (string)field.GetRawConstantValue()!)
            .ToArray();

        CorporateActionCaseTransitions.States.Should().BeEquivalentTo(constants);
        CorporateActionCaseTransitions.States
            .SelectMany(CorporateActionCaseTransitions.GetAllowedTargets)
            .Should().BeSubsetOf(constants)
            .And.NotContain(state => CorporateActionCaseStates.RequiresDownstreamAuthority(state));
    }
}
