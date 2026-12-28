using System.Globalization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The payment in lieu an account owes its lender because it was short before a dividend's ex-date.
/// <paramref name="Amount"/> is null when the units or the currency cannot be resolved.
/// </summary>
public sealed record ShortDividendObligation(
    Guid SecurityId,
    Guid CorporateActionId,
    string Symbol,
    string? FinancialAccountId,
    DateOnly ExDate,
    DateOnly? PayDate,
    decimal? Amount,
    string? Currency)
{
    /// <summary>
    /// The snapshots do not settle whether the account was short, or by how much, when the ex-date began to
    /// trade. A journal can then not be compared with the amount, so only an acknowledgement clears it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUncertain { get; init; }

    internal static string Money(string? currency, decimal amount)
        => FormattableString.Invariant($"{currency} {amount:0.00##}");
}

public sealed partial class AutomatedJournalIntakeRunner
{
    private static readonly string PaymentInLieuKeyKind = $"|{ShortCarryKind.PaymentInLieu}|";

    /// <summary>
    /// Clears a payment in lieu that is already recorded as a short-carry journal, or that an operator
    /// acknowledged on the schedule. Anything else stays open, so the month cannot finish without it.
    /// A journal pays for one dividend only. Dividends that one account owes on one security and pay date
    /// are therefore compared with their journals as one total, and no journal is counted twice.
    /// </summary>
    private async Task<(IReadOnlyList<AutomatedJournalEventProductionSkip> Skips, IReadOnlyList<Guid> JournalEntryIds)>
        ResolvePaymentsInLieuAsync(
            RunDividendDraftIntakeRequest request,
            IReadOnlyList<AutomatedJournalEventProductionSkip> skips,
            CancellationToken ct)
    {
        if (!skips.Any(static skip => skip.PaymentInLieu is not null))
            return (skips, []);

        var resolved = skips.ToArray();
        var unacknowledged = new List<(int Index, ShortDividendObligation Owed)>();
        for (var index = 0; index < skips.Count; index++)
        {
            if (skips[index].PaymentInLieu is not { } owed)
                continue;
            if (request.ShortDividendAcknowledgements.FirstOrDefault(item => item.CorporateActionId == owed.CorporateActionId
                    && SameAccount(item.FinancialAccountId, owed.FinancialAccountId)) is { } acknowledged)
            {
                resolved[index] = skips[index] with
                {
                    IsInformational = true,
                    Reason = $"{skips[index].Reason} Acknowledged by {acknowledged.AcknowledgedBy} at {acknowledged.AcknowledgedAtUtc?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}Z: {acknowledged.Reason} ({acknowledged.EvidenceReference})."
                };
                continue;
            }

            if (owed.IsUncertain)
            {
                resolved[index] = skips[index] with
                {
                    Reason = $"{skips[index].Reason} Record what was owed, if anything, through the short-carry intake. Then acknowledge corporate action {owed.CorporateActionId:D} on this schedule with the quantity you confirmed, and re-arm the schedule."
                };
                continue;
            }

            unacknowledged.Add((index, owed));
        }

        var currency = request.Currency.Trim().ToUpperInvariant();
        var charges = await ListPaymentInLieuChargesAsync(request, ct).ConfigureAwait(false);
        var counted = request.OtherPeriodJournalEntryIds.ToHashSet();
        var journalEntryIds = new List<Guid>();
        // A dividend without a pay date is matched by interval, so it only gets what the dated ones leave.
        foreach (var paidTogether in unacknowledged
                     .GroupBy(row => (row.Owed.SecurityId, Account: row.Owed.FinancialAccountId?.Trim().ToUpperInvariant(), row.Owed.PayDate,
                         UndatedExDate: row.Owed.PayDate is null ? row.Owed.ExDate : (DateOnly?)null,
                         CanBeRecorded: row.Owed.Amount is not null && string.Equals(row.Owed.Currency, currency, StringComparison.OrdinalIgnoreCase)))
                     .OrderByDescending(static group => group.Key.PayDate is not null))
        {
            var first = paidTogether.First().Owed;
            var available = charges.Where(charge => !counted.Contains(charge.JournalEntryId) && charge.Settles(first)).ToArray();
            var matched = available.Where(charge => SameAccount(charge.FinancialAccountId, first.FinancialAccountId)).ToArray();
            // A lot without an account can only be read as this account's when no other account is short too.
            if (matched.Length == 0 && skips.All(other => other.PaymentInLieu is not { } owed || owed.SecurityId != first.SecurityId
                    || owed.PayDate != first.PayDate || SameAccount(owed.FinancialAccountId, first.FinancialAccountId)))
                matched = available.Where(static charge => charge.FinancialAccountId is null).ToArray();

            var owedTotal = paidTogether.Sum(static row => row.Owed.Amount ?? 0m);
            var settling = paidTogether.Key.CanBeRecorded ? FindSettling(matched, owedTotal, paidTogether.Select(static row => row.Owed.ExDate)) : null;
            foreach (var charge in settling ?? [])
            {
                counted.Add(charge.JournalEntryId);
                journalEntryIds.Add(charge.JournalEntryId);
            }

            var shortfall = matched.Length == 0 || !paidTogether.Key.CanBeRecorded ? ""
                : $" {ShortDividendObligation.Money(currency, matched.Sum(static charge => charge.Amount))} is recorded by short-carry journals so far, against {ShortDividendObligation.Money(currency, owedTotal)} owed for {paidTogether.Count()} dividend(s) paid together.";
            foreach (var (index, owed) in paidTogether)
            {
                resolved[index] = settling is not null
                    ? skips[index] with { IsInformational = true, Reason = $"{skips[index].Reason} It is recorded by {settling.Count} short-carry journal(s)." }
                    : skips[index] with
                    {
                        Reason = $"{skips[index].Reason}{shortfall} Record it through the short-carry intake with the ex-date as its accrual start and the pay date as its accrual end, or acknowledge corporate action {owed.CorporateActionId:D} on this schedule, then re-arm the schedule."
                    };
            }
        }

        return (resolved, journalEntryIds);

        // Another period's dividend can share the pay date; then only charges that start on these ex-dates count.
        IReadOnlyList<PaymentInLieuCharge>? FindSettling(PaymentInLieuCharge[] matched, decimal owed, IEnumerable<DateOnly> exDates)
        {
            var minorUnit = new decimal(1, 0, 0, false, (byte)CurrencyMinorUnits.GetPrecision(currency));
            // Each lot's charge is rounded on its own, so each may differ from the total by one minor unit.
            return new[] { matched, matched.Where(charge => exDates.Contains(charge.AccrualStart)).ToArray() }
                .FirstOrDefault(candidate => candidate.Length > 0
                    && Math.Abs(candidate.Sum(static charge => charge.Amount) - owed) <= candidate.Length * minorUnit);
        }
    }

