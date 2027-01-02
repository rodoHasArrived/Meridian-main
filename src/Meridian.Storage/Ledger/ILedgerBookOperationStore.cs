using Meridian.Contracts.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>Request to change who may approve a book's work.</summary>
public sealed record LedgerBookOperationChange(
    Guid LedgerBookId,
    LedgerBookOperationMode Mode,
    int ExpectedSequence,
    string DeclaredBy,
    string Reason);

/// <summary>Stores that retain each change of a ledger book's operation.</summary>
public interface ILedgerBookOperationStore : ILedgerBookOperationReader
{
    public const string ChangeInvalidCode = "ledger-book.operation-invalid";
    public const string ChangeConflictCode = "ledger-book.operation-changed";
    public const int MaxReasonLength = 1000;

    Task<LedgerBookOperationDeclarationDto> ChangeBookOperationAsync(
        LedgerBookOperationChange request, CancellationToken ct = default);

    /// <summary>Every change of the book, oldest first. A book never changed returns none.</summary>
    Task<IReadOnlyList<LedgerBookOperationDeclarationDto>> ListBookOperationChangesAsync(
        Guid ledgerBookId, CancellationToken ct = default);
}
