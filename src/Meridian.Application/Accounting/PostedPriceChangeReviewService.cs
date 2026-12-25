using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Accounting;

/// <summary>
/// Builds the "prices changed after posting" review over <see cref="ValuationMarkCorrectionService"/>:
/// what each changed price posted, whether its period is still open, and whether someone already
/// accepted that exact change. Reading drafts and posts nothing. Anything that could not be read is
/// named in <see cref="PostedPriceChangeReport.Problems"/> and makes the report incomplete.
/// </summary>
public sealed class PostedPriceChangeReviewService(
    ValuationMarkCorrectionService corrections,
    IPostedPriceReviewStore? reviews,
    ILedgerJournalStore? ledger,
    ILogger<PostedPriceChangeReviewService> logger,
    TimeProvider? timeProvider = null)
{
    public const int MaximumReasonLength = 1_000;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<PostedPriceChangeReport> ReadAsync(
        PostedPriceReviewScope scope, string fundProfileId, Guid ledgerBookId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var checkedMarks = await CheckAsync(scope, fundProfileId, ledgerBookId, from, to, ct).ConfigureAwait(false);
        var problems = new List<string>(checkedMarks.Unreadable);
        var (bookName, periods) = await ReadBookAsync(fundProfileId, ledgerBookId, problems, ct).ConfigureAwait(false);

        var changes = new List<PostedPriceChange>(checkedMarks.Findings.Count);
        var reviewsUnread = reviews is null;
        foreach (var finding in checkedMarks.Findings)
        {
            var change = Describe(finding, periods) with { Correction = FindCorrection(finding.JournalEntryId, checkedMarks.PriorPeriodAdjustments) };
            if (reviews is not null)
            {
                try
                {
                    change = change with { Review = await reviews.GetAsync(scope, change.ChangeKey, ct).ConfigureAwait(false) };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    logger.LogWarning(ex, "A saved posted-price review could not be read for journal {JournalEntryId}", finding.JournalEntryId);
                    reviewsUnread = true;
                }
            }

            changes.Add(change);
        }

        if (reviewsUnread && changes.Count > 0)
            problems.Add("Some saved reviews could not be read, so a change may already have been accepted.");
        var unavailable = changes.Count(static change => change.Kind == ValuationMarkCorrectionKind.MarkUnavailable);
        if (unavailable > 0)
            problems.Add($"The price source returned no price for {unavailable} posted price(s). They could not be compared.");
        if (changes.Any(static change => change.PeriodState == PostedPricePeriodState.Unknown))
            problems.Add("The accounting period of some changes could not be identified. Treat it as closed until it is confirmed.");

        return new PostedPriceChangeReport(
            checkedMarks.CheckedAt, fundProfileId, ledgerBookId, bookName, from, to,
            problems.Count == 0, problems, checkedMarks.PostedMarkCount, checkedMarks.UnchangedCount,
            // Amounts in different currencies are never compared: each currency is ordered on its own.
            [.. changes
                .OrderBy(static change => change.Currency, StringComparer.Ordinal)
                .ThenByDescending(static change => change.PostedAmount is { } amount ? Math.Abs(amount) : decimal.MaxValue)
                .ThenBy(static change => change.ValuationDate)
                .ThenBy(static change => change.Symbol, StringComparer.Ordinal)
                .ThenBy(static change => change.ChangeKey, StringComparer.Ordinal)]);
    }

    /// <summary>
    /// Records that one exact change was reviewed and left as posted. The source is read again first,
    /// so a change that moved since the reviewer saw it is refused rather than accepted unseen.
    /// </summary>
    public async Task<PostedPriceReview> AcceptAsync(
        PostedPriceReviewScope scope, AcceptPostedPriceChangeRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("Give a reason for leaving the posted price as it is.");
        if (request.Reason.Trim().Length > MaximumReasonLength)
            throw new ArgumentException($"The reason may be at most {MaximumReasonLength} characters.");
        if (!Sha256Digest.IsCanonical(request.ChangeKey))
            throw new ArgumentException("Choose a price change to review.");
        if (reviews is null)
            throw new IOException("Saved price reviews are not available on this host.");

        var current = await CheckAsync(
            scope, request.FundProfileId, request.LedgerBookId, request.ValuationDate, request.ValuationDate, ct).ConfigureAwait(false);
        var finding = current.Findings.FirstOrDefault(candidate => string.Equals(ChangeKey(candidate), request.ChangeKey, StringComparison.Ordinal))
            ?? throw new PostedPriceChangeStaleException("This price has changed again, or no longer differs. Check prices again before reviewing it.");
        if (finding.CurrentPrice is not { } newPrice)
            throw new ArgumentException("The source returned no new price, so there is nothing to accept.");
        if (FindCorrection(finding.JournalEntryId, current.PriorPeriodAdjustments) is { State: PostedPriceCorrectionState.Posted, IsPeriodEndReversal: false })
            throw new ArgumentException("A posted prior-period adjustment already corrected this price, so it no longer stands as posted.");

        try
        {
            return await reviews.AddAsync(scope, new PostedPriceReview(
                request.ChangeKey, request.FundProfileId, request.LedgerBookId, finding.JournalEntryId, finding.Symbol,
                finding.ValuationDate, finding.PostedPrice, newPrice, request.Reason.Trim(), actor, _time.GetUtcNow()), ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            // Trying again cannot help, and a damaged decision is never overwritten.
            logger.LogWarning(ex, "A damaged posted-price review blocks a new one for journal {JournalEntryId}", finding.JournalEntryId);
            throw new ArgumentException("A review of this exact change is already saved, but its file is damaged. Ask an administrator to restore it from a backup.", ex);
        }
    }

    /// <summary>Digest of the posted journal and the exact posted and current source values.</summary>
    public static string ChangeKey(ValuationMarkCorrectionFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        string?[] parts =
        [
            "posted-price-change-v1",
            finding.JournalEntryId.ToString("N"),
            finding.Symbol,
            finding.SecurityId?.ToString("N"),
            finding.FinancialAccountId,
            Date(finding.ValuationDate),
            Number(finding.PostedPrice),
            Date(finding.PostedObservedOn),
            CrossCheckedMarkPriceSource.SourceRecordReference(finding.PostedEvidenceReference),
            finding.Kind.ToString(),
            Number(finding.CurrentPrice),
            Date(finding.CurrentObservedOn),
            finding.CurrentEvidenceReference is { } reference ? CrossCheckedMarkPriceSource.SourceRecordReference(reference) : null
        ];
        return Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(parts!, StringArrayJson.Default.StringArray));
    }

    private Task<ValuationMarkCorrectionReport> CheckAsync(
        PostedPriceReviewScope scope, string fundProfileId, Guid ledgerBookId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.CompanyId);
        if (string.IsNullOrWhiteSpace(fundProfileId) || ledgerBookId == Guid.Empty)
            throw new ArgumentException("Select a fund and ledger book.");
        return corrections.CheckAsync(
            new ValuationMarkCorrectionRequest(fundProfileId, from, to, ledgerBookId, scope.TenantId, scope.CompanyId), ct);
    }

    private async Task<(string? Name, IReadOnlyList<LedgerAccountingPeriod> Periods)> ReadBookAsync(
        string fundProfileId, Guid ledgerBookId, List<string> problems, CancellationToken ct)
    {
        if (ledger is null)
        {
            problems.Add("The ledger is not available on this host, so period states are unknown.");
            return (null, []);
        }

        try
        {
            var book = await ledger.GetLedgerBookAsync(ledgerBookId, ct).ConfigureAwait(false);
            if (book is null || !string.Equals(book.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("The ledger book could not be confirmed for this fund, so period states are unknown.");
                return (null, []);
            }

            return (book.DisplayName, await ledger.ListPeriodsAsync(ledgerBookId: ledgerBookId, ct: ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is DbException or IOException or InvalidOperationException or NotSupportedException or TimeoutException)
        {
            logger.LogWarning(ex, "Accounting periods could not be read for ledger book {LedgerBookId}", ledgerBookId);
            problems.Add("The ledger's accounting periods could not be read, so period states are unknown.");
            return (null, []);
        }
    }

    private static PostedPriceChange Describe(ValuationMarkCorrectionFinding finding, IReadOnlyList<LedgerAccountingPeriod> periods)
    {
        var journal = finding.PostedJournal
            ?? throw new InvalidOperationException("A posted price change must name the journal that posted it.");
        // Periods of one book may overlap, so the period the journal names decides. Dates decide only
        // for a journal that names none.
        var covering = periods.Where(period => journal.AccountingDate >= period.StartDate && journal.AccountingDate <= period.EndDate).ToArray();
        var period = Guid.TryParse(journal.PeriodId, out var periodId)
            ? periods.FirstOrDefault(candidate => candidate.PeriodId == periodId)
            : covering.Length == 1 ? covering[0] : null;
        var state = period?.Status switch
        {
            // A journal locked by the close says more than a period row that still reads as open.
            "Open" when journal.Status == ManualJournalEntryStatusDto.CloseLocked => PostedPricePeriodState.JournalLocked,
            // The ledger refuses new postings on dates another hard-closed period of the book covers.
            "Open" when covering.Any(static other => other.Status == "HardClosed") => PostedPricePeriodState.DateLocked,
            "Open" => PostedPricePeriodState.Open,
            "SoftClosed" => PostedPricePeriodState.SoftClosed,
            "HardClosed" => PostedPricePeriodState.HardClosed,
            _ => PostedPricePeriodState.Unknown
        };
        var postedSource = Provider(finding.PostedEvidenceReference);
        var newSource = finding.CurrentEvidenceReference is { } reference ? Provider(reference) ?? finding.CurrentSource : finding.CurrentSource;
        return new PostedPriceChange(
            ChangeKey(finding), finding.Kind, finding.JournalEntryId, finding.Symbol, finding.SecurityId, finding.FinancialAccountId,
            finding.ValuationDate, finding.PostedPrice, finding.PostedObservedOn, postedSource,
            finding.CurrentPrice, finding.CurrentObservedOn, newSource,
            postedSource is not null && newSource is not null && !string.Equals(postedSource, newSource, StringComparison.OrdinalIgnoreCase),
            PostedAmount(journal), journal.Currency, state, period?.Label, journal.PeriodId);
    }

    /// <summary>
    /// The adjustment that reverses this journal, when one stands. A rejected adjustment, one whose own
    /// reversal has posted, and the reversal of an adjustment leave the posted price needing review.
    /// Starting a reversal is not enough: until it posts, the ledger still holds the adjustment.
    /// </summary>
    private static PostedPriceCorrection? FindCorrection(Guid journalEntryId, IReadOnlyList<ManualJournalEntryDraftDto> adjustments)
        => adjustments
            .Where(draft => draft.PriorPeriodAdjustmentSource is { } source
                && source.SourceJournalEntryId == journalEntryId
                && source.Correction is not { ReverseSides: true }
                && draft.Status is not ManualJournalEntryStatusDto.Rejected
                && !IsUndone(draft, adjustments))
            .Select(static draft => (Draft: draft, Correction: new PostedPriceCorrection(
                draft.JournalEntryId,
                draft.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked || RecurringJournalSettlement.IsCorrected(draft)
                    ? PostedPriceCorrectionState.Posted
                    : PostedPriceCorrectionState.InProgress,
                draft.PriorPeriodAdjustmentSource!.ReversePeriodEndMark,
                draft.PeriodId,
                RecurringJournalSettlement.IsCorrected(draft) && !RecurringJournalSettlement.CorrectionIsPosted(draft, adjustments))))
            .OrderByDescending(static item => item.Correction.State)
            .ThenBy(static item => item.Correction.IsPeriodEndReversal)
            .ThenByDescending(static item => item.Draft.UpdatedAtUtc)
            .ThenBy(static item => item.Draft.JournalEntryId)
            .Select(static item => item.Correction)
            .FirstOrDefault();

    /// <summary>
    /// Whether the ledger no longer holds the adjustment: a posted reversal cancelled it, or a posted
    /// rebook replaced it with one listed on its own. Reversing the reversal puts it back in force.
    /// </summary>
    private static bool IsUndone(ManualJournalEntryDraftDto adjustment, IReadOnlyList<ManualJournalEntryDraftDto> all)
        => adjustment.Status == ManualJournalEntryStatusDto.Rebooked
            ? RecurringJournalSettlement.CorrectionIsPosted(adjustment, all)
            : RecurringJournalSettlement.IsCancelled(adjustment, all);

    /// <summary>
    /// The amount the journal posted: its debits, when they are balanced, in one currency, and belong
    /// to a single price. Otherwise null; the amount is unknown, not zero.
    /// </summary>
    private static decimal? PostedAmount(ManualJournalEntryDraftDto journal)
    {
        if (journal.Lines.Count == 0
            || journal.Lines.Any(line => !string.Equals(line.Currency, journal.Currency, StringComparison.OrdinalIgnoreCase))
            || CountPrices(journal.ValuationMarkEvidenceJson) != 1)
        {
            return null;
        }

        var debits = journal.Lines.Where(static line => line.Side == AccountingTemplateLineSideDto.Debit).Sum(static line => line.Amount);
        var credits = journal.Lines.Where(static line => line.Side == AccountingTemplateLineSideDto.Credit).Sum(static line => line.Amount);
        return debits == credits ? debits : null;
    }

    private static int CountPrices(string? evidenceJson)
    {
        using var evidence = JsonDocument.Parse(evidenceJson ?? "[]");
        return evidence.RootElement.ValueKind == JsonValueKind.Array ? evidence.RootElement.GetArrayLength() : 0;
    }

    /// <summary>The provider named by a retained close reference (see AccountingClosePrice.ToEvidenceReference), when it names one.</summary>
    private static string? Provider(string evidenceReference)
    {
        const string scheme = "meridian://accounting-close/";
        const string key = "provider=";
        if (!evidenceReference.StartsWith(scheme, StringComparison.Ordinal))
            return null;
        var query = evidenceReference[(evidenceReference.IndexOf('?', StringComparison.Ordinal) + 1)..];
        var pair = query.Split('&').FirstOrDefault(static part => part.StartsWith(key, StringComparison.Ordinal));
        return pair is null || pair.Length == key.Length ? null : Uri.UnescapeDataString(pair[key.Length..]);
    }

    private static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Number(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);
}