    private async Task<IReadOnlyList<PaymentInLieuCharge>> ListPaymentInLieuChargesAsync(
        RunDividendDraftIntakeRequest request, CancellationToken ct)
    {
        if (_ledgerJournalStore is null || request.LedgerBookId is not { } bookId)
            return [];

        var recorded = (await _intake.ListDraftsAsync(request.FundProfileId, bookId, request.TenantId, request.CompanyId, ct).ConfigureAwait(false))
            .Where(static draft => draft.Status is ManualJournalEntryStatusDto.Draft or ManualJournalEntryStatusDto.Submitted
                or ManualJournalEntryStatusDto.Approved or ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked)
            .Select(static draft => (Draft: draft, Key: ParseChargeKey(draft.TreasuryContext?.IdempotencyKey)))
            .Where(static row => row.Key is not null)
            .ToArray();
        if (recorded.Length == 0)
            return [];

        var lots = (await _ledgerJournalStore
                .GetTaxLotsByIdsAsync(bookId, recorded.Select(static row => row.Key!.Value.LotRecordId).Distinct().ToArray(), ct)
                .ConfigureAwait(false))
            .ToDictionary(static lot => lot.TaxLotRecordId);
        return recorded
            .Where(row => lots.ContainsKey(row.Key!.Value.LotRecordId))
            .Select(row => (row.Draft, Key: row.Key!.Value, Lot: lots[row.Key!.Value.LotRecordId]))
            .Select(static row => new PaymentInLieuCharge(row.Draft.JournalEntryId, row.Lot.SecurityId, row.Lot.Account.FinancialAccountId,
                row.Key.AccrualStart, row.Key.PayDate, row.Draft.TotalDebits))
            .ToArray();
    }

    /// <summary>The lot and dates in a short-carry idempotency key (see <see cref="ShortCarryDraftBuilder"/>), or null for another journal.</summary>
    private static (Guid LotRecordId, DateOnly AccrualStart, DateOnly PayDate)? ParseChargeKey(string? idempotencyKey)
    {
        if (idempotencyKey?.StartsWith(ShortCarryDraftBuilder.IdempotencyPrefix, StringComparison.Ordinal) != true
            || !idempotencyKey.Contains(PaymentInLieuKeyKind, StringComparison.Ordinal))
            return null;
        var parts = idempotencyKey.Split('|');
        return parts.Length == 6 && Guid.TryParse(parts[1], out var lot)
            && DateOnly.TryParseExact(parts[3], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            && DateOnly.TryParseExact(parts[4], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var payDate)
                ? (lot, start, payDate) : null;
    }

    private static bool SameAccount(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed record PaymentInLieuCharge(
        Guid JournalEntryId, Guid SecurityId, string? FinancialAccountId, DateOnly AccrualStart, DateOnly PayDate, decimal Amount)
    {
        /// <summary>A charge is booked on the dividend's pay date; without one, its interval must span the ex-date.</summary>
        public bool Settles(ShortDividendObligation owed)
            => SecurityId == owed.SecurityId
               && (owed.PayDate is { } payDate ? PayDate == payDate : AccrualStart <= owed.ExDate && PayDate >= owed.ExDate);
    }
}
