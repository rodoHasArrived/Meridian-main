using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.Domain.Reconciliation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Category = Meridian.Execution.Sdk.BrokerageActivityCategory;
using Subtype = Meridian.Execution.Sdk.BrokerageActivitySubtype;
using Leg = Meridian.Contracts.Reconciliation.BrokerStatementCashLegDto;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Compares two observations of cash activity. A pair identifies evidence to inspect, never a
/// posting instruction or proof that the broker supplied the entire statement period.
/// </summary>
public static class BrokerStatementCashMatcher
{
    private const string Reference = "External transaction ID";
    private const string Economics = "Unique type, symbol, currency, signed amount and date";
    private const string VerifyFee = "Verify the embedded commission against the original fee detail.";
    private const string VerifyTiming = "Check the UTC posting against the trade and settlement dates and adjacent statements.";

    /// <summary>
    /// Statement membership is by trade date. Only a shared transaction ID admits broker
    /// evidence within three calendar days outside that inclusive period, always for review.
    /// </summary>
    public static IReadOnlyList<BrokerStatementCashRowDto> Compare(
        BrokerStatementImportResult statement, BrokerageActivitySnapshotDto activity, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(activity);
        ct.ThrowIfCancellationRequested();
        var scope = statement.Import;
        if (scope is null || string.IsNullOrWhiteSpace(scope.ImportId) || string.IsNullOrWhiteSpace(scope.FundAccountId)
            || string.IsNullOrWhiteSpace(scope.ExternalAccountId) || scope.ExternalAccountId != activity.AccountId
            || scope.StatementPeriodStart == default || scope.StatementPeriodStart > scope.StatementPeriodEnd
            || statement.Rows is null || activity.CashTransactions is null)
            throw new InvalidOperationException("Cash review requires a single external account and a valid statement period.");

        bool InPeriod(DateOnly date) => date >= scope.StatementPeriodStart && date <= scope.StatementPeriodEnd;
        var result = new List<BrokerStatementCashRowDto>();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var byReference = new Dictionary<string, List<Leg>>(StringComparer.Ordinal);
        var fallback = new List<Leg>();

        foreach (var row in statement.Rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row is null || row.ImportId != scope.ImportId || row.Account != scope.ExternalAccountId
                || row.TradeDate == default || row.SourceRowNumber <= 0)
                throw new InvalidOperationException("Verify the statement row identities, account and dates.");

            var type = row.ActivityType?.Trim() ?? "";
            var kind = StatementRecordKindResolver.Resolve(type);
            // StatementRecordMapper also renders untyped cash transactions as 'trade'.
            if (kind is StatementRecordKind.Position or StatementRecordKind.CashBalance
                || type.ToUpperInvariant() is "BUY" or "SELL" or "FILL"
                || (IsGeneric(type) && (row.Quantity != 0m || row.Price != 0m)))
                continue;

            var leg = new Leg(Identity(row.ExternalTransactionId), type, Currency(row.Currency), row.CashAmount,
                row.TradeDate, Identity(row.Symbol), row.SourceRowNumber, row.SettlementDate, row.FeesCommission);
            if (!InPeriod(leg.Date))
                Add(leg, null, "OutsidePeriod", "Statement trade date", "Verify the statement period and source row date.");
            else if (leg.TransactionId is null)
                fallback.Add(leg);
            else
                Index(leg);
        }

        if (activity.Activities?.Any(item => item is null) == true || activity.RetrievedAt == default)
            throw new InvalidOperationException("Verify the activity evidence and retrieval time.");
        var details = (activity.Activities ?? []).ToLookup(item => item.EventId, StringComparer.Ordinal);
        foreach (var cash in activity.CashTransactions)
        {
            ct.ThrowIfCancellationRequested();
            if (cash is null || cash.PostedAt == default)
                throw new InvalidOperationException("The broker cash evidence requires posting timestamps.");
            var date = DateOnly.FromDateTime(cash.PostedAt.UtcDateTime);
            var id = Identity(cash.TransactionId);
            if (!InPeriod(date) && (date.DayNumber < scope.StatementPeriodStart.DayNumber - 3
                || date.DayNumber > scope.StatementPeriodEnd.DayNumber + 3 || id is null
                || !byReference.TryGetValue(id, out var group) || group[0].SourceRow is null))
                continue;

            var leg = new Leg(id, cash.TransactionType?.Trim() ?? "", Currency(cash.Currency),
                cash.Amount, date, Identity(cash.Symbol), PostedAt: cash.PostedAt);
            if (id is null)
                Add(null, leg, "Unsupported", "Missing broker ID", "Request a broker record with a stable transaction ID.");
            else
                Index(leg);
        }

        foreach (var group in byReference.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (group.Count == 1 && group[0].SourceRow is null)
                fallback.Add(group[0]);
            else
                CompareGroup(group, Reference);
        }

