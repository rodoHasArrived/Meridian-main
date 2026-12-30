using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;
using Meridian.Core.ReferenceData;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.AccountingClassification;

[JsonConverter(typeof(JsonStringEnumConverter<ClassificationStatus>))]
public enum ClassificationStatus
{
    Unmatched, Ambiguous, MissingEvidence, Unsupported, Classified, Rejected,
    ExclusionPending, Excluded, CorrectionRequired, Reserved, AwaitingApproval, Posted, PossibleDuplicate
}

/// <summary>One reproducible decision. Source values remain as received, including the sign of cash.</summary>
public sealed record ClassificationDecision(
    AcceptedFinancialTransaction Source, ClassificationStatus Status,
    string Explanation, StatementTreatment? Treatment = null,
    AccountingRuleRevision? Rule = null, ClassificationChange? Review = null,
    StatementRecognition? Recognition = null)
{
    /// <summary>Fresh ledger evidence for a security trade. It is never a second workbench claim.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public StatementTradeReceipt? Trade { get; init; }
}

/// <summary>
/// Evaluates the exact retained revision of each accepted event. A rule never overrides source identity,
/// cash direction, explicit reversal information, known instrument evidence or a posted effect.
/// </summary>
public sealed class TransactionClassifier
{
    private readonly ClassificationHistory _history;
    private readonly IReadOnlyDictionary<string, ClassificationChange> _reviews;
    private readonly IReadOnlyDictionary<string, StatementRecognition> _claims;
    private readonly ILookup<string, AccountingRuleRevision> _rules;
    private readonly string _policy;
    private readonly string _currency;
    private readonly Guid _periodId;

