using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Consolidation;

public sealed class ConsolidationBookPolicyValidator(IAccountingPolicyService policies) : IConsolidationBookPolicyValidator
{
    public async Task ValidateAsync(string policyId, string policyVersion, CancellationToken ct = default)
    {
        if (!ConsolidationRuleVersions.IsDedicatedPolicy(policyId, policyVersion))
            throw new InvalidOperationException("Only the existing governed consolidation policy/version pairs authorize additional reporting books.");
        var policy = await policies.ResolvePolicyAsync(new(AccountingBasisKindDto.Primary,
            DateOnly.FromDateTime(DateTime.UtcNow), PolicyId: policyId, PolicyVersion: policyVersion), ct).ConfigureAwait(false);
        if (policy.PolicyId != policyId || policy.Version != policyVersion)
            throw new InvalidOperationException("The selected consolidation policy does not resolve exactly.");
        foreach (var id in ConsolidationRuleVersions.EliminatesIncome(policyVersion) ? new[] { ConsolidationService.RuleId, ConsolidationService.RevenueExpenseRuleId } : new[] { ConsolidationService.RuleId })
        {
            var rule = policy.RulePack?.Rules.SingleOrDefault(x => x.RuleId == id);
            if (rule is null || rule.TreatmentKind != AccountingTreatmentKindDto.ConsolidationElimination ||
                rule.RuleVersion != policyVersion || !rule.RequiresApproval || !rule.RequiresEvidence || rule.AllowsAutoPosting)
                throw new InvalidOperationException("Additional reporting books require the exact reviewed consolidation policy treatments with auto-posting disabled.");
        }
    }
}
