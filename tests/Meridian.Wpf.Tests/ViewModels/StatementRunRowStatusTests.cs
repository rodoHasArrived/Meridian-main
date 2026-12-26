using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.Workstation.Models;
using Xunit;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>A statement run that stopped has no open items because it compared nothing.</summary>
public sealed class StatementRunRowStatusTests
{
    [Theory]
    [InlineData(StatementRunStatus.Failed, 0, "Not compared", WorkstationReadinessTone.Blocked)]
    [InlineData(StatementRunStatus.ReviewRequired, 2, "Review required", WorkstationReadinessTone.Blocked)]
    [InlineData(StatementRunStatus.Completed, 0, "Matched", WorkstationReadinessTone.Ready)]
    public void OnlyAComparedRunWithoutOpenItems_ReadsMatched(StatementRunStatus status, int open, string text, WorkstationReadinessTone tone)
    {
        var row = FundLedgerViewModel.MapStatementRun(new StatementRunSummaryDto(
            "run", "run", status, DateTimeOffset.UnixEpoch, null, 0, 0, 0, open));

        row.StatusText.Should().Be(text);
        row.ReadinessTone.Should().Be(tone);
    }
}
