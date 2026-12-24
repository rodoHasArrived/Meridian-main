using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Application.Accounting;

/// <summary>Accounting period state behind a posted price. <see cref="Unknown"/> is never read as open.</summary>
public enum PostedPricePeriodState
{
    Unknown,
    Open,
    SoftClosed,
    HardClosed,

    /// <summary>The period is open, but a close locked this journal.</summary>
    JournalLocked,

    /// <summary>The period is open, but another hard-closed period of the book covers the date, so the ledger refuses postings on it.</summary>
    DateLocked
}

/// <summary>A person's decision to leave one exact price change as posted.</summary>
public sealed record PostedPriceReview(
    string ChangeKey,
    string FundProfileId,
    Guid LedgerBookId,
    Guid JournalEntryId,
    string Symbol,
    DateOnly ValuationDate,
    decimal PostedPrice,
    decimal NewPrice,
    string Reason,
    string ReviewedBy,
    DateTimeOffset ReviewedAtUtc);

/// <summary>How far a prior-period adjustment of a posted price has come.</summary>
public enum PostedPriceCorrectionState
{
    /// <summary>Drafted, submitted or approved, but not posted.</summary>
    InProgress,
    Posted
}

/// <summary>A prior-period adjustment that reverses the journal behind a posted price.</summary>
/// <param name="IsPeriodEndReversal">
/// The routine reversal of a period-end mark on the first day of the next period. It does not correct the
/// price, but a second adjustment would reverse the mark twice.
/// </param>
/// <param name="IsBeingUndone">
/// Someone started to reverse or rebook this adjustment. The ledger still holds it until that posts.
/// </param>
public sealed record PostedPriceCorrection(
    Guid JournalEntryId,
    PostedPriceCorrectionState State,
    bool IsPeriodEndReversal,
    string? PeriodId,
    bool IsBeingUndone = false);

/// <summary>One posted price the source now reports differently, or can no longer confirm.</summary>
/// <param name="ChangeKey">Digest of the exact posted and current values. A further revision has another key.</param>
/// <param name="PostedAmount">Debits the journal posted; null when no amount belongs to this price alone.</param>
/// <param name="SourcesDiffer">The new price comes from another provider than the posted one, so it may not be a correction.</param>
public sealed record PostedPriceChange(
    string ChangeKey,
    ValuationMarkCorrectionKind Kind,
    Guid JournalEntryId,
    string Symbol,
    Guid? SecurityId,
    string? FinancialAccountId,
    DateOnly ValuationDate,
    decimal PostedPrice,
    DateOnly? PostedObservedOn,
    string? PostedSource,
    decimal? NewPrice,
    DateOnly? NewObservedOn,
    string? NewSource,
    bool SourcesDiffer,
    decimal? PostedAmount,
    string Currency,
    PostedPricePeriodState PeriodState,
    string? PeriodLabel,
    string? PeriodId,
    PostedPriceReview? Review = null,
    PostedPriceCorrection? Correction = null);

/// <summary>Posted prices whose source changed. When <see cref="IsComplete"/> is false, an empty list proves nothing.</summary>
public sealed record PostedPriceChangeReport(
    DateTimeOffset CheckedAtUtc,
    string FundProfileId,
    Guid LedgerBookId,
    string? BookName,
    DateOnly From,
    DateOnly To,
    bool IsComplete,
    IReadOnlyList<string> Problems,
    int PostedPriceCount,
    int UnchangedCount,
    IReadOnlyList<PostedPriceChange> Changes)
{
    public bool CanReview { get; init; }
}

/// <summary>Accepts one exact price change as posted. It changes no accounting record.</summary>
public sealed record AcceptPostedPriceChangeRequest(
    string FundProfileId,
    Guid LedgerBookId,
    DateOnly ValuationDate,
    string ChangeKey,
    string Reason);

/// <summary>Tenant and company that own the reviews.</summary>
public sealed record PostedPriceReviewScope(string TenantId, string CompanyId);

/// <summary>Durable, append-only reviews, keyed by the exact values reviewed.</summary>
public interface IPostedPriceReviewStore
{
    Task<PostedPriceReview?> GetAsync(PostedPriceReviewScope scope, string changeKey, CancellationToken ct = default);

    /// <summary>Keeps the first review of a change and returns the one retained.</summary>
    Task<PostedPriceReview> AddAsync(PostedPriceReviewScope scope, PostedPriceReview review, CancellationToken ct = default);
}

/// <summary>The change is no longer what the reviewer saw.</summary>
public sealed class PostedPriceChangeStaleException(string message) : InvalidOperationException(message);

/// <summary>Wire format of the posted-price-change API.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(PostedPriceChangeReport))]
[JsonSerializable(typeof(PostedPriceReview))]
[JsonSerializable(typeof(AcceptPostedPriceChangeRequest))]
public sealed partial class PostedPriceChangeJsonContext : JsonSerializerContext;
