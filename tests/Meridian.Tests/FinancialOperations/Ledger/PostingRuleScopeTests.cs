using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;

namespace Meridian.Tests.FinancialOperations.Ledger;

public sealed class PostingRuleScopeTests
{
    [Fact]
    public void EveryLedgerDimensionIsEvaluatedByRuleScope()
    {
        // A dimension missing from the table would let a rule scoped only by it match every event.
        var covered = PostingRuleScope.Dimensions.Select(static dimension => dimension.PropertyName)
            .Append(PostingRuleScope.ExternalGlPropertyName)
            .ToHashSet(StringComparer.Ordinal);
        var properties = typeof(LedgerDimensionSetDto)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static property => property.Name != "EqualityContract")
            .Select(static property => property.Name);

        properties.Should().OnlyContain(name => covered.Contains(name),
            "every LedgerDimensionSetDto dimension must be added to PostingRuleScope.Dimensions");
    }

    [Theory]
    [MemberData(nameof(DimensionNames))]
    public void ScopeByAnySingleDimensionRequiresThatValueOnTheEvent(string dimensionName)
    {
        var dimension = PostingRuleScope.Dimensions.Single(item => item.Name == dimensionName);
        var scope = SingleDimensionScope(dimension.PropertyName);

        PostingRuleScope.Matches(scope, scope).Should().BeTrue();
        PostingRuleScope.Matches(scope, new LedgerDimensionSetDto()).Should().BeFalse();
        PostingRuleScope.Mismatches(scope, new LedgerDimensionSetDto())
            .Should().ContainSingle().Which.Should().Contain(dimensionName);
    }

    public static TheoryData<string> DimensionNames()
    {
        var data = new TheoryData<string>();
        foreach (var dimension in PostingRuleScope.Dimensions)
            data.Add(dimension.Name);
        return data;
    }

    private static LedgerDimensionSetDto SingleDimensionScope(string propertyName)
    {
        var guid = Guid.Parse("5a5a5a5a-5a5a-4a5a-8a5a-5a5a5a5a5a5a");
        return propertyName switch
        {
            nameof(LedgerDimensionSetDto.InstrumentId) => new LedgerDimensionSetDto(InstrumentId: guid),
            nameof(LedgerDimensionSetDto.PositionId) => new LedgerDimensionSetDto { PositionId = guid },
            nameof(LedgerDimensionSetDto.IntercompanyAgreementId) => new LedgerDimensionSetDto { IntercompanyAgreementId = guid },
            nameof(LedgerDimensionSetDto.IntercompanyAgreementVersion) => new LedgerDimensionSetDto { IntercompanyAgreementVersion = 3 },
            _ => WithText(propertyName, "scoped-value")
        };
    }

    [Fact]
    public void OverlapIsFalseOnlyWhenBothScopesPinTheSameDimensionToDifferentValues()
    {
        var portfolioA = new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-a");
        var portfolioB = new LedgerDimensionSetDto(FundId: "fund-alpha", PortfolioId: "portfolio-b");
        var fundOnly = new LedgerDimensionSetDto(FundId: "fund-alpha");

        PostingRuleScope.Overlap(portfolioA, portfolioB).Should().BeFalse();
        PostingRuleScope.Overlap(portfolioA, fundOnly).Should().BeTrue();
        PostingRuleScope.Overlap(portfolioA, portfolioA with { PortfolioId = " PORTFOLIO-A " }).Should().BeTrue();
        PostingRuleScope.Overlap(null, portfolioB).Should().BeTrue();
    }

    [Fact]
    public void BookAndCounterpartyFallBackToTheRequestOnlyWhenTheEventDimensionIsAbsent()
    {
        var bookId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var scope = new LedgerDimensionSetDto(BookId: bookId.ToString("D"), CounterpartyId: "bank-1");
        var fallbacks = new PostingRuleScope.EventFallbacks("bank-1", bookId);

        PostingRuleScope.Matches(scope, new LedgerDimensionSetDto(), fallbacks).Should().BeTrue();
        PostingRuleScope.Matches(scope, new LedgerDimensionSetDto(BookId: Guid.NewGuid().ToString("D")), fallbacks).Should().BeFalse();
        PostingRuleScope.Matches(scope, new LedgerDimensionSetDto(CounterpartyId: "bank-2"), fallbacks).Should().BeFalse();
        PostingRuleScope.Matches(scope, new LedgerDimensionSetDto()).Should().BeFalse();
    }

    [Fact]
    public void ExternalGlScopeKeysMustBePresentWithTheSameValue()
    {
        var scope = new LedgerDimensionSetDto(ExternalGlDimensions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Department"] = "Fund Ops" });

        PostingRuleScope.Matches(scope, new LedgerDimensionSetDto(ExternalGlDimensions:
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["department"] = "fund ops" })).Should().BeTrue();
        PostingRuleScope.Mismatches(scope, new LedgerDimensionSetDto()).Should().ContainSingle()
            .Which.Should().Contain("'Department'");
    }

    [Theory]
    [InlineData("portfolio")]
    [InlineData("portfolioId")]
    [InlineData("portfolio_id")]
    [InlineData("PortfolioId")]
    public void ConditionFieldsResolveScopeDimensionsByAnySpelling(string field)
    {
        PostingRuleScope.TryResolveConditionField(field, new LedgerDimensionSetDto(PortfolioId: "p-1"), null, out var value).Should().BeTrue();
        value.Should().Be("p-1");
    }

    [Fact]
    public void ConditionFieldsThatNameNoDimensionAreNotResolved()
        => PostingRuleScope.TryResolveConditionField("Department", new LedgerDimensionSetDto(), null, out _).Should().BeFalse();

    private static LedgerDimensionSetDto WithText(string propertyName, string value)
    {
        var property = typeof(LedgerDimensionSetDto).GetProperty(propertyName)!;
        var dimensions = new LedgerDimensionSetDto();
        // Records expose init-only setters; reflection can assign them on a fresh instance.
        property.SetValue(dimensions, value);
        return dimensions;
    }
}
