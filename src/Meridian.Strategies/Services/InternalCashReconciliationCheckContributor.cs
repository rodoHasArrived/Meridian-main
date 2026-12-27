using Meridian.FSharp.Ledger;
using static Meridian.Strategies.Services.ReconciliationCheckInputs;

namespace Meridian.Strategies.Services;

internal sealed class InternalCashReconciliationCheckContributor : IReconciliationCheckContributor
{
    public string ContributorId => "internal-cash";
    public int Order => 300;

    public IReadOnlyList<ReconciliationCheck> Project(ReconciliationNormalizedInputs inputs)
        => DescribeRetainedChecks(BuildInternalCashChecks(inputs.InternalCashMovements, inputs.Ledger));

    private static IReadOnlyList<PortfolioLedgerCheckDto> BuildInternalCashChecks(
        IReadOnlyList<ReconciliationCashMovementInput> internalCashMovements,
        ReconciliationLedgerInput? ledger)
    {
        ArgumentNullException.ThrowIfNull(internalCashMovements);

        if (internalCashMovements.Count == 0)
        {
            return Array.Empty<PortfolioLedgerCheckDto>();
        }

        var activeCashMovements = internalCashMovements.Where(static t => !t.IsVoided).ToArray();
        var hasCashData = activeCashMovements.Length > 0;
        var cashNetAmount = activeCashMovements.Sum(static t => t.Amount);

        var hasLedgerData = ledger is not null;
        var ledgerCash = ledger?.TrialBalance
            .Where(static l => string.Equals(l.AccountName, "Cash", StringComparison.OrdinalIgnoreCase))
            .Sum(static l => l.Balance) ?? 0m;

        if (!hasCashData && !hasLedgerData)
        {
            return Array.Empty<PortfolioLedgerCheckDto>();
        }

        if (hasCashData && hasLedgerData)
        {
            if (ledger!.BalanceComparisonUnavailableReason is not null)
                return
                [
                    CreateCoverageCheck("bank-net-vs-ledger-cash", "Bank cash population coverage", true, false,
                        null, ledger.AsOf, "bank", "account-stock-population", string.Empty, expectedSource: "bank")
                ];
            return
            [
                CreateAmountCheck(
                    "bank-net-vs-ledger-cash",
                    "Bank net transactions vs ledger cash",
                    cashNetAmount,
                    ledgerCash,
                    null,
                    ledger!.AsOf,
                    expectedSource: "bank",
                    actualSource: "ledger")
            ];
        }

        if (hasCashData)
        {
            return
            [
                CreateCoverageCheck(
                    "bank-ledger-coverage-missing",
                    "Ledger coverage for bank transactions",
                    expectedPresent: true,
                    actualPresent: false,
                    null, null,
                    categoryHint: "bank",
                    missingSourceHint: "ledger",
                    actualKind: "ledger")
            ];
        }

        return
        [
            CreateCoverageCheck(
                "bank-coverage-missing",
                "Bank transaction coverage for ledger",
                expectedPresent: false,
                actualPresent: true,
                null, ledger!.AsOf,
                categoryHint: "bank",
                missingSourceHint: "bank",
                actualKind: "ledger")
        ];
    }
}
