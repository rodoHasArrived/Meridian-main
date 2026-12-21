using Meridian.Core.ReferenceData;
using Meridian.Contracts.Ledger;
using static Meridian.Contracts.Ledger.AccountingEconomicComponents;
using static Meridian.Contracts.Ledger.AccountingTemplateLineSideDto;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>Read-only import rules. A cash leg always uses the source observation, never a residual.</summary>
public static class MeasuredActivityJournal
{
    public const string Purchase = "bond-purchase";
    public const string Repayment = "loan-repayment";

    public static ActivityJournalPreview Preview(
        string classification, ActivityComponent cash, IReadOnlyList<ActivityComponent> components,
        decimal? gross = null, decimal? fees = null)
    {
        var rule = $"activity.{classification}.v1";
        ActivityJournalPreview Review(string reason, decimal? difference = null)
            => new(classification, rule, cash, components, difference, reason, []);

        if (classification is not (Purchase or Repayment))
            return Review("No measured import rule for this activity.");
        if (string.IsNullOrWhiteSpace(cash.SourceTransactionId) || cash.SourceRevision < 1
            || cash.Currency is not { } currency || !CurrencyCodeCatalog.IsRecognized(currency) || cash.Amount is not { } net)
            return Review("Source identity, revision, currency and cash are required.");

        var amounts = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var part in components)
        {
            if (part.Currency != currency || part.SourceTransactionId != cash.SourceTransactionId
                || part.SourceRevision != cash.SourceRevision || string.IsNullOrWhiteSpace(part.SourceField))
                return Review("Component currency or source evidence does not match the transaction.");
            if (!IsSupported(part.ComponentId) || Canonicalize(part.ComponentId) != part.ComponentId || part.Amount is not { } amount
                || amount < 0 || amount > 100_000_000_000_000m
                || LedgerCurrencyRounding.RoundCurrency(amount, currency) != amount
                || !amounts.TryAdd(part.ComponentId, amount))
                return Review($"Missing, invalid or duplicate measurement for {part.SourceField}.");
        }

        var purchase = classification == Purchase;
        if (!amounts.ContainsKey(Principal) || (purchase
                ? !amounts.ContainsKey(Commission) || !amounts.ContainsKey(AccruedInterest) || amounts.GetValueOrDefault(Interest) != 0
                : !amounts.ContainsKey(Interest) && !amounts.ContainsKey(AccruedInterest)))
            return Review("Supply principal, applicable interest and purchase commission, including explicit zero.");

        var consideration = amounts[Principal] + amounts.GetValueOrDefault(AccruedInterest) + amounts.GetValueOrDefault(Interest);
        var charges = amounts.GetValueOrDefault(Commission) + amounts.GetValueOrDefault(Fee);
        var expected = (purchase ? -consideration : consideration) - charges - amounts.GetValueOrDefault(WithholdingTax);
        if (Math.Abs(net) > 100_000_000_000_000m)
            return Review("Source cash exceeds the activity limit.");
        var difference = net - expected;
        if (difference != 0 || (purchase ? net >= 0 : net <= 0)
            || gross.HasValue && gross != consideration && !(purchase && gross == amounts[Principal])
            || fees.HasValue && fees != charges)
            return Review("Check source cash, direction, gross and fees against the component breakdown.", difference);

        var lines = new List<GeneratedPostingLineDto>();
        foreach (var part in components)
        {
            var id = part.ComponentId;
            var amount = ResolveAmount(id, amounts);
            if (amount == 0)
                continue;
            var path = id switch
            {
                Principal => purchase ? "assets/investments/bonds" : "assets/loans/principal",
                Interest => "income/interest",
                AccruedInterest => "assets/accrued-interest",
                Commission => "expense/commissions",
                WithholdingTax => "assets/withholding-tax-receivable",
                Fee => "expense/fees",
                _ => throw new InvalidOperationException("Missing component account.")
            };
            var side = purchase || id is Commission or Fee or WithholdingTax ? Debit : Credit;
            lines.Add(new(id, path, side, id, amount, currency, Description: part.SourceField) { EconomicComponentId = id });
        }
        lines.Add(new("cash", "assets/cash", purchase ? Credit : Debit, "source.amount",
            Math.Abs(net), currency, Description: cash.SourceField));
        return new(classification, rule, cash, components, difference, null, lines);
    }
}
