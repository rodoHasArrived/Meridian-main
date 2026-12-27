using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Posting-rule scope applicability across every ledger dimension. Expected journals are stated by
/// hand from the synthetic fixture (a cash-settled purchase: debit investments, credit cash, for the
/// settlement amount), never derived from the dry run under test.
/// </summary>
public sealed partial class AccountingConfigurationServiceTests
{
    private const string PurchaseSourceEvent = "SecurityPurchaseSettlement";
    private static readonly DateOnly PurchaseDate = new(2026, 6, 30);

    [Fact]
    public async Task RuleScope_PortfolioScopedRule_PostsOnlyItsPortfolioAndNeverStampsItOnAnotherEvent()
    {
        var service = CreateService();
        await SeedPurchaseChartAsync(service);
        await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            FundProfileId: "fund-alpha",
            Rule: PurchaseRule("rule-purchase-portfolio-a", priority: 100,
                new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-a")),
            Actor: "controller"));

        var inScope = await DryRunPurchaseAsync(service, 10_000m, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-a"));
        var otherPortfolio = await DryRunPurchaseAsync(service, 10_000m, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-b"));
        var noPortfolio = await DryRunPurchaseAsync(service, 10_000m, new LedgerDimensionSetDto(FundId: "fund-alpha"));

        // Fixture A: debit investment 10,000 / credit cash 10,000, attributed to portfolio-a.
        inScope.SelectedRuleId.Should().Be("rule-purchase-portfolio-a");
        inScope.IsPostingBalanced.Should().BeTrue();
        inScope.GeneratedPostingLines.Should().HaveCount(2);
        inScope.GeneratedPostingLines.Should().ContainSingle(line =>
            line.AccountPath == "Assets:Investments" && line.Side == AccountingTemplateLineSideDto.Debit && line.Amount == 10_000m && line.Currency == "USD");
        inScope.GeneratedPostingLines.Should().ContainSingle(line =>
            line.AccountPath == "Assets:Cash" && line.Side == AccountingTemplateLineSideDto.Credit && line.Amount == 10_000m && line.Currency == "USD");
        inScope.GeneratedPostingLines.Should().OnlyContain(line => line.Dimensions!.PortfolioId == "portfolio-a");

        // Before the shared scope table, portfolio scope was not evaluated: the rule matched portfolio-b
        // and the event without a portfolio, and merged "portfolio-a" into their lines.
        foreach (var unmatched in new[] { otherPortfolio, noPortfolio })
        {
            unmatched.SelectedRuleId.Should().BeNull();
            unmatched.GeneratedPostingLines.Should().BeEmpty();
            unmatched.IsPostingBalanced.Should().BeFalse();
            unmatched.ValidationIssues.Should().Contain(issue =>
                issue.Code == "rule.no-candidate-match" && issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        }

        otherPortfolio.RuleMatches.Should().ContainSingle().Which.Explanations.Should().Contain(
            "Rule scope portfolioId 'portfolio-a' does not match event portfolioId 'portfolio-b'.");
        noPortfolio.RuleMatches.Should().ContainSingle().Which.Explanations.Should().Contain(
            "Rule scope portfolioId 'portfolio-a' requires an event portfolioId, but the event has none.");
    }

    [Fact]
    public async Task RuleScope_SamePriorityRulesForDifferentPortfoliosAreNotAConflict_ButSamePortfolioIs()
    {
        var service = CreateService();
        await SeedPurchaseChartAsync(service);
        await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            PurchaseRule("rule-purchase-portfolio-a", priority: 100, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-a")),
            "controller"));
        var disjoint = await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            PurchaseRule("rule-purchase-portfolio-b", priority: 100, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-b")),
            "controller"));

        // Previously portfolio was invisible to conflict detection, so these disjoint rules were
        // reported as a critical same-priority conflict that blocked activation.
        disjoint.ValidationIssues.Should().NotContain(issue => issue.Code == "posting-rule.priority-conflict");
        (await DryRunPurchaseAsync(service, 2_500m, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-b")))
            .SelectedRuleId.Should().Be("rule-purchase-portfolio-b");

        // Fixture D: two rules for the same portfolio at the same priority are ambiguous.
        var conflicting = await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            PurchaseRule("rule-purchase-portfolio-a-copy", priority: 100, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-a")),
            "controller"));
        conflicting.ValidationIssues.Should().Contain(issue =>
            issue.Code == "posting-rule.priority-conflict" && issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);

        var ambiguous = await DryRunPurchaseAsync(service, 2_500m, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-a"));
        ambiguous.SelectedRuleId.Should().BeNull();
        ambiguous.GeneratedPostingLines.Should().BeEmpty();
        ambiguous.ValidationIssues.Should().Contain(issue => issue.Code == "posting-rule.priority-conflict");
    }

    [Fact]
    public async Task RuleScope_BookScopedRuleMatchesItsOwnLedgerBookWithoutRepeatingTheBookOnEveryEvent()
    {
        // The WPF rule draft scopes a rule by BookId = the ledger book it is saved into. Posting
        // callers name the book through the dry run's LedgerBookId rather than a BookId dimension.
        var ledgerBookId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var otherBookId = Guid.Parse("44444444-4444-4444-8444-444444444444");
        var service = CreateService();
        await SeedPurchaseChartAsync(service, ledgerBookId);
        await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            PurchaseRule("rule-purchase-book", priority: 100,
                new LedgerDimensionSetDto(FundId: "fund-alpha", BookId: ledgerBookId.ToString("D"))),
            "controller",
            LedgerBookId: ledgerBookId));

        var ownBook = await DryRunPurchaseAsync(service, 1_000m, new LedgerDimensionSetDto(FundId: "fund-alpha"), ledgerBookId);
        var foreignBookDimension = await DryRunPurchaseAsync(service, 1_000m,
            new LedgerDimensionSetDto(FundId: "fund-alpha", BookId: otherBookId.ToString("D")), ledgerBookId);

        ownBook.SelectedRuleId.Should().Be("rule-purchase-book");
        ownBook.IsPostingBalanced.Should().BeTrue();
        ownBook.GeneratedPostingLines.Sum(static line => line.Side == AccountingTemplateLineSideDto.Debit ? line.Amount : 0m).Should().Be(1_000m);
        foreignBookDimension.SelectedRuleId.Should().BeNull();
        foreignBookDimension.GeneratedPostingLines.Should().BeEmpty();
    }

