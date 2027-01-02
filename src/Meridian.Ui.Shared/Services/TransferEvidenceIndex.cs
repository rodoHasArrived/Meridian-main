using Meridian.FSharp.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// One request's authorized observations, shared by the total and owner projections.
/// Broker checksums and statement revisions apply to the whole source. Index that
/// complete snapshot once, then walk only relevant days, identities and journals.
/// </summary>
internal sealed class TransferEvidenceIndex
{
    private readonly AccountCapitalFlow[] _rows;
    private readonly ILookup<(Guid Account, string Id), int> _identities;
    private readonly ILookup<Guid, int> _journals;
    private readonly ILookup<(decimal Amount, int Day), int> _days;
    private readonly ILookup<Guid, int> _accounts;
    private readonly HashSet<Guid> _authorized;

    internal TransferEvidenceIndex(AccountCapitalFlow[] rows, HashSet<Guid> authorized, string currency, CancellationToken ct)
    {
        if (rows.Any(row => !authorized.Contains(row.AccountId)))
            throw new UnauthorizedAccessException("The transfer evidence is outside the authorized household.");
        _rows = rows;
        _authorized = authorized;
        var indices = Enumerable.Range(0, rows.Length);
        _identities = indices.ToLookup(i => (rows[i].AccountId, rows[i].TransactionId));
        ct.ThrowIfCancellationRequested();
        _journals = indices.Where(i => rows[i].TransferJournal is { } id && id != Guid.Empty)
            .ToLookup(i => rows[i].TransferJournal!.Value);
        _accounts = indices.ToLookup(i => rows[i].AccountId);
        ct.ThrowIfCancellationRequested();
        _days = indices.Where(i => Candidate(rows[i])
                && (string.IsNullOrWhiteSpace(rows[i].Currency) || rows[i].Currency == currency))
            .ToLookup(i => (Math.Abs(rows[i].Amount), rows[i].Date.DayNumber));
    }

    internal static bool Candidate(AccountCapitalFlow row) =>
        (row.IsTransfer || row.TransferUnconfirmed) && row.Amount != 0m && row.TransferJournal.GetValueOrDefault() == Guid.Empty;

    internal static async Task<TransferEvidenceIndex> ReadAsync(IAccountReturnHistorySource source,
        IEnumerable<Guid> authorized, string currency, CancellationToken ct)
    {
        var accounts = authorized.ToHashSet();
        var rows = new List<AccountCapitalFlow>();
        foreach (var id in accounts.Order())
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await source.ReadCapitalFlowsAsync(id, DateOnly.MinValue, DateOnly.MaxValue, ct).ConfigureAwait(false);
            foreach (var row in snapshot)
            {
                ct.ThrowIfCancellationRequested();
                if (row.AccountId == id)
                    rows.Add(row);
            }
        }
        return new([.. rows], accounts, currency, ct);
    }

    // Only the selected history contributes measured cash. Do not let a stale
    // transfer, or a competing revision that appeared since the first read,
    // disappear when replacing the selected slice of the retained snapshot.
    internal string? Expand(List<AccountCapitalFlow> observations, HashSet<Guid> selected, DateOnly opening,
        DateOnly closing, CancellationToken ct)
    {
        bool InPeriod(AccountCapitalFlow row) => row.Date > opening && row.Date <= closing;
        if (!selected.IsSubsetOf(_authorized) || observations.Any(row => !selected.Contains(row.AccountId)))
            throw new UnauthorizedAccessException("The measured account is outside the authorized household.");
        var expected = observations.CountBy(row => row).ToDictionary();
        foreach (var id in selected)
        {
            foreach (var index in _accounts[id])
            {
                ct.ThrowIfCancellationRequested();
                var row = _rows[index];
                if (InPeriod(row))
                    expected[row] = expected.GetValueOrDefault(row) - 1;
            }
        }
        if (expected.Values.Any(count => count != 0))
            return "The measured and retained cash activity disagree. Verify coverage and refresh both account histories.";

        // Original positions distinguish repeated identical observations. A key is
        // expanded at most once even if thousands of legs share a day or identity.
        var included = new HashSet<int>();
        var identities = new HashSet<(Guid, string)>();
        var journals = new HashSet<Guid>();
        var days = new HashSet<(decimal, int)>();
        void Include(IEnumerable<int> indices)
        {
            foreach (var index in indices)
            {
                ct.ThrowIfCancellationRequested();
                var row = _rows[index];
                if ((!selected.Contains(row.AccountId) || !InPeriod(row)) && included.Add(index))
                    observations.Add(row);
            }
        }

        for (int i = 0; i < observations.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = observations[i];
            var identity = (row.AccountId, row.TransactionId);
            if (identities.Add(identity))
                Include(_identities[identity]);
            if (row.TransferJournal is { } journal && journal != Guid.Empty && journals.Add(journal))
                Include(_journals[journal]);
            if (!Candidate(row))
                continue;
            var day = row.Date.DayNumber;
            for (int date = day - TransferMatching.WindowDays; date <= day + TransferMatching.WindowDays; date++)
            {
                var key = (Math.Abs(row.Amount), date);
                if (days.Add(key))
                    Include(_days[key]);
            }
        }
        return null;
    }
}
