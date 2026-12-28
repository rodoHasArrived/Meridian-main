using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Ui.Shared.Services;

/// <summary>Proves the declared close subject from retained account membership and ledger-book ownership.</summary>
public sealed class CloseReadinessSubjectSource(
    ILedgerBookService? books = null,
    IAccountQueryService? accounts = null,
    Func<IOperationsReportPackAuthority?>? reportAuthorityFactory = null) : ICloseReadinessSubjectSource, ISharedBookCloseSource
{
    public async Task<CloseReadinessSubjectDto?> GetSubjectAsync(CloseReadinessScopeDto scope, CancellationToken ct = default)
    {
        if (books is null || accounts is null || scope.LedgerBookId is not { } bookId || scope.FundAccountId is not { } accountId)
            return null;

        var book = await books.GetBookAsync(bookId, ct).ConfigureAwait(false);
        var account = await accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (book is null || account is null)
            return null;

        return Bind(scope, book, account, DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<CloseReadinessSubjectDto>?> GetMembersAsync(
        LedgerBookDto book, LedgerPeriodDto period, CancellationToken ct)
    {
        if (accounts is null || period.LedgerBookId != book.LedgerBookId || period.PeriodId == Guid.Empty ||
            book.FundStructureNodeKind is not (FundStructureNodeKindDto.Entity or FundStructureNodeKindDto.Fund
                or FundStructureNodeKindDto.Sleeve or FundStructureNodeKindDto.Vehicle))
            return null;

        // Read the authoritative roster, never infer the participants from imported statements.
        // Include effective former members so that deactivation cannot silently remove an obligation.
        var roster = await accounts.ListAccountsAsync(null, null, null, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var included = roster.Where(a => BelongsToBook(book, a) &&
            DateOnly.FromDateTime(a.EffectiveFrom.UtcDateTime) <= period.EndDate &&
            (a.EffectiveTo is null || a.EffectiveTo.Value > new DateTimeOffset(period.StartDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)))
            .OrderBy(a => a.AccountId).ToArray();
        if (included.Length == 0 || included.Any(a => a.AccountId == Guid.Empty) ||
            included.DistinctBy(a => a.AccountId).Count() != included.Length)
            return null;
        return included.Select(a => Bind(new(book.FundProfileId, book.LedgerBookId, a.AccountId,
            a.EntityId?.ToString("D"), period.PeriodId.ToString("D")), book, a, now)).ToArray();
    }

    public async Task<string?> GetReportRevisionAsync(OperationsContinuityWorkflowDto workflow,
        string? tenantId, string? companyId, CancellationToken ct)
    {
        // Resolve lazily because the report authority itself checks the roster through this source.
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId)
            || workflow.ReportPackReadiness is not { IsReady: true } reviewed
            || reportAuthorityFactory?.Invoke() is not { } reports)
            return null;
        var current = await reports.ResolveAsync(workflow, reviewed.ReportPackId, tenantId, companyId, ct).ConfigureAwait(false);
        return OperationsReportPackAuthority.GetMatchedRevision(reviewed, current);
    }

    private static CloseReadinessSubjectDto Bind(CloseReadinessScopeDto scope, LedgerBookDto book,
        AccountSummaryDto account, DateTimeOffset now)
    {
        var bound = book.LedgerBookId == scope.LedgerBookId && book.FundProfileId == scope.FundProfileId
            && account.AccountId == scope.FundAccountId && account.IsActive
            && account.EffectiveFrom <= now && (account.EffectiveTo is null || account.EffectiveTo > now)
            && Guid.TryParse(scope.EntityId, out var entityId) && entityId != Guid.Empty
            && account.EntityId == entityId && BelongsToBook(book, account);
        // Only fields governing membership enter the token. An unrelated balance refresh must
        // not invalidate close, but reassignment/deactivation during evaluation must do so.
        var version = Sha256Digest.ComputeUtf8(string.Join("|",
            book.LedgerBookId, book.FundProfileId, book.FundStructureNodeId, book.FundStructureNodeKind,
            book.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), account.AccountId,
            account.EntityId, account.FundId, account.SleeveId, account.VehicleId, account.IsActive,
            account.EffectiveFrom.ToString("O", CultureInfo.InvariantCulture),
            account.EffectiveTo?.ToString("O", CultureInfo.InvariantCulture)));
        return new(scope, bound ? "Ready" : "ScopeMismatch", now, version,
            [book.LedgerBookId.ToString("D"), account.AccountId.ToString("D"), account.EntityId?.ToString("D") ?? "entity:missing"]);
    }

    internal static bool BelongsToBook(LedgerBookDto book, AccountSummaryDto account)
        => book.FundStructureNodeId != Guid.Empty
            && (!Guid.TryParse(book.FundProfileId, out var fund) || fund != Guid.Empty && account.FundId == fund)
            && (book.FundStructureNodeKind switch
            {
                FundStructureNodeKindDto.Account => book.FundStructureNodeId == account.AccountId,
                FundStructureNodeKindDto.Entity => book.FundStructureNodeId == account.EntityId,
                FundStructureNodeKindDto.Fund => book.FundStructureNodeId == account.FundId,
                FundStructureNodeKindDto.Sleeve => book.FundStructureNodeId == account.SleeveId,
                FundStructureNodeKindDto.Vehicle => book.FundStructureNodeId == account.VehicleId,
                _ => false
            });
}
