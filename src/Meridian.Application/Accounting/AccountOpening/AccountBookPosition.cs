using Meridian.Contracts.AssetOperations;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.AccountOpening;

/// <summary>The one book position that holds a security of an account in a ledger book.</summary>
internal static class AccountBookPosition
{
    /// <summary>
    /// Returns the active position, or creates it from the opening date so that every later trade falls
    /// within it. <paramref name="scope"/> supplies the source document and the actor.
    /// </summary>
    public static async Task<BookPositionDto> FindOrCreateAsync(IInstrumentPositionProjectionStore positions, AccountOpeningScope scope,
        Guid securityId, string rationale, string originType, CancellationToken ct)
    {
        var existing = (await positions.GetSecurityAsync(securityId, ct).ConfigureAwait(false)).BookPositions
            .Where(position => position.BookContext.LedgerBookId == scope.Book.LedgerBookId && Same(position.PrimaryAccountId, scope.Account)
                && Same(position.Status, "Active") && position.PositionSide is BookPositionSides.Long or BookPositionSides.Asset
                && position.EffectiveFrom <= scope.OpeningDate && (position.EffectiveTo is null || position.EffectiveTo >= scope.OpeningDate)).ToArray();
        if (existing.Length > 1)
            throw new LedgerValidationException("The book has more than one active position for a security in this account. Correct that first.");
        if (existing.Length == 1)
            return existing[0];
        var (role, position) = AccountOpeningCommandBuilder.NewPosition(scope, securityId, originType);
        return await positions.UpsertAsync(role, position, null, 0,
            new AssetOperationsWriteApprovalDto(scope.Actor, scope.LotFile!.Uri, rationale, scope.PostedAt), ct).ConfigureAwait(false);
    }

    private static bool Same(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
