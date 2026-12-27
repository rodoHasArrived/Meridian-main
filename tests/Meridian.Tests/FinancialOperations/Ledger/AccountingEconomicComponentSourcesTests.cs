using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.FinancialOperations.Ledger;

/// <summary>
/// Economic components fed from existing calculations: the bond settlement receipt (acquisition) and the
/// coupon-recognition calculation (per-line roles). Expected amounts are written out from the receipt.
/// </summary>
public sealed class AccountingEconomicComponentSourcesTests
{
    // $100,000 face at 101.25 clean with 1.50 accrued per 100: clean 101,250, accrued 1,500, cash 102,750.
    private static BondSettlementConsiderationDto Receipt(decimal fees = 0m, decimal accrued = 1_500m)
        => new(Guid.NewGuid(), "USD", "bond-analytics-v1",
            new BondCalculationContext(DateTimeOffset.Parse("2026-05-29T00:00:00Z"), new DateOnly(2026, 6, 1)),
            BondYieldConvention.NominalPeriodic, 100_000m, 1m, 101.25m, accrued / 1_000m, 101_250m, accrued, fees,
            101_250m + accrued + fees, 101_250m + accrued + fees, "evidence-cash", "Assets:Cash", "Assets:PurchasedInterest",
            fees == 0m ? null : "Expenses:Fees", []);

    private static AssetLotMutationInstructionDto Acquire(BondSettlementConsiderationDto receipt, BondIncomeAcquisitionDto? income = null)
        => new(AssetLotMutationIntentDto.Acquire,
            new AssetAcquisitionLotDto(Guid.NewGuid(), "bond-lot", new DateOnly(2026, 6, 1), 1_000m, 101.25m, "Assets:Investment",
                100_000m, 1m, 100m, BondAmortizationMethod.StraightLine, SettlementConsideration: receipt)
            { BondIncome = income });

    [Fact]
    public void FromBondSettlement_SplitsTheReceiptIntoPrincipalAccruedInterestAndFees()
    {
        var derived = AccountingEconomicComponentSources.FromBondSettlement(Acquire(Receipt(fees: 25m)));

        derived.Should().NotBeNull();
        derived!.Value.Source.Should().Be("bond-settlement-consideration:bond-analytics-v1");
        derived.Value.Components.Should().BeEquivalentTo(new Dictionary<string, decimal>
        {
            [AccountingEconomicComponents.Principal] = 101_250m,
            [AccountingEconomicComponents.AccruedInterest] = 1_500m,
            [AccountingEconomicComponents.Fee] = 25m,
        });
        derived.Value.Components.Values.Sum().Should().Be(102_775m, "the parts must add up to the receipt's dirty consideration");
    }

    [Fact]
    public void FromBondSettlement_CapitalizedAcquisitionFeesBelongToPrincipal_NotToExpense()
    {
        // $40 of fees: $30 is an eligible direct acquisition cost (part of lot cost), $10 is expensed.
        var income = new BondIncomeAcquisitionDto(DateTimeOffset.Parse("2026-06-01T00:00:00Z"), 101_250m, 1_500m, 1m,
            [
                new BondIncomeFeeDto("broker-fee", 30m, BondIncomeFeeTreatment.EligibleDirectAcquisitionCost, null!),
                new BondIncomeFeeDto("venue-fee", 10m, BondIncomeFeeTreatment.Expense, null!),
            ], []);

        var derived = AccountingEconomicComponentSources.FromBondSettlement(Acquire(Receipt(fees: 40m), income))!.Value;

        derived.Components[AccountingEconomicComponents.Principal].Should().Be(101_280m);
        derived.Components[AccountingEconomicComponents.Fee].Should().Be(10m);
        derived.Components[AccountingEconomicComponents.AccruedInterest].Should().Be(1_500m);
    }

    [Fact]
    public void FromBondSettlement_IgnoresAcquisitionsWithoutAReceiptAndOtherIntents()
    {
        var withoutReceipt = new AssetLotMutationInstructionDto(AssetLotMutationIntentDto.Acquire,
            new AssetAcquisitionLotDto(Guid.NewGuid(), "lot", new DateOnly(2026, 6, 1), 10m, 100m, "Assets:Investment"));

        AccountingEconomicComponentSources.FromBondSettlement(withoutReceipt).Should().BeNull();
        AccountingEconomicComponentSources.FromBondSettlement(null).Should().BeNull();
    }

