using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>Maps ledger books to the fund-structure scope their readers are granted access at.</summary>
internal static class LedgerBookAccessScopes
{
    /// <summary>The scope kind for a book's structure node; null when the kind has no assignable scope.</summary>
    internal static AccessScopeKindDto? KindFor(FundStructureNodeKindDto kind) => kind switch
    {
        FundStructureNodeKindDto.Organization => AccessScopeKindDto.Organization,
        FundStructureNodeKindDto.Business => AccessScopeKindDto.Business,
        FundStructureNodeKindDto.Client => AccessScopeKindDto.Client,
        FundStructureNodeKindDto.Fund => AccessScopeKindDto.Fund,
        FundStructureNodeKindDto.Sleeve => AccessScopeKindDto.Sleeve,
        FundStructureNodeKindDto.Vehicle => AccessScopeKindDto.Vehicle,
        FundStructureNodeKindDto.InvestmentPortfolio => AccessScopeKindDto.InvestmentPortfolio,
        FundStructureNodeKindDto.Entity => AccessScopeKindDto.LegalEntity,
        FundStructureNodeKindDto.Account => AccessScopeKindDto.Account,
        _ => null
    };

    /// <summary>
    /// The books the caller may read with <paramref name="permission"/>: all of them for an administrator,
    /// otherwise those whose structure node a scoped assignment covers. Ownership is the caller's concern.
    /// </summary>
    internal static async Task<IReadOnlySet<Guid>> ReadableAsync(
        HttpContext context, UserPermission permission, IReadOnlyList<LedgerBookRecord> books, CancellationToken ct)
    {
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
            return books.Select(static book => book.LedgerBookId).ToHashSet();

        var readable = new HashSet<Guid>();
        foreach (var group in books.GroupBy(static book => KindFor(book.FundStructureNodeKind)))
        {
            if (group.Key is not { } kind)
                continue;
            var nodes = group.Select(static book => book.FundStructureNodeId).Distinct().ToArray();
            var allowed = await EndpointAuthorization.AuthorizeScopedManyAsync(context, permission, kind, nodes, ct).ConfigureAwait(false);
            readable.UnionWith(group.Where(book => allowed.Contains(book.FundStructureNodeId)).Select(static book => book.LedgerBookId));
        }

        return readable;
    }
}
