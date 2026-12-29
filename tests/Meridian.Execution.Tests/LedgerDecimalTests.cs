using FluentAssertions;
using Meridian.Storage.Ledger;
using Xunit;

namespace Meridian.Execution.Tests;

public sealed class LedgerDecimalTests
{
    [Fact]
    public void ExactBoundaries_RespectIntegerAndFractionBudgets()
    {
        foreach (decimal sign in new[] { -1m, 1m })
        {
            LedgerDecimal.FitsJournal(sign * 9999999999999999999999999999m).Should().BeTrue();
            LedgerDecimal.FitsJournal(sign * 1e28m).Should().BeFalse();
            LedgerDecimal.FitsLot(sign * 99999999999999999999999999m).Should().BeTrue();
            LedgerDecimal.FitsLot(sign * 1e26m).Should().BeFalse();
            LedgerDecimal.FitsJournal(sign * 0.000000000100m).Should().BeTrue();
            LedgerDecimal.FitsJournal(sign * 0.00000000001m).Should().BeFalse();
            LedgerDecimal.FitsLot(sign * 0.000000000001m).Should().BeTrue();
            LedgerDecimal.FitsLot(sign * 0.0000000000001m).Should().BeFalse();
        }
    }

    [Fact]
    public void ReplayAndBalance_RetainPostgresHalfAwayFromZero()
    {
        LedgerDurableBalanceRule.StoredScale.Should().Be(10);
        foreach (decimal sign in new[] { -1m, 1m })
        {
            var candidate = sign * 1.00000000005m;
            var retained = sign * 1.0000000001m;
            LedgerDecimal.StoredJournalValue(candidate).Should().Be(retained);
            LedgerRetainedValueComparison.AmountsMatch(retained, candidate).Should().BeTrue();
            LedgerRetainedValueComparison.AmountsMatch(sign, candidate).Should().BeFalse();
        }
    }
}