    [Theory]
    [InlineData("Income:CouponInterest", AccountingEconomicComponents.Interest)]
    [InlineData("Assets:CouponReceivable", AccountingEconomicComponents.AccruedInterest)]
    [InlineData("Liabilities:CouponPayable", AccountingEconomicComponents.AccruedInterest)]
    [InlineData("Assets:WithholdingTaxReceivable", AccountingEconomicComponents.WithholdingTax)]
    [InlineData("Expenses:CouponFees", AccountingEconomicComponents.Fee)]
    [InlineData("Assets:Cash", null)]
    public void ForCouponLine_NamesTheComponentFromTheBoundAccountRole(string accountPath, string? expected)
    {
        var coupon = CouponInstruction() with
        {
            AccountMappings = new BondCouponBookAccountsDto("Assets:CouponReceivable", "Liabilities:CouponPayable",
                "Income:CouponInterest", "Assets:Cash", "Assets:WithholdingTaxReceivable", "Expenses:CouponFees")
        };

        AccountingEconomicComponentSources.ForCouponLine(coupon, accountPath).Should().Be(expected);
    }

    [Fact]
    public void ForCouponLine_WithoutRetainedAccountRoles_DoesNotGuess()
        => AccountingEconomicComponentSources.ForCouponLine(CouponInstruction(), "Income:CouponInterest").Should().BeNull();

    // A settlement-backed acquisition rule that posts each part and pays the total in cash.
    [Fact]
    public async Task SettlementComponents_DriveAComponentRule_ToTheThreeLinesTheSettlementGuardRequires()
    {
        var (config, book) = await SettlementConfigurationAsync(componentRule: true);
        var derived = AccountingEconomicComponentSources.FromBondSettlement(Acquire(Receipt()))!.Value;

        var result = await config.DryRunPostingRuleAsync(SettlementDryRun(book, derived.Components) with { EconomicComponentSource = derived.Source });

        result.IsPostingBalanced.Should().BeTrue(string.Join("; ", result.ValidationIssues.Select(i => i.Code)));
        result.GeneratedPostingLines.Select(line => (line.AccountPath, line.Side, line.Amount, line.EconomicComponentId)).Should().Equal(
            ("Assets:Investment", AccountingTemplateLineSideDto.Debit, 101_250m, AccountingEconomicComponents.Principal),
            ("Assets:PurchasedInterest", AccountingTemplateLineSideDto.Debit, 1_500m, AccountingEconomicComponents.AccruedInterest),
            ("Assets:Cash", AccountingTemplateLineSideDto.Credit, 102_750m, (string?)null));
    }

    [Fact]
    public async Task SettlementComponents_ArePassedOverByAPreComponentRule_EvenWhenTheyWouldBeInvalid()
    {
        // An ex-coupon purchase has negative accrued interest; a rule that maps no components must keep
        // behaving exactly as before, with the settlement posting guard governing its journal.
        var (config, book) = await SettlementConfigurationAsync(componentRule: false);
        var derived = AccountingEconomicComponentSources.FromBondSettlement(Acquire(Receipt(accrued: -300m)))!.Value;

        var withSource = await config.DryRunPostingRuleAsync(SettlementDryRun(book, derived.Components) with { EconomicComponentSource = derived.Source });
        var withoutComponents = await config.DryRunPostingRuleAsync(SettlementDryRun(book, null));

        withSource.ValidationIssues.Should().NotContain(issue => issue.Code.StartsWith("rule-dry-run.economic-component"));
        withSource.GeneratedPostingLines.Should().Equal(withoutComponents.GeneratedPostingLines);
        withSource.IsPostingBalanced.Should().Be(withoutComponents.IsPostingBalanced);
    }

