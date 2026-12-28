using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reads the income and principal cash a brokerage reported for held securities from the retained
/// brokerage sync projection, so expected coupons and paydowns reconcile against broker evidence.
/// </summary>
/// <remarks>
/// Deliberately narrow, because every row returned is compared and an unmatched row is itself a
/// break: only rows that name a held symbol in an account whose id is a linked fund account are
/// returned; a stale projection with no retained history contributes nothing; and only
/// interest/coupon and principal/paydown types are classified. Dividends are not returned until
/// expected dividend events exist, since each would otherwise report as unexpected.
/// </remarks>
public sealed class BrokerageSyncActualCashActivitySource : ICoveredSecurityActualCashActivitySource
{
    public const string SourceName = "brokerage-sync";

    private readonly Func<Guid, CancellationToken, Task<FundAccountBrokerageSyncActivityDto?>> _loadActivity;
    private readonly Func<Guid, CancellationToken, Task<IReadOnlyList<FundAccountBrokerageCashTransactionDto>>>? _loadCashHistory;

    private readonly Func<Guid, DateOnly?, DateOnly?, CancellationToken, Task<BrokerageCashFlowSummaryDto>>? _loadWindow;

    /// <param name="loadActivity">Loads the account's current sync projection.</param>
    /// <param name="loadCashHistory">
    /// Optional: loads every cash transaction retained for the account. When supplied it is
    /// preferred over the projection, whose single activity snapshot can miss cash paid earlier
    /// in the period, and it is used even when the projection is stale because each retained row
    /// was a real provider observation.
    /// </param>
    /// <param name="loadWindow">Checksummed, bounded cash coverage for the active account. A snapshot alone cannot prove absence.</param>
    public BrokerageSyncActualCashActivitySource(
        Func<Guid, CancellationToken, Task<FundAccountBrokerageSyncActivityDto?>> loadActivity,
        Func<Guid, CancellationToken, Task<IReadOnlyList<FundAccountBrokerageCashTransactionDto>>>? loadCashHistory = null,
        Func<Guid, DateOnly?, DateOnly?, CancellationToken, Task<BrokerageCashFlowSummaryDto>>? loadWindow = null)
    {
        ArgumentNullException.ThrowIfNull(loadActivity);
        _loadActivity = loadActivity;
        _loadCashHistory = loadCashHistory;
        _loadWindow = loadWindow;
    }

    public async Task<IReadOnlyList<SecurityActualCashActivity>> GetActualActivityAsync(
        IReadOnlyList<SecurityMasterAccountingPosition> positions,
        DateOnly periodStart,
        DateOnly periodEnd,
        CancellationToken ct = default)
        => (await GetEvidenceAsync(positions, periodStart, periodEnd, ct).ConfigureAwait(false)).Rows;

