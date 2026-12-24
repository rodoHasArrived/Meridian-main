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
    internal static string Money(string? currency, decimal amount)
        => FormattableString.Invariant($"{currency} {amount:0.00##}");
}

public sealed partial class AutomatedJournalIntakeRunner
{
    private static readonly string PaymentInLieuKeyKind = $"|{ShortCarryKind.PaymentInLieu}|";

    /// <summary>
    /// Clears a payment in lieu that is already recorded as a short-carry journal, or that an operator
    /// acknowledged on the schedule. Anything else stays open, so the month cannot finish without it.
    /// </summary>
    private async Task<(IReadOnlyList<AutomatedJournalEventProductionSkip> Skips, IReadOnlyList<Guid> JournalEntryIds)>
        ResolvePaymentsInLieuAsync(
            RunDividendDraftIntakeRequest request,
            IReadOnlyList<AutomatedJournalEventProductionSkip> skips,
            CancellationToken ct)
    {
        if (!skips.Any(static skip => skip.PaymentInLieu is not null))
            return (skips, []);

        var charges = await ListPaymentInLieuChargesAsync(request, ct).ConfigureAwait(false);
        var resolved = new List<AutomatedJournalEventProductionSkip>(skips.Count);
        var journalEntryIds = new List<Guid>();
        foreach (var skip in skips)
        {
            if (skip.PaymentInLieu is not { } owed)
            {
                resolved.Add(skip);
                continue;
            }

            if (request.ShortDividendAcknowledgements.FirstOrDefault(item => item.CorporateActionId == owed.CorporateActionId
                    && SameAccount(item.FinancialAccountId, owed.FinancialAccountId)) is { } acknowledged)
            {
                resolved.Add(skip with
                {
                    IsInformational = true,
                    Reason = $"{skip.Reason} Acknowledged by {acknowledged.AcknowledgedBy} at {acknowledged.AcknowledgedAtUtc?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}Z: {acknowledged.Reason} ({acknowledged.EvidenceReference})."
                });
                continue;
            }

            var sameDividend = charges.Where(charge => charge.Settles(owed)).ToArray();
            var matched = sameDividend.Where(charge => SameAccount(charge.FinancialAccountId, owed.FinancialAccountId)).ToArray();
            // A lot without an account can only be read as this account's when no other account is short too.
            if (matched.Length == 0 && skips.Count(other => other.PaymentInLieu?.CorporateActionId == owed.CorporateActionId) == 1)
                matched = sameDividend.Where(static charge => charge.FinancialAccountId is null).ToArray();
            var recorded = matched.Sum(static charge => charge.Amount);
            // Each lot's charge is rounded on its own, so each may differ from the total by one minor unit.
            if (matched.Length > 0 && owed.Amount is { } amount
                && string.Equals(owed.Currency, request.Currency.Trim(), StringComparison.OrdinalIgnoreCase)
                && Math.Abs(recorded - amount) <= matched.Length * new decimal(1, 0, 0, false, (byte)CurrencyMinorUnits.GetPrecision(owed.Currency!)))
            {
                journalEntryIds.AddRange(matched.Select(static charge => charge.JournalEntryId));
                resolved.Add(skip with { IsInformational = true, Reason = $"{skip.Reason} It is recorded by {matched.Length} short-carry journal(s)." });
                continue;
            }

            var shortfall = matched.Length == 0 ? "" : $" {ShortDividendObligation.Money(request.Currency.Trim().ToUpperInvariant(), recorded)} is recorded by short-carry journals so far.";
            resolved.Add(skip with
            {
                Reason = $"{skip.Reason}{shortfall} Record it through the short-carry intake with the pay date as its accrual end, or acknowledge corporate action {owed.CorporateActionId:D} on this schedule, then re-arm the schedule."
            });
        }

        return (resolved, journalEntryIds.Distinct().ToArray());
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
