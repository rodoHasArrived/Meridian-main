using Meridian.Contracts.Ledger;
using Meridian.Wpf.ViewModels.Accounting;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// The desktop posting-candidate preview offers one input per economic component the rule posts and
/// reads blank as "not supplied", matching the browser Rules Studio dry run.
/// </summary>
public sealed class AccountingConfigureEconomicComponentInputTests
{
    private static readonly PostingRuleDto LoanPaymentRule = new(
        "posting.loan-payment",
        "Loan payment received",
        "LoanPaymentReceived",
        TemplateId: "generated",
        Formulas:
        [
            new AccountingRuleFormulaDto("cash-received", AccountingRuleFormulaKindDto.SourceAmount, 0m),
            new AccountingRuleFormulaDto(AccountingEconomicComponents.Interest, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
            new AccountingRuleFormulaDto(AccountingEconomicComponents.Principal, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
            // Declared but posted by no line, so it is not an input.
            new AccountingRuleFormulaDto(AccountingEconomicComponents.Fee, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
        ],
        GeneratedPostings:
        [
            new GeneratedPostingLineDto("cash", "assets/cash", AccountingTemplateLineSideDto.Debit, "cash-received", 0m),
            new GeneratedPostingLineDto("principal", "assets/loans", AccountingTemplateLineSideDto.Credit, AccountingEconomicComponents.Principal, 0m),
            new GeneratedPostingLineDto("interest", "income/interest", AccountingTemplateLineSideDto.Credit, AccountingEconomicComponents.Interest, 0m),
        ]);

    [Fact]
    public void Fields_ListOnlyComponentsTheRulePosts_InVocabularyOrder()
    {
        AccountingConfigureViewModel.EconomicComponentFields(LoanPaymentRule).Select(static field => field.ComponentId)
            .Should().Equal(AccountingEconomicComponents.Principal, AccountingEconomicComponents.Interest);
        AccountingConfigureViewModel.EconomicComponentFields(null).Should().BeEmpty();
        AccountingConfigureViewModel.EconomicComponentFields(LoanPaymentRule with { Formulas = [], GeneratedPostings = [] })
            .Should().BeEmpty();
    }

    [Fact]
    public void Parse_TreatsBlankAsNotSupplied_AndKeepsExplicitZero()
    {
        var rows = new[]
        {
            new EconomicComponentInputRow(AccountingEconomicComponents.Principal, "Principal", "") { Value = "1000" },
            new EconomicComponentInputRow(AccountingEconomicComponents.Interest, "Interest", "") { Value = "  " },
            new EconomicComponentInputRow(AccountingEconomicComponents.AccruedInterest, "Accrued interest", "") { Value = "0" },
        };

        AccountingConfigureViewModel.TryParseEconomicComponentInputs(rows, out var components, out var error).Should().BeTrue();

        error.Should().BeNull();
        components.Should().BeEquivalentTo(new Dictionary<string, decimal>
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        });
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    public void Parse_RefusesNegativeOrNonNumericAmounts(string value)
    {
        var rows = new[] { new EconomicComponentInputRow(AccountingEconomicComponents.Interest, "Interest", "") { Value = value } };

        AccountingConfigureViewModel.TryParseEconomicComponentInputs(rows, out var components, out var error).Should().BeFalse();

        components.Should().BeNull();
        error.Should().Contain("Interest");
    }

    [Fact]
    public void Parse_WithoutComponentInputs_SendsNoComponents()
    {
        AccountingConfigureViewModel.TryParseEconomicComponentInputs([], out var components, out _).Should().BeTrue();
        components.Should().BeNull();
    }
}
