using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Tests.Reconciliation.Connectors;

/// <summary>
/// .NET accepts group separators anywhere in a number, so a decimal comma read as a thousands
/// separator multiplies the amount by 100 or more. These cases pin which spellings are numbers.
/// </summary>
public sealed class StatementValueParserTests
{
    [Theory]
    [InlineData(null, "1,234.56", 1234.56)]
    [InlineData(null, "1,234,567.89", 1234567.89)]
    [InlineData(null, "(1,234.56)", -1234.56)]
    [InlineData(null, "-0.5", -0.5)]
    [InlineData(null, ".5", 0.5)]
    [InlineData("en-US", "$1,234.56", 1234.56)]
    [InlineData("en-US", "($12,345.00)", -12345)]
    [InlineData("de-DE", "1.234,56", 1234.56)]
    [InlineData("de-DE", "1234,56", 1234.56)]
    [InlineData("de-DE", "1.234", 1234)]
    // Not German grouping, so the documented invariant fallback applies. This was read as 123456.
    [InlineData("de-DE", "1234.56", 1234.56)]
    [InlineData("fr-FR", "1 234,56", 1234.56)]
    [InlineData("en-IN", "12,34,567.00", 1234567)]
    public void WellFormedAmounts_KeepTheirMagnitude(string? culture, string text, double expected)
    {
        StatementValueParser.TryParseDecimal(text, Profile(culture), out var value).Should().BeTrue();
        value.Should().Be((decimal)expected);
    }

    [Theory]
    [InlineData(null, "1234,56")]
    [InlineData(null, "2,50")]
    [InlineData(null, "1,23,456.00")]
    [InlineData(null, "1.234,56")]
    [InlineData("en-US", "$12,34")]
    public void MisplacedGroupSeparators_AreRefusedRatherThanIgnored(string? culture, string text)
    {
        StatementValueParser.TryParseDecimal(text, Profile(culture), out var value).Should().BeFalse();
        value.Should().Be(0m);
    }

    private static StatementMappingProfileDocument Profile(string? culture)
        => StatementBuiltInProfiles.All[0] with { ProfileId = "custodian-csv", Culture = culture };
}
