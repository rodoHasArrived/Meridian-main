using System.Text.Json;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger;
using Meridian.Instruments.FixedIncome;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

internal sealed partial class AssetBondValuationFixture
{
    private async Task<BondCouponRecognitionPreviewDto> PrepareNativeCouponAsync(
        LedgerTaxLotRecord lot, SecurityProjectionRecord security, CancellationToken ct)
    {
        // This is the historical preparation view before the synthetic coupon journal was
        // posted. Valuation uses the separate current authority, including adversarial rows.
        var preparationLedger = Substitute.For<ILedgerJournalStore>();
        preparationLedger.GetLedgerBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(BookRecord());
        preparationLedger.GetPeriodAsync(PeriodId, Arg.Any<CancellationToken>()).Returns(Period);
        preparationLedger.GetTaxLotsByIdsAsync(BookId, Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<LedgerTaxLotRecord>)[lot]);
        preparationLedger.ListOpenTaxLotsByAssetScopeAsync(BookId, SecurityId, PositionId,
                Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns((IReadOnlyList<LedgerTaxLotRecord>)[lot]);
        preparationLedger.GetAtomicTaxLotPostingAsync(BirthBatchId, Arg.Any<CancellationToken>()).Returns(Birth);
        preparationLedger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<LedgerJournalEntryRecord>)[Birth.Journal]);
        Positions.GetBookPositionAsync(PositionId, Arg.Any<CancellationToken>())
            .Returns(_ => Snapshot.BookPositions.Single());
        var securityStore = Substitute.For<ISecurityMasterStore>();
        securityStore.GetProjectionAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        var policies = Substitute.For<IAccountingPolicyService>();
        var incomePolicy = new BondIncomePolicyDto(BondIncomeCalculator.ModelVersion,
            BondIncomeFloaterPolicy.AcquisitionIndex, false, false, false)
        { AccrualPolicyVersion = BondIncomeCalculator.SeparatedAccrualPolicyVersion };
        var accountPaths = new BondCouponBookAccountsDto("Assets:CouponReceivable", "Liabilities:CouponPayable",
            "Income:Coupons", "Assets:Cash", "Assets:CouponTax", "Expenses:CouponFees");
        var rules = JsonSerializer.Serialize(new
        {
            bondIncome = incomePolicy,
            bondCouponRecognition = new
            { modelVersion = BondCouponRecognitionCalculator.ModelVersion, accounts = accountPaths }
        });
        policies.ResolvePolicyAsync(Arg.Any<AccountingPolicyQuery>(), Arg.Any<CancellationToken>())
            .Returns(new AccountingPolicyDto(Book.AccountingPolicyId, Book.AccountingBasis,
                Book.AccountingPolicyVersion, "Synthetic adopted policy", new(2025, 1, 1), null,
                false, rules, Book.CreatedAt));
        var configuration = Substitute.For<IAccountingConfigurationService>();
        configuration.GetWorkspaceAsync(FundId, BookId, Arg.Any<CancellationToken>(), Tenant, Company)
            .Returns(new AccountingConfigurationWorkspaceDto(FundId, BookId, default, "synthetic-chart-v1", AsOf, [Book],
                [new("coupon-receivable", accountPaths.Receivable, AccruedLedgerName, "Asset"),
                 new("coupon-payable", accountPaths.Payable, "Coupon Payable", "Liability"),
                 new("coupon-income", accountPaths.Income, LedgerAccounts.CouponIncome.Name, "Revenue"),
                 new("cash", accountPaths.Cash, "Cash", "Asset"),
                 new("coupon-tax", accountPaths.Tax, "Coupon Tax", "Asset"),
                 new("coupon-fees", accountPaths.Fees, "Coupon Fees", "Expense")], [], [], [], []));
        var monitoring = Substitute.For<IBondMonitoringService>();
        monitoring.GetHistoryAsync(AccountingScope, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<BondMonitoringSnapshotDto>());
        var income = new BondIncomeService(preparationLedger, Positions, securityStore, policies,
            new BondWorkflowService(Securities), IncomeEvidence);
        var coupon = new BondCouponRecognitionService(income, Substitute.For<IBondCouponRecognitionStore>(),
            preparationLedger, Positions, policies, configuration, monitoring, preparationEvidence: IncomeEvidence);
        return await coupon.PreviewAsync(AccountingScope,
            new("synthetic-current-period-coupon", LotId, PeriodId, Date, AsOf, []), ct);
    }
}