    [Fact]
    public async Task CallerSuppliedComponents_OnAPreComponentRule_AreStillUnmapped()
    {
        // The pass-over is reserved for server calculations; a client cannot set the source on the wire.
        var (config, book) = await SettlementConfigurationAsync(componentRule: false);
        var json = System.Text.Json.JsonSerializer.Serialize(
            SettlementDryRun(book, new Dictionary<string, decimal> { [AccountingEconomicComponents.Fee] = 25m }) with { EconomicComponentSource = "spoofed" },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var fromWire = System.Text.Json.JsonSerializer.Deserialize<RuleDryRunRequestDto>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        json.Should().NotContain("spoofed");
        fromWire.EconomicComponentSource.Should().BeNull();
        var result = await config.DryRunPostingRuleAsync(fromWire);
        result.ValidationIssues.Should().Contain(issue => issue.Code == "rule-dry-run.economic-component-unmapped");
    }

    [Fact]
    public async Task ComponentTotal_WithoutComponents_IsUnavailable()
    {
        var (config, book) = await SettlementConfigurationAsync(componentRule: true);

        var result = await config.DryRunPostingRuleAsync(SettlementDryRun(book, null));

        result.GeneratedPostingLines.Should().BeEmpty();
        result.ValidationIssues.Should().Contain(issue => issue.Code == "rule-dry-run.economic-component-total-unavailable");
    }

    private static RuleDryRunRequestDto SettlementDryRun(Guid book, IReadOnlyDictionary<string, decimal>? components)
        => new("fund-alpha", "BondPurchaseSettled", 101_250m, "USD", new DateOnly(2026, 6, 1), "controller@meridian.local", book,
            EconomicComponents: components);

    private static async Task<(AccountingConfigurationService Config, Guid Book)> SettlementConfigurationAsync(bool componentRule)
    {
        var book = Guid.NewGuid();
        var config = new AccountingConfigurationService(new InMemoryAccountingConfigurationStore(), new InMemoryAccountingActionAuditStore());
        foreach (var path in new[] { "Assets:Cash", "Assets:Investment", "Assets:PurchasedInterest" })
            await config.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest("fund-alpha",
                new ChartOfAccountsNodeDto(path, path, path, "Asset"), "controller@meridian.local", LedgerBookId: book));
        PostingRuleDto rule = componentRule
            ? new("posting.bond-settlement", "Bond settlement", "BondPurchaseSettled", "generated",
                EffectiveFrom: new DateOnly(2026, 1, 1), Priority: 100,
                Formulas:
                [
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.Principal, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.AccruedInterest, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.Fee, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                    new AccountingRuleFormulaDto("dirty-cash", AccountingRuleFormulaKindDto.EconomicComponentTotal, 0m),
                ],
                GeneratedPostings:
                [
                    new GeneratedPostingLineDto("clean", "Assets:Investment", AccountingTemplateLineSideDto.Debit, AccountingEconomicComponents.Principal, 0m),
                    new GeneratedPostingLineDto("interest", "Assets:PurchasedInterest", AccountingTemplateLineSideDto.Debit, AccountingEconomicComponents.AccruedInterest, 0m),
                    new GeneratedPostingLineDto("fees", "Assets:Investment", AccountingTemplateLineSideDto.Debit, AccountingEconomicComponents.Fee, 0m),
                    new GeneratedPostingLineDto("cash", "Assets:Cash", AccountingTemplateLineSideDto.Credit, "dirty-cash", 0m),
                ])
            : new("posting.bond-settlement", "Bond settlement (pre-component)", "BondPurchaseSettled", "generated",
                EffectiveFrom: new DateOnly(2026, 1, 1), Priority: 100,
                Formulas: [new AccountingRuleFormulaDto("clean", AccountingRuleFormulaKindDto.SourceAmount, 0m)],
                GeneratedPostings:
                [
                    new GeneratedPostingLineDto("clean", "Assets:Investment", AccountingTemplateLineSideDto.Debit, "clean", 0m),
                    new GeneratedPostingLineDto("cash", "Assets:Cash", AccountingTemplateLineSideDto.Credit, "clean", 0m),
                ]);
        await config.UpsertPostingRuleAsync(new UpsertPostingRuleRequest("fund-alpha", rule, "controller@meridian.local", LedgerBookId: book));
        return (config, book);
    }

    private static BondCouponRecognitionInstructionDto CouponInstruction()
        => new(BondCouponRecognitionCalculator.ModelVersion, null!, null!, null!, Guid.NewGuid(), null, 0m, 0m, 0m, [], [], []);
}
