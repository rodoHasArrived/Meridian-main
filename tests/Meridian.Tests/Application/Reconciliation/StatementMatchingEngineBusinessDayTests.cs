using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Application.Reconciliation;

/// <summary>
/// reconciliation-009: settlement and candidate windows count business days, as the multi-source
/// <see cref="ReconciliationMatchingEngine"/> already does, so a weekend between a custodian's settlement
/// and Meridian's booking no longer turns one difference into two breaks.
/// </summary>
public sealed class StatementMatchingEngineBusinessDayTests
{
    private static readonly DateOnly Thursday = new(2026, 12, 3);
    private static readonly DateOnly Friday = new(2026, 12, 4);
    private static readonly DateOnly Monday = new(2026, 12, 7);

    private static StatementToleranceProfile Profile(int candidateDays = StatementToleranceProfile.DefaultCandidateDateWindowDays) => new(
        "weekend-test",
        1,
        [new CashToleranceRule("cash-1d", 0.01m, null, TimeSpan.FromDays(1))],
        [new PositionToleranceRule("position", 0.0001m, 0m, 0m)],
        [new TransactionToleranceRule("transaction-1d", 0.01m, TimeSpan.FromDays(1), 0m)])
    {
        CandidateDateWindowDays = candidateDays
    };

    private static StatementMatchingRequest Transactions(
        DateOnly statementTrade, DateOnly statementSettle, decimal statementAmount,
        DateOnly internalTrade, DateOnly internalSettle, decimal internalAmount,
        StatementToleranceProfile profile) => new(
        [], [],
        [new NormalizedStatementTransaction("stmt-1", null, "A1", "SPY", "USD", statementTrade, statementSettle, "BUY", 10m, statementAmount, "broker:tx:1")],
        [], [],
        [new InternalLedgerTransaction("int-1", null, "A1", "SPY", "USD", internalTrade, internalSettle, "BUY", 10m, internalAmount, "internal:tx:1")],
        StatementMatchingToleranceProfile.FromProfile(profile));

    [Fact]
    public void FridaySettlementBookedMonday_MatchesAOneDayRule()
    {
        var request = Transactions(Thursday, Friday, -5_000m, Thursday, Monday, -5_000m, Profile());

        var result = new StatementMatchingEngine().Run(request).Results.Should().ContainSingle().Subject;

        result.MatchTier.Should().Be(StatementMatchTier.Tolerance, "Friday and Monday are one business day apart");
        result.RuleIds.Should().Contain("transaction-1d");
    }

    [Fact]
    public void CalendarDayRevision_StillBreaksTheSamePair()
    {
        var request = Transactions(Thursday, Friday, -5_000m, Thursday, Monday, -5_000m, Profile());

        var results = new StatementMatchingEngine(calendarDayWindows: true).Run(request).Results;

        results.Should().NotContain(match => match.MatchTier == StatementMatchTier.Tolerance || match.MatchTier == StatementMatchTier.Exact,
            "runs retained under matcher v5 must replay with calendar-day windows");
    }

    [Fact]
    public void HolidayOnTheCalendar_IsSkipped()
    {
        var christmasEve = new DateOnly(2026, 12, 24);
        var afterChristmas = new DateOnly(2026, 12, 28);
        var request = Transactions(christmasEve, christmasEve, -5_000m, christmasEve, afterChristmas, -5_000m, Profile());
        var calendar = new BusinessDayAccountingCalendar([new DateOnly(2026, 12, 25)]);

        var weekendsOnly = new StatementMatchingEngine().Run(request).Results;
        var withHoliday = new StatementMatchingEngine(calendar).Run(request).Results;

        weekendsOnly.Should().NotContain(match => match.MatchTier == StatementMatchTier.Tolerance, "Friday the 25th is a business day without the holiday");
        withHoliday.Should().ContainSingle().Which.MatchTier.Should().Be(StatementMatchTier.Tolerance);
    }

    [Fact]
    public void TradeFridayBookedMonday_IsOfferedAsACandidateAcrossTheWeekend()
    {
        // Different amounts keep the pair out of every tolerance stage, so only the candidate window applies.
        var request = Transactions(Friday, Friday, -5_000m, Monday, Monday, -5_050m, Profile());

        var result = new StatementMatchingEngine().Run(request).Results.Should().ContainSingle().Subject;

        result.MatchTier.Should().Be(StatementMatchTier.Candidate);
        result.RuleIds.Should().Contain("statement-transaction-candidate-v1");
    }

    [Fact]
    public void CandidateWindow_IsTakenFromTheProfile()
    {
        var request = Transactions(Friday, Friday, -5_000m, Monday, Monday, -5_050m, Profile(candidateDays: 0));

        var results = new StatementMatchingEngine().Run(request).Results;

        results.Should().HaveCount(2).And.OnlyContain(match => match.MatchTier == StatementMatchTier.Unmatched,
            "a zero-day window offers no candidate for a pair a business day apart");
    }
}
