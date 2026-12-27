using Meridian.Strategies.Services;

namespace Meridian.Tests.Strategies;

/// <summary>An explicit bank participant with an ID that conveys no classification or source.</summary>
internal sealed class SyntheticBankCheck(string checkId = "sweep-difference", ReconciliationCheckScope scope = ReconciliationCheckScope.Bank) : IReconciliationCheckContributor
{
    public string ContributorId => "fixture-source";
    public int Order => 350;

    public IReadOnlyList<ReconciliationCheck> Project(ReconciliationNormalizedInputs inputs) =>
    [
        new(ReconciliationCheckInputs.CreateAmountCheck(
            checkId, "Settlement sweep", 100m, 60m, null, null, "bank", "ledger"),
            new ReconciliationCheckMetadata(scope, CashClassification: true))
    ];
}
