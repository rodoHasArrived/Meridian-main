using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The securities lines of one ledger account, split by whether they name the requested entity.
/// Fill journals without a recorded ledger scope carry no entity while valuation journals always do, so
/// an entity filter alone sees a holding's marks without its cost. Lines without an entity belong to
/// the requested entity unless another entity also posts to the same account.
/// </summary>
internal sealed class EntitySecuritiesLines
{
    private readonly List<(JournalEntry Entry, LedgerEntry Line)> _own = [];
    private readonly List<(JournalEntry Entry, LedgerEntry Line)> _unscoped = [];

    public bool HasOtherEntities { get; private set; }

    public bool HasUnscopedLines => _unscoped.Count > 0;

    /// <summary>The lines that belong to the requested entity.</summary>
    public IEnumerable<(JournalEntry Entry, LedgerEntry Line)> Attributed
        => HasOtherEntities ? _own : _own.Concat(_unscoped);

    public static async Task<IReadOnlyDictionary<LedgerAccount, EntitySecuritiesLines>> ReadAsync(
        ILedgerJournalStore store, Guid ledgerBookId, string entityId, DateTimeOffset asOfUtc, CancellationToken ct)
    {
        var records = await store.QueryAsync(new LedgerJournalEntryQuery(
            LedgerBookId: ledgerBookId,
            AccountName: LedgerAccounts.SecuritiesAccountName,
            OccurredTo: asOfUtc), ct).ConfigureAwait(false);
        var result = new Dictionary<LedgerAccount, EntitySecuritiesLines>();
        foreach (var entry in records.Select(static record => record.Entry).Where(entry => entry.Timestamp <= asOfUtc))
        {
            foreach (var line in entry.Lines.Where(static line => line.Account.Name == LedgerAccounts.SecuritiesAccountName))
            {
                if (!result.TryGetValue(line.Account, out var lines))
                    result.Add(line.Account, lines = new EntitySecuritiesLines());
                var lineEntity = line.Dimensions?.EntityId;
                if (string.IsNullOrWhiteSpace(lineEntity))
                    lines._unscoped.Add((entry, line));
                else if (string.Equals(lineEntity.Trim(), entityId, StringComparison.OrdinalIgnoreCase))
                    lines._own.Add((entry, line));
                else
                    lines.HasOtherEntities = true;
            }
        }

        return result;
    }
}
