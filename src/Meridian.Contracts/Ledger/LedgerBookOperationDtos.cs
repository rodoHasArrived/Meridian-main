using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>Who may approve what a ledger book prepares.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerBookOperationMode>))]
public enum LedgerBookOperationMode
{
    /// <summary>The default: a different person approves each prepared step.</summary>
    SeparateReviewers = 0,

    /// <summary>One person may prepare and approve. Each step they approve alone is labeled self-attested.</summary>
    SinglePerson = 1
}

/// <summary>One retained change of a book's operation. Changes are appended and never edited.</summary>
/// <param name="Sequence">1 for the first change of this book, then one more for each later change.</param>
public sealed record LedgerBookOperationDeclarationDto(
    Guid LedgerBookId,
    int Sequence,
    LedgerBookOperationMode Mode,
    string DeclaredBy,
    string Reason,
    DateTimeOffset RecordedAtUtc);

/// <summary>A book's operation in force and every change that led to it, newest first.</summary>
public sealed record LedgerBookOperationDto(
    Guid LedgerBookId,
    LedgerBookOperationMode Mode,
    int Sequence,
    bool CanChange,
    IReadOnlyList<LedgerBookOperationDeclarationDto> History);

/// <param name="ExpectedSequence">The sequence the reader saw, or 0 when the book had no change yet.</param>
public sealed record ChangeLedgerBookOperationRequestDto(
    LedgerBookOperationMode Mode,
    int ExpectedSequence,
    string Reason);

/// <summary>Tells a workflow whether one person may approve their own work in a book.</summary>
public interface ILedgerBookOperationReader
{
    /// <summary>The operation in force, or the one that was in force at <paramref name="asOfUtc"/>.</summary>
    Task<LedgerBookOperationMode> GetBookOperationModeAsync(
        Guid ledgerBookId, DateTimeOffset? asOfUtc = null, CancellationToken ct = default);
}

/// <summary>The label a step carries when the person who prepared it also approved it.</summary>
public static class SelfAttestedStep
{
    public const string Label = "Self-attested, not independently reviewed";

    /// <summary>Journal metadata tag that carries the label from a posted journal into reports and exports.</summary>
    public const string JournalTag = "journalApproval.attestation";

    public const string JournalTagValue = "SelfAttested";

    /// <summary>Whether two names are the same person. A missing name is never treated as a different person's approval.</summary>
    public static bool SamePerson(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second)
            && string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True only when the book is set to single-person operation. A missing reader or book keeps separate reviewers.
    /// </summary>
    public static async Task<bool> IsAllowedAsync(
        this ILedgerBookOperationReader? reader, Guid? ledgerBookId, CancellationToken ct = default)
        => reader is not null && ledgerBookId is { } book && book != Guid.Empty
            && await reader.GetBookOperationModeAsync(book, null, ct).ConfigureAwait(false) == LedgerBookOperationMode.SinglePerson;
}
