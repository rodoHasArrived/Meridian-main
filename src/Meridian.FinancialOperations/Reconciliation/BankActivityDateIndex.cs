using Meridian.Contracts.Integrations;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// A statement can cover a very busy settlement day. Count the union of booking and value
/// date windows without materializing a potentially quadratic set of competing pairs.
/// </summary>
internal sealed class BankActivityDateIndex(IEnumerable<BookedBankActivity> rows)
{
    private readonly BookedBankActivity[] _rows = rows.OrderBy(r => r.Date).ThenBy(r => r.LineId).ToArray();
    private int[]? _contested;

    public BookedBankActivity[] Candidates(BankStatementMovement movement, int days, int limit, out int count)
    {
        var early = Math.Min(movement.Date.DayNumber, movement.ValueDate.DayNumber);
        var late = Math.Max(movement.Date.DayNumber, movement.ValueDate.DayNumber);
        var start = LowerBound(early - days);
        var end = LowerBound(early + days + 1);
        var next = Math.Max(end, LowerBound(late - days));
        var last = LowerBound(late + days + 1);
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

    private int LowerBound(int day)
    {
        var lo = 0;
        var hi = _rows.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (_rows[mid].Date.DayNumber < day)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}
