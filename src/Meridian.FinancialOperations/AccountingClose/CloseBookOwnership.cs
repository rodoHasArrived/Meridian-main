using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.AccountingClose;

/// <summary>Proves the workflow account belongs to the book without interpreting a parent node ID as an account.</summary>
public static class CloseBookOwnership
{
    public static bool IsShared(LedgerBookDto book) => book.FundStructureNodeKind is FundStructureNodeKindDto.Entity
        or FundStructureNodeKindDto.Fund or FundStructureNodeKindDto.Sleeve or FundStructureNodeKindDto.Vehicle;

    public static async Task<bool> IncludesAsync(LedgerBookDto book, LedgerPeriodDto period, Guid accountId,
        ISharedBookCloseSource? source, CancellationToken ct)
    {
        if (accountId == Guid.Empty || period.LedgerBookId != book.LedgerBookId || period.PeriodId == Guid.Empty ||
            period.StartDate > period.EndDate || book.FundStructureNodeId == Guid.Empty)
            return false;
        if (book.FundStructureNodeKind == FundStructureNodeKindDto.Account)
            return book.FundStructureNodeId == accountId;
        if (source is null || !IsShared(book))
            return false;
        var members = await source.GetMembersAsync(book, period, ct).ConfigureAwait(false);
        return IsBound(members, book, period, accountId);
    }

    internal static bool IsBound(IReadOnlyList<CloseReadinessSubjectDto>? members, LedgerBookDto book,
        LedgerPeriodDto period, Guid accountId)
        => members is { Count: > 0 } && members.All(m => m.Status == "Ready" &&
            m.Scope.LedgerBookId == book.LedgerBookId && m.Scope.FundProfileId == book.FundProfileId &&
            m.Scope.PeriodId == period.PeriodId.ToString("D") && m.Scope.FundAccountId is { } id && id != Guid.Empty &&
            Guid.TryParse(m.Scope.EntityId, out var entity) && entity != Guid.Empty &&
            !string.IsNullOrWhiteSpace(m.EvidenceVersion)) &&
            members.DistinctBy(m => m.Scope.FundAccountId).Count() == members.Count &&
            members.Any(m => m.Scope.FundAccountId == accountId);
}
