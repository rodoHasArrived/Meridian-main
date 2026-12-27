using FluentAssertions;
using Meridian.Documents;
using Xunit;

namespace Meridian.Tests.Documents;

/// <summary>
/// Pins the worksheet-name rule shared by the client-grade and financial report workbooks.
/// </summary>
public sealed class ExcelSheetNamesTests
{
    [Theory]
    [InlineData("Balance Sheet", "Balance Sheet")]
    [InlineData("  Trial Balance  ", "Trial Balance")]
    [InlineData("P&L: 2026/Q4 [draft]?*", "P&L  2026 Q4  draft")]
    [InlineData(@"a\b", "a b")]
    [InlineData("", "Sheet")]
    [InlineData("   ", "Sheet")]
    [InlineData("://", "Sheet")]
    public void Sanitize_ReplacesForbiddenCharactersAndTrims(string title, string expected)
    {
        ExcelSheetNames.Sanitize(title).Should().Be(expected);
    }

    [Fact]
    public void Sanitize_TruncatesToExcelsLimit()
    {
        var title = new string('a', 40);

        ExcelSheetNames.Sanitize(title).Should().Be(new string('a', ExcelSheetNames.MaxLength));
    }

    [Fact]
    public void Unique_FirstUseKeepsTheNameAndRecordsIt()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ExcelSheetNames.Unique("Summary", used).Should().Be("Summary");
        used.Should().Equal("Summary");
    }

    [Fact]
    public void Unique_RepeatedTitlesGetSuffixesStartingAtTwo()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var names = new[]
        {
            ExcelSheetNames.Unique("Summary", used),
            ExcelSheetNames.Unique("summary", used),
            ExcelSheetNames.Unique("Summary", used),
        };

        // The set ignores case, so "Summary 2" is taken once "summary 2" is.
        names.Should().Equal("Summary", "summary 2", "Summary 3");
    }

    [Fact]
    public void Unique_LongRepeatedTitleStaysWithinExcelsLimit()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var title = new string('x', 40);

        var first = ExcelSheetNames.Unique(title, used);
        var second = ExcelSheetNames.Unique(title, used);

        first.Should().HaveLength(ExcelSheetNames.MaxLength);
        second.Should().Be(new string('x', 25) + " 2");
        second.Length.Should().BeLessThanOrEqualTo(ExcelSheetNames.MaxLength);
    }
}