    public async Task<SecurityActualCashEvidence> GetEvidenceAsync(
        IReadOnlyList<SecurityMasterAccountingPosition> positions, DateOnly periodStart, DateOnly periodEnd,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(positions);
        var unavailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var rows = new List<SecurityActualCashActivity>();
        foreach (var accountPositions in positions
            .Where(static position => position.SecurityId is not null)
            .GroupBy(static position => position.AccountId, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParse(accountPositions.Key, out var fundAccountId) || fundAccountId == Guid.Empty)
            {
                unavailable[accountPositions.Key] = "The position has no linked fund account identifier.";
                continue;
            }

            var projection = await _loadActivity(fundAccountId, ct).ConfigureAwait(false);
            if (projection is null || projection.FundAccountId != fundAccountId || !projection.Status.IsLinked
                || projection.Link.FundAccountId != fundAccountId || projection.Status.FundAccountId != fundAccountId)
            {
                unavailable[accountPositions.Key] = "There is no activity projection for an active brokerage link.";
                continue;
            }

            IReadOnlyList<FundAccountBrokerageCashTransactionDto> cashTransactions;
            if (_loadWindow is not null)
            {
                // Reuse the performance reader's retained intervals, scope and checksum.
                // A relink or concurrent sync between these two reads invalidates the pair.
                var window = await _loadWindow(fundAccountId, periodStart, periodEnd, ct).ConfigureAwait(false);
                if (window.FundAccountId != fundAccountId || window.SyncedAt != projection.SyncedAt
                    || window.LinkId != projection.Link.LinkId || window.ExternalAccountId != projection.Link.ExternalAccountId
                    || window.ProviderId != projection.Link.ProviderId || window.From != periodStart || window.To != periodEnd)
                {
                    unavailable[accountPositions.Key] = "The active account or sync changed during the cash lookup. Retry.";
                    continue;
                }
                if (window.Coverage?.Status != "Covered")
                    unavailable[accountPositions.Key] = "Brokerage activity does not establish complete cash coverage for this period.";
                cashTransactions = window.Entries.Select(e => new FundAccountBrokerageCashTransactionDto(
                    e.TransactionId, e.TransactionType, e.Amount, e.Currency, e.PostedAt, e.Symbol, e.Description)
                {
                    CanonicalCategory = e.CategoryInferredFromText && NeedsReview(e.Category)
                        ? null : e.Category
                }).ToArray();
            }
            else
            {
                var history = _loadCashHistory is null
                    ? []
                    : await _loadCashHistory(fundAccountId, ct).ConfigureAwait(false);
                unavailable[accountPositions.Key] = "No verified history interval was supplied for this period.";
                cashTransactions = history.Count > 0 ? history : projection.Status.IsStale ? [] : projection.CashTransactions;
            }

            if (projection.Status.IsStale)
                unavailable[accountPositions.Key] = "Brokerage activity is stale. Refresh the account before concluding cash is missing.";

            // Normalize both sides before counting IDs so padding cannot hide a second holding.
            var securityBySymbol = accountPositions
                .Where(static position => !string.IsNullOrWhiteSpace(position.Symbol))
                .GroupBy(static position => position.Symbol.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    static group => group.Key,
                    // A shared ticker needs the dated expectations to resolve its identity.
                    static group => group.Select(position => position.SecurityId).Distinct().Take(2).ToArray() is [var id] ? id : null,
                    StringComparer.OrdinalIgnoreCase);

            foreach (var cash in cashTransactions)
            {
                // The retained window includes both UTC calendar dates.
                var payDate = DateOnly.FromDateTime(cash.PostedAt.UtcDateTime);
                if (payDate < periodStart || payDate > periodEnd)
                    continue;
                var classification = Classify(cash.TransactionType);
                var category = cash.CanonicalCategory;
                var categoryKind = category switch
                {
                    "Interest" or "Coupon" or "Income" => "Income",
                    "Principal" or "Paydown" => "Principal",
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(cash.Symbol))
                {
                    if (classification is not null || categoryKind is not null)
                        unavailable[accountPositions.Key] = "An interest or principal observation has no security identifier. Review the account activity.";
                    continue;
                }
                if (!securityBySymbol.TryGetValue(cash.Symbol.Trim(), out var securityId))
                    continue;

                // A typed conflict (including a rejected account, currency or amount) must
                // not be turned back into a match by a provider code such as INT.
                if (category is not null && (NeedsReview(category)
                    || classification != categoryKind))
                {
                    unavailable[accountPositions.Key] = "A held security has unclassified or conflicting cash activity. Review the source evidence.";
                    continue;
                }
                if (classification is null)
                    continue;

                // Signed as the broker reported it: a reversal or correction must net against the
                // receipt it corrects, not count as a second receipt.
                var amount = cash.Amount;
                rows.Add(new SecurityActualCashActivity(
                    SourceName,
                    cash.TransactionId,
                    accountPositions.Key,
                    securityId,
                    cash.Symbol.Trim().ToUpperInvariant(),
                    CashAmount: amount,
                    PrincipalAmount: classification == "Principal" ? amount : 0m,
                    IncomeAmount: classification == "Income" ? amount : 0m,
                    payDate,
                    classification,
                    EvidenceLink: projection.RawSnapshotPath)
                { Currency = ProviderCurrencyCodes.Canonicalize(cash.Currency) ?? string.Empty });
            }
        }

        return new(rows, unavailable);
    }

    // Withheld tax, returned capital and similar cash on a held security can explain a short receipt,
    // so it is never passed over as if nothing had been observed.
    private static bool NeedsReview(string category)
        => category == PerformanceReturnFigures.UnclassifiedCategory || BrokeragePortfolioSyncService.IsNamedCategory(category);

    internal static string? Classify(string? transactionType)
    {
        if (string.IsNullOrWhiteSpace(transactionType))
        {
            return null;
        }

        // Provider activity codes that do not spell the word out. Alpaca reports interest as `INT`.
        if (string.Equals(transactionType.Trim(), "INT", StringComparison.OrdinalIgnoreCase))
        {
            return "Income";
        }

        if (transactionType.Contains("principal", StringComparison.OrdinalIgnoreCase)
            || transactionType.Contains("paydown", StringComparison.OrdinalIgnoreCase))
        {
            return "Principal";
        }

        return transactionType.Contains("interest", StringComparison.OrdinalIgnoreCase)
            || transactionType.Contains("coupon", StringComparison.OrdinalIgnoreCase)
            ? "Income"
            : null;
    }
}
