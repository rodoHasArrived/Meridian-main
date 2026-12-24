using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Investigations;
using Xunit;

namespace Meridian.Ui.Tests.Services.Investigations;

public sealed class InvestigationPresentationTests
{
    private static readonly DateTimeOffset Added = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    private static InvestigationDto Investigation(params InvestigationPageDto[] pages) =>
        new("inv-1", "Why is brk-1 open?", "", 2, Added, Added, pages);

    [Fact]
    public void BuildRows_StatesEachPagesChangeInWordsAndFlagsOnlyChangedOrMissingRecords()
    {
        var investigation = Investigation(
            new InvestigationPageDto("/accounting/reconciliation?reconciliationBreak=brk-1", "Reconciliation", Added),
            new InvestigationPageDto("/data/quotes?symbol=AAPL", "Quotes", Added),
            new InvestigationPageDto("/trading", "Trading", Added));
        var freshness = new InvestigationFreshnessDto("inv-1", 2, Added.AddHours(1),
        [
            new("/accounting/reconciliation?reconciliationBreak=brk-1", "Changed", "Resolved now.", "v1|Open", "v2|Resolved"),
            new("/data/quotes?symbol=AAPL", "NotCheckable", "Not tracked.", null, null)
        ]);

        var rows = InvestigationPresentation.BuildRows(investigation, freshness);

        rows.Select(static row => row.Status).Should().Equal("Changed since added", "Not tracked", "Not checked");
        rows.Select(static row => row.NeedsAttention).Should().Equal(true, false, false);
        rows[0].Added.Should().Be("2026-12-24 10:00 UTC");
        InvestigationPresentation.Summarize(investigation, freshness, null).Should().Be("1 page needs a second look. Checked 2026-12-24 11:00 UTC.");
    }

    [Fact]
    public void BuildRows_IgnoresAChangeCheckForAnotherInvestigation()
    {
        var investigation = Investigation(new InvestigationPageDto("/trading", "Trading", Added));
        var other = new InvestigationFreshnessDto("inv-2", 1, Added, [new("/trading", "Changed", "x", "v1|A", "v2|B")]);

        InvestigationPresentation.BuildRows(investigation, other).Single().Status.Should().Be("Not checked");
    }

    [Theory]
    [InlineData("http://localhost:8080/", "/trading?symbol=AAPL", "http://localhost:8080/workstation/trading?symbol=AAPL")]
    [InlineData("https://meridian.local:5001/api", "/records/instrument/abc", "https://meridian.local:5001/workstation/records/instrument/abc")]
    [InlineData("http://localhost:8080/", "//evil.example/x", null)]
    [InlineData("http://localhost:8080/", "https://evil.example/", null)]
    [InlineData("file:///c:/", "/trading", null)]
    [InlineData(null, "/trading", null)]
    public void BrowserWorkstationUrl_OpensOnlyInAppPathsOnTheConfiguredHost(string? host, string route, string? expected)
    {
        InvestigationPresentation.BrowserWorkstationUrl(host, route).Should().Be(expected);
    }
}