    [Fact]
    public async Task RuleCondition_NotEqualsOnAnAbsentFieldDoesNotMatch()
    {
        var service = CreateService();
        await SeedPurchaseChartAsync(service);
        await service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            PurchaseRule("rule-purchase-not-house", priority: 100, new LedgerDimensionSetDto(FundId: "fund-alpha")) with
            {
                Conditions = [new AccountingRuleConditionDto("not-house-portfolio", "portfolio", AccountingRuleConditionOperatorDto.NotEquals, "house")]
            },
            "controller"));

        var client = await DryRunPurchaseAsync(service, 500m, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "client-1"));
        var house = await DryRunPurchaseAsync(service, 500m, new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "house"));
        var unknown = await DryRunPurchaseAsync(service, 500m, new LedgerDimensionSetDto(FundId: "fund-alpha"));

        client.SelectedRuleId.Should().Be("rule-purchase-not-house");
        house.SelectedRuleId.Should().BeNull();
        // An event with no portfolio is not known to be outside "house"; it must not be posted as if it were.
        unknown.SelectedRuleId.Should().BeNull();
        unknown.GeneratedPostingLines.Should().BeEmpty();
        unknown.RuleMatches.Should().ContainSingle().Which.Explanations.Should().Contain("Required condition 'not-house-portfolio' did not match.");
    }

    private static PostingRuleDto PurchaseRule(string ruleId, int priority, LedgerDimensionSetDto scope)
        => new(
            RuleId: ruleId,
            DisplayName: $"Cash-settled purchase ({ruleId})",
            SourceEventType: PurchaseSourceEvent,
            TemplateId: "generated",
            EffectiveFrom: new DateOnly(2026, 1, 1),
            EffectiveTo: new DateOnly(2026, 12, 31),
            Priority: priority,
            Scope: scope,
            Formulas: [new AccountingRuleFormulaDto("settlement-amount", AccountingRuleFormulaKindDto.SourceAmount, 0m)],
            GeneratedPostings:
            [
                new GeneratedPostingLineDto("debit-investment", "Assets:Investments", AccountingTemplateLineSideDto.Debit, "settlement-amount", 0m),
                new GeneratedPostingLineDto("credit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Credit, "settlement-amount", 0m)
            ]);

    private static async Task SeedPurchaseChartAsync(AccountingConfigurationService service, Guid? ledgerBookId = null)
    {
        await service.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest(
            "fund-alpha", new ChartOfAccountsNodeDto("cash", "Assets:Cash", "Cash", "Asset"), "ops-user", LedgerBookId: ledgerBookId));
        await service.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest(
            "fund-alpha", new ChartOfAccountsNodeDto("investments", "Assets:Investments", "Investments at cost", "Asset"), "ops-user", LedgerBookId: ledgerBookId));
    }

    private static Task<RuleDryRunResultDto> DryRunPurchaseAsync(
        AccountingConfigurationService service,
        decimal amount,
        LedgerDimensionSetDto dimensions,
        Guid? ledgerBookId = null)
        => service.DryRunPostingRuleAsync(new RuleDryRunRequestDto(
            FundProfileId: "fund-alpha",
            SourceEventType: PurchaseSourceEvent,
            EventAmount: amount,
            Currency: "USD",
            EffectiveDate: PurchaseDate,
            Actor: "controller",
            LedgerBookId: ledgerBookId,
            Dimensions: dimensions));
}
