using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>What an approved unit-register activity requires the ledger to recognise for one investor.</summary>
/// <param name="FundEventId">
/// The order identifier for a dealing. For a distribution, the share class and declaration
/// identifiers joined by a colon, because two classes may use the same declaration identifier.
/// </param>
/// <param name="CapitalAmount">Signed change in the investor's capital: positive for a subscription.</param>
/// <param name="PaymentDate">Declared payment date of a distribution. A redemption carries no payment terms in the register.</param>
public sealed record FundUnitCapitalEvent(
    Guid ActivityId,
    string ShareClassId,
    ManualJournalEntryTypeDto Kind,
    string FundEventId,
    string InvestorId,
    DateOnly EffectiveDate,
    decimal CapitalAmount,
    DateOnly? PaymentDate);

/// <summary>Where a unit-register journal came from, recovered from its idempotency key.</summary>
public sealed record FundUnitJournalSource(string ShareClassId, Guid ActivityId, bool IsPayment);

/// <summary>
/// Journals for capital the unit register has approved. The register stays the authority for units and
/// the ledger for money: these are drafts for the ordinary submit, approve and post lifecycle.
/// </summary>
/// <remarks>
/// <para>Accounting: a subscription debits cash and credits investor capital, because only a
/// subscription with a confirmed receipt is dealt. A redemption or distribution debits investor
/// capital and credits a payable on the dealing or record date. Its payment later debits the payable
/// and credits cash. No line touches income or expense, so capital flows never read as performance.</para>
/// <para>Cash received before the dealing date is recognised on the dealing date. A liability for
/// subscriptions received in advance needs its own policy and is not assumed here.</para>
/// </remarks>
public static class FundUnitCapitalJournals
{
    public const string RedemptionPayment = "RedemptionPayment";
    public const string DistributionPayment = "DistributionPayment";
    private const string CapitalPrefix = "unit-register:";
    private const string PaymentPrefix = "unit-register-payment:";
    private const string CorrectionPrefix = "unit-register-correction:";

    /// <summary>The capital events of an approved dealing or distribution; none for anything else.</summary>
    public static IReadOnlyList<FundUnitCapitalEvent> EventsOf(string shareClassId, FundUnitActivity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (activity.Status != FundUnitActivityStatus.Approved)
            return [];
        if (activity.Dealing is { } dealing)
            return dealing.Strike.Orders.Where(static order => order.Outcome == FundDealingOrderOutcome.Dealt && order.CashAmount != 0m)
                .Select(order => order.Kind == FundDealingOrderKind.Subscription
                    ? new FundUnitCapitalEvent(activity.ActivityId, shareClassId, ManualJournalEntryTypeDto.Subscription, order.OrderId,
                        order.InvestorId, activity.EffectiveDate, order.CashAmount, null)
                    : new FundUnitCapitalEvent(activity.ActivityId, shareClassId, ManualJournalEntryTypeDto.Redemption, order.OrderId,
                        order.InvestorId, activity.EffectiveDate, -order.CashAmount, null)).ToArray();
        return activity.Distribution is not { } distribution ? []
            : distribution.Allocation.Lines.Where(static line => line.Amount > 0m)
                .Select(line => new FundUnitCapitalEvent(activity.ActivityId, shareClassId, ManualJournalEntryTypeDto.Distribution,
                    DistributionEventId(shareClassId, distribution.Input.DistributionId), line.InvestorId, activity.EffectiveDate,
                    -line.Amount, distribution.Input.PaymentDate)).ToArray();
    }

    // A class identifier never contains a colon, so this cannot collide with another class.
    public static string DistributionEventId(string shareClassId, string distributionId) => $"{shareClassId}:{distributionId}";

    /// <summary>The fund event type a payment of this obligation is posted under.</summary>
    public static string PaymentTypeOf(ManualJournalEntryTypeDto kind) => kind switch
    {
        ManualJournalEntryTypeDto.Redemption => RedemptionPayment,
        ManualJournalEntryTypeDto.Distribution => DistributionPayment,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only a redemption or distribution is paid out.")
    };

    /// <summary>Whether a posted event only settles a payable, so no capital account moves.</summary>
    public static bool IsPayment(string? fundEventType) => Same(fundEventType, RedemptionPayment) || Same(fundEventType, DistributionPayment);

    /// <param name="attempt">How many journals for this event were posted and then reversed; each replacement needs its own identity.</param>
    public static string CapitalKey(FundUnitCapitalEvent item, int attempt = 0) =>
        $"{CapitalPrefix}{item.ShareClassId}:{item.ActivityId:N}:{Digest(Attempt(attempt), item.FundEventId, item.InvestorId)}";

    /// <summary>One payment reference settles an obligation once; repeating it is the same payment.</summary>
    public static string PaymentKey(FundUnitCapitalEvent item, string paymentReference, int attempt = 0) =>
        $"{PaymentPrefix}{item.ShareClassId}:{item.ActivityId:N}:{Digest(Attempt(attempt), item.FundEventId, item.InvestorId, paymentReference.Trim().ToLowerInvariant())}";

    private static string Attempt(int attempt) => attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A reversal or rebooking posts beside its original, so it needs an identity of its own.</summary>
    public static string CorrectionKey(Guid postedJournalId, Guid correctionId) => $"{CorrectionPrefix}{postedJournalId:N}:{correctionId:N}";

