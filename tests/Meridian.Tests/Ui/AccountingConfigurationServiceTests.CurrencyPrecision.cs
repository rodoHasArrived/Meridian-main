using FluentAssertions;
using Meridian.Contracts.Ledger;

namespace Meridian.Tests.Ui;

/// <summary>
/// Posting-rule formulas and allocations generate journal amounts, so they round to the line
/// currency's minor unit (whole yen) rather than to cents. The rule lines declare JPY explicitly:
/// <see cref="GeneratedPostingLineDto"/> defaults an omitted currency to USD (a retained contract
/// default, recorded as a known gap in docs/engineering/financial-numerical-contracts.md).
/// </summary>
public sealed partial class AccountingConfigurationServiceTests
{
    // Independent expectations: JPY 100,001 split 1:2 -> 100,001 / 3 = 33,333.67 -> JPY 33,334 for
    // the first slice; the second slice takes the residual 66,667. The slices still sum to 100,001.
    // Before, the first slice was 33,333.67 and the residual 66,667.33 (fractional yen).
    [Fact]
    public async Task Scenario_AccountingRulesStudio_JpyAllocationsRoundToWholeYenAndConserveTheLine()
    {
        var service = CreateService();
        await SeedBalancedConfigurationAsync(service);
        await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            FundProfileId: "fund-alpha",
            Rule: new PostingRuleDto(
                RuleId: "rule-interest-allocated-jpy",
                DisplayName: "Allocated JPY interest accrual",
                SourceEventType: "InterestAccrual",
                TemplateId: "",
                RuleVersion: "v1",
                EffectiveFrom: new DateOnly(2026, 1, 1),
                Priority: 250,
                Scope: new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master"),
                Formulas:
                [
                    new AccountingRuleFormulaDto("source-amount", AccountingRuleFormulaKindDto.SourceAmount, 0m)
                ],
                Allocations:
                [
                    new AllocationRuleDto("allocation-lp-1", AllocationRuleBasisDto.FixedPercent, 1m,
                        new LedgerDimensionSetDto(InvestorId: "investor-lp-1")),
                    new AllocationRuleDto("allocation-lp-2", AllocationRuleBasisDto.FixedPercent, 2m,
                        new LedgerDimensionSetDto(InvestorId: "investor-lp-2"))
                ],
                GeneratedPostings:
                [
                    new GeneratedPostingLineDto("debit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Debit, "source-amount", 0m, "JPY"),
                    new GeneratedPostingLineDto("credit-income", "Income:Interest", AccountingTemplateLineSideDto.Credit, "source-amount", 0m, "JPY")
                ]),
            Actor: "controller"));

        var result = await service.DryRunPostingRuleAsync(new RuleDryRunRequestDto(
            FundProfileId: "fund-alpha",
            SourceEventType: "InterestAccrual",
            EventAmount: 100_001m,
            Currency: "JPY",
            EffectiveDate: new DateOnly(2026, 6, 30),
            Actor: "controller",
            Dimensions: new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master")));

        result.SelectedRuleId.Should().Be("rule-interest-allocated-jpy");
        result.GeneratedPostingLines.Should().HaveCount(4);
        result.GeneratedPostingLines.Should().OnlyContain(line => line.Currency == "JPY" && decimal.Truncate(line.Amount) == line.Amount,
            "a yen journal line cannot carry fractional yen");
        result.GeneratedPostingLines.Single(line => line.LineId == "debit-cash:allocation-lp-1").Amount.Should().Be(33_334m);
        result.GeneratedPostingLines.Single(line => line.LineId == "debit-cash:allocation-lp-2").Amount.Should().Be(66_667m);
        result.GeneratedPostingLines.Where(line => line.Side == AccountingTemplateLineSideDto.Debit).Sum(line => line.Amount)
            .Should().Be(100_001m);
        result.GeneratedPostingLines.Where(line => line.Side == AccountingTemplateLineSideDto.Credit).Sum(line => line.Amount)
            .Should().Be(100_001m);
        result.IsPostingBalanced.Should().BeTrue();
    }

    // Independent expectation: 15% of JPY 10,001 is 1,500.15 -> JPY 1,500 (was posted as 1,500.15).
    [Fact]
    public async Task Scenario_AccountingRulesStudio_JpyPercentageFormulaRoundsToWholeYen()
    {
        var service = CreateService();
        await SeedBalancedConfigurationAsync(service);
        await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            FundProfileId: "fund-alpha",
            Rule: new PostingRuleDto(
                RuleId: "rule-fee-jpy",
                DisplayName: "JPY percentage fee",
                SourceEventType: "InterestAccrual",
                TemplateId: "",
                RuleVersion: "v1",
                EffectiveFrom: new DateOnly(2026, 1, 1),
                Priority: 250,
                Scope: new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master"),
                Formulas:
                [
                    new AccountingRuleFormulaDto("fee-15pct", AccountingRuleFormulaKindDto.PercentageOfSourceAmount, 0.15m)
                ],
                Allocations: [],
                GeneratedPostings:
                [
                    new GeneratedPostingLineDto("debit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Debit, "fee-15pct", 0m, "JPY"),
                    new GeneratedPostingLineDto("credit-income", "Income:Interest", AccountingTemplateLineSideDto.Credit, "fee-15pct", 0m, "JPY")
                ]),
            Actor: "controller"));

        var result = await service.DryRunPostingRuleAsync(new RuleDryRunRequestDto(
            FundProfileId: "fund-alpha",
            SourceEventType: "InterestAccrual",
            EventAmount: 10_001m,
            Currency: "JPY",
            EffectiveDate: new DateOnly(2026, 6, 30),
            Actor: "controller",
            Dimensions: new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master")));

        result.SelectedRuleId.Should().Be("rule-fee-jpy");
        result.GeneratedPostingLines.Should().HaveCount(2).And.OnlyContain(line => line.Amount == 1_500m && line.Currency == "JPY");
    }
}
