using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Resolves the approved accounting profiles that map one already-authorized entity book on a date.
/// Moved without change from the accounting-arrangement list endpoint so other read surfaces use
/// the same selection. Callers must authorize the book first.
/// </summary>
internal static class IntercompanyArrangementBookReader
{
    internal static async Task<ResolvedIntercompanyAccountingArrangementDto[]> ResolveAsync(
        IIntercompanyAccountingArrangementStore store, IntercompanyAccountingArrangementService service,
        string tenant, LedgerBookRecord book, DateOnly date, CancellationToken ct)
    {
        var resolved = new List<ResolvedIntercompanyAccountingArrangementDto>();
        foreach (var arrangement in await store.ListAsync(tenant, ct: ct).ConfigureAwait(false))
        {
            var history = await store.GetAsync(tenant, arrangement.ArrangementId, ct).ConfigureAwait(false);
            if (history is null)
                continue;
            foreach (var revision in history.Events.Where(item => item.Action == IntercompanyAccountingArrangementActionDto.Approve)
                .Select(item => item.AffectedRevision).Where(item => item.PartyMappings.Any(map => map.LedgerBookId == book.LedgerBookId)))
            {
                try
                {
                    var effective = await service.ResolveApprovedRevisionAsync(tenant, arrangement.ArrangementId, revision.RevisionId,
                        new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero), ct).ConfigureAwait(false);
                    if (effective.PartyMappings.Any(map => map.LedgerBookId == book.LedgerBookId && map.EntityId == book.FundStructureNodeId))
                        resolved.Add(effective);
                }
                catch (InvalidOperationException) { /* Inactive/superseded/legal-version changes are not selectable. */ }
            }
        }
        return resolved.OrderBy(item => item.ArrangementReference).ThenBy(item => item.ArrangementId).ToArray();
    }
}