    public static bool IsCorrectionKey(string? idempotencyKey) =>
        idempotencyKey?.TrimStart().StartsWith(CorrectionPrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether the key belongs to a register journal, including its corrections.</summary>
    public static bool IsRegisterKey(string? idempotencyKey) =>
        idempotencyKey?.TrimStart().StartsWith("unit-register", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The register activity a draft was prepared from, or <see langword="null"/> when it was not or cannot be read.</summary>
    public static FundUnitJournalSource? ParseSource(string? idempotencyKey)
    {
        var key = idempotencyKey?.Trim() ?? "";
        var payment = key.StartsWith(PaymentPrefix, StringComparison.OrdinalIgnoreCase);
        if (!payment && !key.StartsWith(CapitalPrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var parts = key.Split(':');
        return parts.Length == 4 && Guid.TryParseExact(parts[2], "N", out var activityId) ? new(parts[1], activityId, payment) : null;
    }

    public static AutomatedJournalDraft BuildCapitalDraft(PrivateCapitalScopeDto scope, FundUnitCapitalEvent item, string capitalAccountId,
        string periodId, DateTimeOffset preparedAt, IReadOnlyList<JournalEvidenceReference> evidence, int attempt = 0)
    {
        ArgumentNullException.ThrowIfNull(item);
        var amount = Math.Abs(item.CapitalAmount);
        var capital = LedgerAccounts.InvestorCapitalFor(item.InvestorId);
        var (debit, credit, kind) = item.Kind switch
        {
            ManualJournalEntryTypeDto.Subscription => (LedgerAccounts.Cash, capital, AutomatedJournalEventKind.FundUnitsSubscribed),
            ManualJournalEntryTypeDto.Redemption => (capital, PayableFor(item), AutomatedJournalEventKind.FundUnitsRedeemed),
            _ => (capital, PayableFor(item), AutomatedJournalEventKind.DistributionDeclared)
        };
        return Build(scope, item, kind, item.Kind.ToString(), item.FundEventId, capitalAccountId, amount, item.EffectiveDate, debit, credit, periodId,
            CapitalKey(item, attempt), $"{item.Kind} {item.FundEventId} for {item.InvestorId}, share class {item.ShareClassId}", null, preparedAt, evidence);
    }

    public static AutomatedJournalDraft BuildPaymentDraft(PrivateCapitalScopeDto scope, FundUnitCapitalEvent item, string capitalAccountId,
        decimal amount, DateOnly paymentDate, string paymentReference, string periodId, DateTimeOffset preparedAt,
        IReadOnlyList<JournalEvidenceReference> evidence, int attempt = 0)
    {
        ArgumentNullException.ThrowIfNull(item);
        var type = PaymentTypeOf(item.Kind);
        return Build(scope, item, AutomatedJournalEventKind.FundCapitalPaid, type, item.FundEventId, capitalAccountId, amount, paymentDate,
            PayableFor(item), LedgerAccounts.Cash, periodId, PaymentKey(item, paymentReference, attempt),
            $"Payment {paymentReference} of {item.Kind.ToString().ToLowerInvariant()} {item.FundEventId} to {item.InvestorId}",
            paymentReference, preparedAt, evidence);
    }

    /// <summary>
    /// Net posted balance of the accounts the ledger's cash-flow statement treats as cash, or
    /// <see langword="null"/> when no such line is posted. It is a book balance, not a bank balance.
    /// </summary>
    public static decimal? PostedCash(IEnumerable<LedgerEntry> lines)
    {
        var cash = lines.Where(static line => LedgerCashFlowAttribution.IsCashAccount(line.Account)).ToArray();
        return cash.Length == 0 ? null : cash.Sum(static line => line.Debit - line.Credit);
    }

    private static LedgerAccount PayableFor(FundUnitCapitalEvent item) => item.Kind == ManualJournalEntryTypeDto.Redemption
        ? LedgerAccounts.RedemptionPayableFor(item.InvestorId) : LedgerAccounts.FundDistributionPayableFor(item.InvestorId);

    private static AutomatedJournalDraft Build(PrivateCapitalScopeDto scope, FundUnitCapitalEvent item, AutomatedJournalEventKind kind,
        string type, string fundEventId, string capitalAccountId, decimal amount, DateOnly date, LedgerAccount debit, LedgerAccount credit,
        string periodId, string key, string description, string? settlementReference, DateTimeOffset preparedAt, IReadOnlyList<JournalEvidenceReference> evidence)
    {
        if (amount <= 0m || LedgerCurrencyRounding.RoundCurrency(amount, scope.Currency) != amount)
            throw new ArgumentException($"A register journal needs a positive {scope.Currency} amount at currency precision.", nameof(amount));
        var dimensions = new LedgerLineDimensionSet(FundId: scope.FundProfileId, EntityId: scope.EntityId, InvestorId: item.InvestorId, CapitalAccountId: capitalAccountId);
        return new AutomatedJournalDraft(
            new AutomatedJournalEvent(kind, scope.FundProfileId, amount, preparedAt, Description: description, EffectiveDate: date,
                IdempotencyKey: key, EvidenceReferences: evidence),
            description, [(debit, amount, 0m, dimensions), (credit, 0m, amount, dimensions)],
            new JournalEntryMetadata(ActivityType: "private-capital." + type.ToLowerInvariant(), EffectiveDate: date, IdempotencyKey: key,
                FundEventId: fundEventId, FundEventType: type, CapitalAccountId: capitalAccountId, InvestorId: item.InvestorId,
                SettlementReference: settlementReference,
                Tags: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["shareClassId"] = item.ShareClassId, ["periodId"] = periodId },
                EvidenceReferences: evidence));
    }

    private static string Digest(params string[] parts)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var part in parts)
            builder.Field(part);
        return Sha256Digest.ComputeUtf8(builder.ToString())[..32];
    }

    private static bool Same(string? left, string right) => string.Equals(left?.Trim(), right, StringComparison.OrdinalIgnoreCase);
}
