using Meridian.FSharp.Ledger;
using static Meridian.Strategies.Services.ReconciliationCheckInputs;

namespace Meridian.Strategies.Services;

internal sealed class ExternalStatementReconciliationCheckContributor : IReconciliationCheckContributor
{
    public string ContributorId => "external-statement";
    public int Order => 400;

    public IReadOnlyList<ReconciliationCheck> Project(ReconciliationNormalizedInputs inputs)
        => DescribeRetainedChecks(BuildExternalStatementChecks(inputs.ExternalStatementRows, inputs.InternalCashMovements, inputs.AmountTolerance));

    private static IReadOnlyList<PortfolioLedgerCheckDto> BuildExternalStatementChecks(
        IReadOnlyList<ReconciliationExternalStatementInput> statementRows,
        IReadOnlyList<ReconciliationCashMovementInput> internalCashMovements,
        decimal amountTolerance)
    {
        ArgumentNullException.ThrowIfNull(statementRows);
        ArgumentNullException.ThrowIfNull(internalCashMovements);

        if (statementRows.Count == 0)
        {
            return Array.Empty<PortfolioLedgerCheckDto>();
        }

        var statementNet = statementRows.Sum(static row => row.Amount);
        var active = internalCashMovements.Where(static row => !row.IsVoided).ToArray();
        var internalNet = active.Sum(static row => row.Amount);
        var statementAsOf = statementRows.Max(static row => row.AsOf);
        var internalAsOf = active.Length == 0 ? null : active.Max(static row => row.AsOf);

        // With no cash rows, a nonzero statement still gives the retained 100% variance.
        // When the kernel could match against an empty sum, send an explicit coverage gap.
        if (active.Length == 0 && (statementNet == 0m || amountTolerance >= 1m))
        {
            return
            [
                CreateCoverageCheck("external-statement-vs-internal-cash",
                    "External statement net vs internal cash movements", true, false, statementAsOf, null,
                    "amount", "bank", "amount", expectedSource: "external-statement", actualSource: "bank")
            ];
        }

        return
        [
            CreateAmountCheck(
                "external-statement-vs-internal-cash",
                "External statement net vs internal cash movements",
                statementNet,
                internalNet,
                statementAsOf,
                internalAsOf,
                expectedSource: "external-statement",
                actualSource: "bank")
        ];
    }
}
