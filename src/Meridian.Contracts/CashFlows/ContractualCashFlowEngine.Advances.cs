using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows;

/// <summary>One slice of an accrual period between two caller-supplied cut dates, with its day-count fraction.</summary>
internal sealed record ContractualAccrualSegment(
    string PeriodId, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly PaymentDate, DateOnly Start, DateOnly End, decimal YearFraction);

public static partial class ContractualCashFlowEngine
{
    /// <summary>
    /// Dated advances are supported only where the balance follows stated principal cash. Every
    /// combination whose meaning would have to be guessed is refused.
    /// </summary>
    private static void ValidateAdvances(ContractualCashFlowContract contract, ContractualCashFlowStream stream, ContractualCashFlowRequest request)
    {
        if (stream.Advances is not { } advances)
            return;
        static void Require(bool ok, string reason)
        { if (!ok) throw new ArgumentException(reason); }
        Require(advances.Count is > 0 and <= 1200 && advances.All(a => a is not null && a.Amount > 0 && a.Date > contract.IssueDate && a.Date < contract.MaturityDate),
            "Principal advances must be positive and strictly inside the term.");
        Unique(advances.Select(a => a.Date), "principal advance");
        Require(stream.ExchangesPrincipal && stream.NotionalSchedule is null && stream.OpeningBalance is null && stream.CouponAmounts is null,
            "Principal advances require exchanged principal without notional resets, dated opening balances or explicit coupon amounts.");
        Require(stream.Amortization is CashFlowAmortization.Bullet or CashFlowAmortization.ExplicitPrincipal,
            "Principal advances cannot be combined with formula amortization, whose installments assume one initial principal.");
        Require(stream.PikFraction == 0 && !stream.PrepaymentAllowed && (contract.Exercises ?? []).All(e => e?.StreamId != stream.StreamId)
                && (request.Exercises ?? []).All(e => e?.StreamId != stream.StreamId),
            "Principal advances cannot be combined with capitalized interest, voluntary prepayment or exercise rights.");
        Require((stream.PrincipalSchedule ?? []).All(p => p is null || advances.All(a => a.Date != p.PaymentDate)),
            "An advance and a scheduled repayment on one date have no stated order.");
    }

    /// <summary>
    /// The stream's accrual periods split at each date in <paramref name="cuts"/> that falls inside
    /// them, using the walk's own schedule, calendar resolution and day-count arithmetic. A caller
    /// accruing on a contractual base other than the outstanding balance (such as an undrawn
    /// commitment) reads these instead of re-implementing day counts. Refusals surface as
    /// <see cref="ArgumentException"/>.
    /// </summary>
    internal static IReadOnlyList<ContractualAccrualSegment> AccrualSegments(ContractualCashFlowContract contract,
        ContractualCashFlowStream stream, IBusinessDayCalendarSource? calendars, IEnumerable<DateOnly> cuts)
    {
        try
        {
            var schedule = BuildSchedule(contract, stream, ResolveCalendar(stream, calendars));
            var ordered = cuts.Distinct().Order().ToArray();
            var segments = new List<ContractualAccrualSegment>();
            foreach (var p in schedule.Periods)
            {
                var id = FormattableString.Invariant($"{stream.StreamId}:{p.UnadjustedStart:yyyy-MM-dd}/{p.UnadjustedEnd:yyyy-MM-dd}");
                DateOnly[] edges = [p.AccrualStart, .. ordered.Where(c => c > p.AccrualStart && c < p.AccrualEnd), p.AccrualEnd];
                for (var i = 1; i < edges.Length; i++)
                    segments.Add(new(id, p.AccrualStart, p.AccrualEnd, p.PaymentDate, edges[i - 1], edges[i],
                        Fraction(stream, p, schedule, edges[i - 1], edges[i])));
            }
            return segments;
        }
        catch (CalculationRefused ex) { throw new ArgumentException(ex.Message, ex); }
    }
}