    public TransactionClassifier(ClassificationHistory history, Guid periodId, string currency, string policy)
    {
        _history = history;
        _periodId = periodId;
        _currency = currency;
        _policy = policy;
        _reviews = history.Changes.Where(c => c.Review?.PeriodId == periodId)
            .GroupBy(c => c.Review!.Source.EconomicId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        _claims = history.Changes.Where(c => c.Claim is not null).ToDictionary(c => c.Claim!.Source.EconomicId,
            c => c.Claim!, StringComparer.Ordinal);
        _rules = history.Rules.Where(r => r.Approval is not null)
            .ToLookup(r => r.Definition.TransactionType, StringComparer.Ordinal);
    }

    public static IEnumerable<AccountingAdjudication> Adjudications(ClassificationHistory history) =>
        history.Changes.Where(c => c.Review is not null)
            .GroupBy(c => c.Review!.Source.EconomicId, StringComparer.Ordinal)
            .Select(group => group.Last().Review!)
            .Where(r => r is { Action: ClassificationReviewAction.Adjudicate, Treatment: not null })
            .Select(r => new AccountingAdjudication(r.Source.EconomicId, r.Source.RevisionId, r.Source.Institution,
                r.Source.Record.SecurityId, r.PolicyId, Movement(r.Source, history.Subject.FundAccountId), r.Treatment!.Value));

    public static StatementMovementForClassification Movement(AcceptedFinancialTransaction source, Guid accountId)
    {
        var row = source.Record;
        return new(source.EconomicId, row.TradeDate, row.CashAmount, row.Currency ?? string.Empty,
            StatementClassificationRule.Normalize(string.IsNullOrWhiteSpace(row.ProviderActivityCode)
                ? row.ActivityType : row.ProviderActivityCode), null, row.Description ?? string.Empty, accountId.ToString("D"));
    }

    public static bool SameRevision(AcceptedFinancialTransaction retained, AcceptedFinancialTransaction current) =>
        retained.EconomicId == current.EconomicId && retained.RevisionId == current.RevisionId &&
        retained.Record.Description == current.Record.Description &&
        retained.Record.ProviderActivityCode == current.Record.ProviderActivityCode &&
        retained.Record.ExternalTransactionId == current.Record.ExternalTransactionId &&
        retained.Record.ObligationKey == current.Record.ObligationKey &&
        retained.Record.ReceiptAllocations == current.Record.ReceiptAllocations &&
        retained.Record.ProjectedCashFlowId == current.Record.ProjectedCashFlowId &&
        (retained.Record.BankSource is null) == (current.Record.BankSource is null) &&
        string.Equals(retained.Institution, current.Institution, StringComparison.OrdinalIgnoreCase);

    public ClassificationDecision Evaluate(AcceptedFinancialTransaction source, bool revalidate = false)
    {
        // An exact re-delivery preserves the original approval links. A different receipt,
        // changed selection or unverified predecessor still requires a fresh review.
        if (revalidate && _claims.TryGetValue(source.EconomicId, out var reserved) &&
            source.IdenticalPredecessors?.Contains(reserved.Source.BatchId) == true &&
            reserved.Source.RunId == source.RunId && reserved.PeriodId == _periodId && SameRevision(reserved.Source, source))
            source = source with { BatchId = reserved.Source.BatchId };
        if (!revalidate && _claims.TryGetValue(source.EconomicId, out var claim))
        {
            if (!SameRevision(claim.Source, source) || claim.PeriodId != _periodId)
                return new(source, ClassificationStatus.CorrectionRequired,
                    "A different revision or period already has a journal. Review the original and use reversal or rebook.",
                    Recognition: claim);
            return new(source, ClassificationStatus.Reserved, claim.Explanation, claim.Treatment, Recognition: claim);
        }
        _reviews.TryGetValue(source.EconomicId, out var decision);
        if (decision?.Review is { } review)
        {
            if (!SameRevision(review.Source, source) || review.PolicyId != _policy)
                return new(source, ClassificationStatus.CorrectionRequired,
                    "The source revision or accounting policy changed. Review this activity again.");
            if (review.Action is not ClassificationReviewAction.Adjudicate)
                return new(source, review.Action switch
                {
                    ClassificationReviewAction.RequestExclusion => ClassificationStatus.ExclusionPending,
                    ClassificationReviewAction.ApproveExclusion => ClassificationStatus.Excluded,
                    _ => ClassificationStatus.Rejected
                }, decision.Rationale, Review: decision);
        }

        var row = source.Record;
        if (string.IsNullOrWhiteSpace(source.EconomicId) || string.IsNullOrWhiteSpace(source.RevisionId)
            || string.IsNullOrWhiteSpace(source.RunId) || string.IsNullOrWhiteSpace(source.Institution) ||
            source.EconomicId.StartsWith("row-", StringComparison.Ordinal) || row.TradeDate == default || string.IsNullOrWhiteSpace(row.ActivityType) ||
            string.IsNullOrWhiteSpace(row.Account) || !CurrencyCodeCatalog.IsRecognized(row.Currency))
            return new(source, ClassificationStatus.MissingEvidence, "Verify source, account, activity, date and currency.");
        if (row.CashAmount == 0 || row.Kind is StatementRecordKind.CashBalance or StatementRecordKind.Position)
            return new(source, ClassificationStatus.Unsupported, "Only non-zero transaction activity is eligible for a journal.");
        if (!string.Equals(row.Currency, _currency, StringComparison.OrdinalIgnoreCase))
            return new(source, ClassificationStatus.Unsupported, "Review foreign-currency activity under the book's FX policy.");
        if (LedgerCurrencyRounding.RoundCurrency(row.CashAmount, _currency) != row.CashAmount)
            return new(source, ClassificationStatus.Unsupported, "The amount exceeds the book currency precision.");
        if (StatementTradeLedger.IsTrade(source))
            return new(source, ClassificationStatus.Unsupported, "Post this purchase or sale in Accounting → Close → Purchases and sales.");
        if (row.RelatedTransactionId is not null || row.ReceiptAllocations is not null || row.ObligationKey is not null ||
            row.ProjectedCashFlowId.HasValue || row.BankSource is not null || row.Quantity != 0 || row.Price != 0 ||
            row.FeesCommission is not (null or 0) || row.OrderId is not null)
            return new(source, ClassificationStatus.Unsupported,
                "Review the linked trade, bank case, reversal or settlement in its originating workflow to avoid double recognition.");

        var movement = Movement(source, _history.Subject.FundAccountId);
        if (movement.TransactionType is "TRADE" or "BUY" or "SELL" or "COUPON" or "PRINCIPAL")
            return new(source, ClassificationStatus.Unsupported, "Review trades and security cash flows in their originating workflow.");
        if (Reversal(movement.TransactionType) || Reversal(movement.Description))
            return new(source, ClassificationStatus.Unsupported, "Reversals and refunds require the original journal.");
        if (decision?.Review?.Treatment is { } choice)
            return Check(source, choice, $"Reviewed by {decision.Actor}: {decision.Rationale}", null, decision);

        var matched = _rules[movement.TransactionType]
            .Where(r => r.Applies(row.TradeDate) && r.Definition.MatchesContext(source.Institution, row.SecurityId, _policy)
                && r.AsRule().Matches(movement)).OrderByDescending(r => r.Definition.Priority).ThenBy(r => r.RuleId).ToArray();
        if (matched.Length == 0)
            return new(source, ClassificationStatus.Unmatched, "No approved rule matched the institution, date, type, direction, currency and description.");
        // Priority only orders agreeing rules. It cannot resolve contradictory accounting conclusions.
        var result = new StatementClassificationRuleBook(matched.Select(r => r.AsRule())).Classify(movement);
        if (result.Outcome != StatementClassificationOutcome.Proposed)
            return new(source, ClassificationStatus.Ambiguous, result.Reason);
        var selected = matched[0];
        return Check(source, selected.Definition.Treatment,
            $"Rule {selected.RuleId:D} v{selected.Revision}, approved by {selected.Approval!.PromotedBy}, matched {selected.Definition.Institution}, " +
            $"{movement.TransactionType}, {movement.Currency}, {(selected.Definition.Inflow ? "inflow" : "outflow")} and " +
            $"description {(selected.Definition.Prefix ? "prefix" : "exact")} “{selected.Definition.Description}” at priority {selected.Definition.Priority}.",
            selected, null);
    }

    /// <summary>Read-only counterfactual. Protected reviews and claims remain visible and are never replaced.</summary>
    public ClassificationDecision? Simulate(AcceptedFinancialTransaction source, AccountingRuleRevision candidate)
    {
        var row = source.Record;
        var definition = candidate.Definition;
        var movement = Movement(source, _history.Subject.FundAccountId);
        if (row.TradeDate < definition.EffectiveFrom || row.TradeDate > definition.EffectiveThrough ||
            !definition.MatchesContext(source.Institution, row.SecurityId, _policy) ||
            !definition.Candidate(candidate.RuleId, candidate.Revision).Matches(movement))
            return null;
        var current = Evaluate(source);
        if (current.Status is not (ClassificationStatus.Classified or ClassificationStatus.Unmatched))
            return current;
        if (_rules[movement.TransactionType].Any(r => r.RuleId != candidate.RuleId && r.Applies(row.TradeDate) &&
                r.Definition.MatchesContext(source.Institution, row.SecurityId, _policy) && r.AsRule().Matches(movement) &&
                r.Definition.Treatment != definition.Treatment))
            return new(source, ClassificationStatus.Ambiguous, "The candidate conflicts with another effective rule.");
        if (current.Review is not null)
            return current.Treatment == definition.Treatment ? current :
                new(source, ClassificationStatus.Ambiguous, "The candidate contradicts a retained manual decision.");
        return Check(source, definition.Treatment, "The candidate matched this source. Simulation only.", candidate, null);
    }

    internal static bool Reversal(string value) =>
        StatementClassificationRule.Normalize(value).Split([' ', '-', '_', '/', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Any(word => word is "REVERSED" or "REVERSAL" or "REFUND" or "CHARGEBACK" or "CANCELLED" or "RETURNED");

    private static ClassificationDecision Check(AcceptedFinancialTransaction source, StatementTreatment treatment,
        string explanation, AccountingRuleRevision? rule, ClassificationChange? review)
    {
        var row = source.Record;
        var provider = StatementClassificationRule.Normalize(row.ProviderActivityCode ?? row.ActivityType);
        var explicitTreatment = provider switch
        {
            "COMMISSION" => StatementTreatment.Commission,
            "WITHHOLDING-TAX" => StatementTreatment.WithholdingTax,
            "BORROW-FEE" => StatementTreatment.BorrowFee,
            "PAYMENT-IN-LIEU" => StatementTreatment.PaymentInLieu,
            "DIVIDEND-DECLARATION" => StatementTreatment.DividendDeclaration,
            "DIVIDEND-RECEIPT" => StatementTreatment.DividendReceipt,
            "TRANSFER" => StatementTreatment.InternalTransfer,
            "INTEREST" => StatementTreatment.CashInterest,
            _ => (StatementTreatment?)null
        };
        if (source.BatchId != Guid.Empty && treatment == StatementTreatment.DividendDeclaration && !row.IsDividendDeclaration)
            return new(source, ClassificationStatus.MissingEvidence,
                "Use an explicit dividend-declaration source row so cash controls exclude the receivable.");
        if (!Enum.IsDefined(treatment) || (explicitTreatment.HasValue && explicitTreatment != treatment) ||
            (treatment != StatementTreatment.InternalTransfer && (row.CashAmount > 0) != (treatment is
                StatementTreatment.CashInterest or StatementTreatment.DividendReceipt or StatementTreatment.DividendDeclaration)) ||
            (row.Kind == StatementRecordKind.Dividend && treatment is not (StatementTreatment.DividendDeclaration
                or StatementTreatment.DividendReceipt or StatementTreatment.PaymentInLieu or StatementTreatment.WithholdingTax)) ||
            (row.Kind == StatementRecordKind.Fee && treatment is not (StatementTreatment.Commission
                or StatementTreatment.BorrowFee or StatementTreatment.WithholdingTax)) ||
            (row.ActivityType.Equals("interest", StringComparison.OrdinalIgnoreCase) && treatment != StatementTreatment.CashInterest) ||
            (treatment is StatementTreatment.CashInterest or StatementTreatment.InternalTransfer &&
                (row.SecurityId.HasValue || !string.IsNullOrWhiteSpace(row.Symbol))))
            return new(source, ClassificationStatus.Ambiguous, "The treatment contradicts type, sign, or instrument evidence.", Rule: rule, Review: review);
        if (treatment is StatementTreatment.DividendDeclaration or StatementTreatment.DividendReceipt
                or StatementTreatment.BorrowFee or StatementTreatment.PaymentInLieu &&
            (row.SecurityId.GetValueOrDefault() == Guid.Empty || string.IsNullOrWhiteSpace(row.Symbol)))
            return new(source, ClassificationStatus.MissingEvidence, "Verify the instrument and security identifier.", treatment, rule, review);
        return new(source, ClassificationStatus.Classified, explanation, treatment, rule, review);
    }
}