        // Only unidentified statement rows and unclaimed, uniquely identified broker rows
        // reach this pass. A generic 'trade' does not establish an economic type for fallback.
        foreach (var group in fallback.GroupBy(leg => (Type: CashType(leg), Symbol: leg.Symbol?.ToUpperInvariant(),
                     leg.Currency, leg.Amount, leg.Date)))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Key.Type is null || !CurrencyCodeCatalog.IsRecognized(group.Key.Currency))
            {
                foreach (var leg in group)
                    Unpaired(leg);
            }
            else
                CompareGroup(group.ToArray(), Economics);
        }

        return result.OrderBy(row => row.Statement?.Date ?? row.Broker!.Date)
            .ThenBy(row => row.Statement?.SourceRow).ThenBy(row => row.RowId, StringComparer.Ordinal).ToArray();

        void Index(Leg leg)
        {
            if (!byReference.TryGetValue(leg.TransactionId!, out var group))
                byReference.Add(leg.TransactionId!, group = []);
            group.Add(leg);
        }

        void CompareGroup(IReadOnlyList<Leg> group, string basis)
        {
            var count = group.Count(leg => leg.SourceRow.HasValue);
            if ((count > 1 || group.Count - count > 1) && (basis == Reference || count > 0 && count < group.Count))
            {
                foreach (var leg in group)
                    AddSingle(leg, "Ambiguous", basis, "Check each candidate against the original transaction IDs and revisions.");
            }
            else if (count == 1 && group.Count == 2)
            {
                var left = group[0].SourceRow.HasValue ? group[0] : group[1];
                var right = group[0].SourceRow.HasValue ? group[1] : group[0];
                if (!ConsistentEvent(right, details))
                {
                    Add(left, right, "Unsupported", basis, "Check the broker cash row against the conflicting activity event.");
                    return;
                }
                var (classification, action, delta) = ComparePair(left, right);
                Add(left, right, classification, basis, action, delta);
            }
            else
            {
                foreach (var leg in group)
                    Unpaired(leg);
            }
        }

        void Unpaired(Leg leg)
        {
            if (!leg.SourceRow.HasValue && !ConsistentEvent(leg, details))
                AddSingle(leg, "Unsupported", "Conflicting broker activity", "Verify the cash row against the broker event.");
            else if (!CurrencyCodeCatalog.IsRecognized(leg.Currency) || CashType(leg) is null && !GenericStatement(leg))
                AddSingle(leg, "Unsupported", "Insufficient evidence", "Verify the source currency and activity type.");
            else if (leg.SourceRow.HasValue)
                AddSingle(leg, "StatementOnly", "No unique broker match", "Check the transaction ID and refresh broker activity for this period.");
            else
                AddSingle(leg, "BrokerOnly", "No unique statement match", "Check the original statement and adjacent periods for this posting.");
        }

        void AddSingle(Leg leg, string classification, string basis, string action) =>
            Add(leg.SourceRow.HasValue ? leg : null, leg.SourceRow.HasValue ? null : leg, classification, basis, action);

        void Add(Leg? left, Leg? right, string classification, string basis, string action, decimal? delta = null)
        {
            ct.ThrowIfCancellationRequested();
            if (right?.PostedAt > activity.RetrievedAt && classification != "Ambiguous")
            {
                classification = "Unsupported";
                action = "Verify this posting after the broker reports it in a later delivery.";
                delta = null;
            }
            if (left?.FeesCommission is not null)
                action = (action + " " + VerifyFee).Trim();

            // The occurrence distinguishes even byte-identical duplicates. No enumeration
            // position, display label or investigator enters the identity of a distinct row.
            var identity = new CashEvidencePair(scope.FundAccountId, scope.ExternalAccountId, scope.ImportId, left, right);
            var hash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(identity, CashEvidenceJsonContext.Default.CashEvidencePair));
            var occurrence = occurrences.GetValueOrDefault(hash);
            occurrences[hash] = occurrence + 1;
            var id = occurrence == 0 ? hash : Sha256Digest.ComputeUtf8(FormattableString.Invariant($"{hash}:{occurrence}"));
            result.Add(new(id, classification, basis, left, right, delta, action));
        }
    }

    private static (string Classification, string Action, decimal? Delta) ComparePair(Leg statement, Leg broker)
    {
        if (!CurrencyCodeCatalog.IsRecognized(statement.Currency) || !CurrencyCodeCatalog.IsRecognized(broker.Currency))
            return ("Unsupported", "Confirm the native currency on each source.", null);
        if (statement.Currency != broker.Currency)
            return ("CurrencyMismatch", "Verify the currency on each original record before comparing amounts.", null);

        var left = CashType(statement);
        var right = CashType(broker);
        if (right is null || left is null && !GenericStatement(statement))
            return ("Unsupported", "Confirm the economic meaning of the activity codes.", null);
        // An explicit ID can tie a canonical fee or dividend to a more specific broker
        // code. The fallback key retains that specificity to prevent coincidental matches.
        var sameType = left is null || left == right || (left == "Fee" && IsFee(right))
            || (left == "Dividend" && right == "DIVFT");
        if (!sameType || !string.Equals(statement.Symbol, broker.Symbol, StringComparison.OrdinalIgnoreCase))
            return ("IdentityConflict", "Check the activity types and symbols attached to this transaction ID.", null);

        // Some connector profiles have no amount-presence marker after normalization.
        // Preserve the reported zero, but never treat it as proof of an absent movement.
        if (statement.Amount == 0m || broker.Amount == 0m)
            return ("UnverifiedAmount", "Confirm the explicit zero against the original activity and statement amounts.", null);

        decimal difference;
        try
        {
            difference = broker.Amount - statement.Amount;
            if (broker.Amount - difference != statement.Amount || statement.Amount + difference != broker.Amount)
                throw new OverflowException();
        }
        catch (OverflowException)
        {
            return ("Unsupported", "Compare the original amounts. Their difference exceeds decimal precision.", null);
        }

        var timing = broker.Date != statement.Date || statement.SettlementDate is { } settlement && broker.Date != settlement;
        if (difference != 0m)
        {
            var action = IsFee(right) ? "Check the signed fee and any reversals." : "Compare the signed source amounts and reversals.";
            return (IsFee(right) ? "FeeDiscrepancy" : "AmountDifference", timing ? action + " " + VerifyTiming : action, difference);
        }
        if (timing)
            return ("TimingDifference", VerifyTiming, difference);
        if (left is null)
            return ("UnverifiedType", "Verify the original statement activity code for this transaction.", difference);
        // The broker cash leg has no separate commission field. Never infer a second
        // movement, its sign or a zero commission from a matching net amount.
        return (statement.FeesCommission.HasValue ? "UnverifiedFee" : "Matched", "", difference);
    }

    private static string? Identity(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static string Currency(string? value) => ProviderCurrencyCodes.Canonicalize(value) ?? "";
    private static bool IsGeneric(string type) => type.ToUpperInvariant() is "TRADE" or "TRANSACTION";
    private static bool GenericStatement(Leg leg) => leg.SourceRow.HasValue && IsGeneric(leg.ActivityType);

    // Rich activity and cash can be two representations of one delivery. A typed
    // security movement, conflicting economics or duplicate event ID cannot confirm cash.
    private static bool ConsistentEvent(Leg broker, ILookup<string, BrokerageActivityEventDto> events)
    {
        var candidates = events[broker.TransactionId!];
        if (!candidates.Any())
            return true;
        var item = candidates.First();
        if (candidates.Count() != 1 || item.NetAmount != broker.Amount || item.EffectiveAt != broker.PostedAt
            || Currency(item.Currency) != broker.Currency
            || !string.Equals(Identity(item.Symbol), broker.Symbol, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(item.ProviderCode, broker.ActivityType, StringComparison.OrdinalIgnoreCase))
            return false;

        var kind = CashType(broker);
        return (item.Category, item.Subtype) switch
        {
            (Category.Dividend, Subtype.CashDividend) => kind is "Dividend" or "DIVFT",
            (Category.Fee, Subtype.Fee) => kind is "Fee" or "DividendFee",
            (Category.Interest, Subtype.CreditInterest or Subtype.MarginInterest) => kind == "Interest",
            (Category.Fee, Subtype.CryptoFee or Subtype.PassThroughCharge)
                or (Category.Borrow, Subtype.BorrowFee)
                or (Category.Cash, Subtype.CashDeposit or Subtype.CashWithdrawal)
                or (Category.Transfer, Subtype.CashTransfer or Subtype.AcatsCash)
                or (Category.Journal, Subtype.CashJournal) => kind == item.Subtype.ToString(),
            _ => false
        };
    }

    private static bool IsFee(string type) =>
        type is "Fee" or "Commission" or "DividendFee" or "CryptoFee" or "PassThroughCharge" or "BorrowFee";

    private static string? CashType(Leg leg) => leg.ActivityType.ToUpperInvariant() switch
    {
        "FEE" => "Fee",
        "COMMISSION" => "Commission",
        "DIVFEE" => "DividendFee",
        "CFEE" or "CRYPTOFEE" => "CryptoFee",
        "PTC" or "PASSTHROUGHCHARGE" => "PassThroughCharge",
        "HTB" or "BORROW_FEE" or "BORROWFEE" => "BorrowFee",
        "DIV" or "DIVIDEND" or "CASHDIVIDEND" => "Dividend",
        "DIVFT" => "DIVFT",
        "INT" or "INTEREST" => "Interest",
        "COUPON" => "Coupon",
        "PRINCIPAL" => "Principal",
        "DEPOSIT" => "CashDeposit",
        "WITHDRAWAL" => "CashWithdrawal",
        "TRANSFER" => "CashTransfer",
        _ => BrokerCashTransferTypes.TryClassify(leg.ActivityType, out var type) ? type : null
    };
}

internal sealed record CashEvidencePair(string FundAccountId, string AccountId, string ImportId, Leg? Statement, Leg? Broker);

[JsonSerializable(typeof(CashEvidencePair))]
internal sealed partial class CashEvidenceJsonContext : JsonSerializerContext;
