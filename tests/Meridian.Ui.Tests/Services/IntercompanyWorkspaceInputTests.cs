using Meridian.Ui.Services.Services.Accounting;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Pins the operator-input parsing shared by the intercompany accrual-schedule, balance-confirmation,
/// counterpart-queue, interest-accrual, management-fee and rate-fixing workspaces, which each carried
/// an identical private copy before consolidation.
/// </summary>
public sealed class IntercompanyWorkspaceInputTests
{
    private static readonly Guid Id = Guid.Parse("a1111111-1111-1111-1111-111111111111");

    [Theory]
    [InlineData("a1111111-1111-1111-1111-111111111111")]
    [InlineData("  a1111111-1111-1111-1111-111111111111 ")]
    [InlineData("A1111111-1111-1111-1111-111111111111")]
    public void ParseId_AcceptsATrimmedNonemptyGuid(string value)
        => Assert.Equal(Id, IntercompanyWorkspaceInput.ParseId(value, "Ledger book"));

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(null)]
    public void ParseId_RefusesMissingInvalidAndEmptyIds(string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => IntercompanyWorkspaceInput.ParseId(value!, "Ledger book"));
        Assert.Equal("Ledger book must be a valid nonempty ID.", error.Message);
    }

    [Theory]
    [InlineData("2026-05-28")]
    [InlineData(" 2026-05-28 ")]
    public void Date_AcceptsATrimmedIsoDate(string value)
        => Assert.Equal(new DateOnly(2026, 5, 28), IntercompanyWorkspaceInput.Date(value, "Fixing date"));

    [Theory]
    [InlineData("28/05/2026")]
    [InlineData("2026-5-28")]
    [InlineData("2026-02-30")]
    [InlineData("")]
    [InlineData(null)]
    public void Date_RefusesAnythingButYyyyMmDd(string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => IntercompanyWorkspaceInput.Date(value!, "Fixing date"));
        Assert.Equal("Fixing date must use yyyy-MM-dd.", error.Message);
    }
}
