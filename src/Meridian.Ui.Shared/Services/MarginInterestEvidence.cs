using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Financing;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Ui.Shared.Services;

/// <summary>Statement evidence must identify the same visible live broker account as the current loan link.</summary>
internal static class MarginInterestEvidence
{
    internal static bool Visible(MarginLoanAccountHistoryDto account,
        IReadOnlyDictionary<Guid, HashSet<string>> owned, FinancingEvidenceOwner owner) =>
        Guid.TryParse(owner.FundAccountId, out var fundAccount) && fundAccount == account.FundAccountId &&
        string.Equals(owner.ProviderId, account.ProviderId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(owner.AccountId, account.ExternalAccountId, StringComparison.Ordinal) &&
        ReconciliationWorkstationEndpoints.IsMarginEvidenceVisible(owned,
            new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId));

    internal static MarginChargeSelectionDto? Select(MarginLoanAccountHistoryDto account,
        FinancingCostCenterDto report, DateOnly chargedOn)
    {
        if (account.LinkId is not { } link || link == Guid.Empty ||
            !string.Equals(account.Environment, "live", StringComparison.OrdinalIgnoreCase) ||
            report.FromDate != chargedOn || report.ToDate != chargedOn || report.Accounts.Count > 1)
            return null;
        var result = new List<MarginInterestChargeDto>();
        foreach (var row in report.Accounts)
        {
            if (!Guid.TryParse(row.FundAccountId, out var id) || id != account.FundAccountId ||
                !string.Equals(row.ProviderId, account.ProviderId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(row.AccountId, account.ExternalAccountId, StringComparison.Ordinal))
                return null;
            foreach (var bucket in row.Currencies.Where(row => row.Currency == "USD"))
            {
                // Avoid offering a subset as the complete day's evidence. The event list is bounded.
                if (bucket.Evidence?.Events is not { } events ||
                    events.Count != bucket.ChargedEventCount + bucket.AccruedEventCount + bucket.UnclassifiedEventCount)
                    return null;
                foreach (var entry in events)
                {
                    if (entry.Basis != "Charged" || entry.Kind != "MarginInterest")
                        continue;
                    if (DateOnly.FromDateTime(entry.EffectiveAtUtc.UtcDateTime) != chargedOn || entry.RetainedAtUtc == default ||
                        string.IsNullOrWhiteSpace(entry.EvidencePath) || !decimal.TryParse(entry.SignedAmount,
                            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var amount))
                        return null;
                    if (amount >= 0m)
                        continue;
                    var version = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
                    {
                        account.FundAccountId,
                        link,
                        account.ProviderId,
                        account.ExternalAccountId,
                        bucket.Currency,
                        entry
                    }));
                    result.Add(new(version, entry.EventId, entry.SignedAmount, entry.EffectiveAtUtc, entry.RetainedAtUtc, entry.EvidencePath));
                }
            }
        }
        if (result.GroupBy(item => item.Version).Any(g => g.Count() > 1) ||
            result.Where(item => !string.IsNullOrWhiteSpace(item.EventId)).GroupBy(item => item.EventId).Any(g => g.Count() > 1))
            return null;
        return new(account.FundAccountId, link, chargedOn, result);
    }
}
