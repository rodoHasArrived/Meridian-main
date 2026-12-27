using Meridian.Contracts.Integrations;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// How far a bank date may fall from a statement date. A window of a day or more counts business days when
/// a calendar is supplied, as the settlement windows in <c>StatementMatching</c> do, so a Friday line and a
/// Monday payment are one day apart.
/// </summary>
internal readonly record struct BankActivityWindow(int Days, IAccountingCalendar? Calendar)
{
    public bool Contains(DateOnly statement, DateOnly booked) =>
        Math.Abs(statement.DayNumber - booked.DayNumber) <= Days ||
        (Days >= 1 && Calendar is not null && Math.Abs(Calendar.CountBusinessDaysBetween(statement, booked)) <= Days);
}

/// <summary>
/// A statement can cover a very busy settlement day. Count the union of booking and value
/// date windows without materializing a potentially quadratic set of competing pairs.
/// </summary>
internal sealed class BankActivityDateIndex(IEnumerable<BookedBankActivity> rows)
{
    private readonly BookedBankActivity[] _rows = rows.OrderBy(r => r.Date).ThenBy(r => r.LineId).ToArray();
    private int[]? _contested;

    public BookedBankActivity[] Candidates(BankStatementMovement movement, BankActivityWindow window, int limit, out int count)
    {
        var (early, late) = movement.Date <= movement.ValueDate
            ? (movement.Date, movement.ValueDate)
            : (movement.ValueDate, movement.Date);
        var start = First(early, window);
        var end = After(early, window);
        var next = Math.Max(end, First(late, window));
        var last = After(late, window);
        count = end - start + last - next;
        if (count == 0)
            return [];
        if (count > limit)
        {
            // Mark both ranges once. At the end of this pass every overlapping claim
            // can be rejected, even if its own candidate set was small.
            _contested ??= new int[_rows.Length + 1];
            _contested[start]++;
            _contested[end]--;
            _contested[next]++;
            _contested[last]--;
            return [];
        }
        var result = new BookedBankActivity[count];
        Array.Copy(_rows, start, result, 0, end - start);
        Array.Copy(_rows, next, result, end - start, last - next);
        return result;
    }

    public void MarkContested(HashSet<Guid> contested)
    {
        if (_contested is null)
            return;
        var overlaps = 0;
        for (var i = 0; i < _rows.Length; i++)
        {
            overlaps += _contested[i];
            if (overlaps > 0)
                contested.Add(_rows[i].LineId);
        }
    }

    // The rows inside a window are consecutive, because distance never shrinks further from its centre.
    private int First(DateOnly centre, BankActivityWindow window) =>
        LowerBound(date => date < centre && !window.Contains(centre, date));

    private int After(DateOnly centre, BankActivityWindow window) =>
        LowerBound(date => date <= centre || window.Contains(centre, date));

    /// <summary>The first row <paramref name="before"/> does not hold for. It must hold for a prefix of the rows.</summary>
    private int LowerBound(Func<DateOnly, bool> before)
    {
        var lo = 0;
        var hi = _rows.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (before(_rows[mid].Date))
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}
