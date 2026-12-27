using FluentAssertions;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Xunit;
using static Meridian.Tests.FinancialOperations.AccountingClassification.AccountingRuleBookTests;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

public sealed class TransactionClassifierTests
{
    internal static readonly ClassificationSubject Subject = new("tenant", "company", "fund", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    internal static readonly Guid Period = Guid.NewGuid();
    internal static readonly AcceptedFinancialTransaction Credit = new("event-1", "v1", "run", "Bank",
        Guid.NewGuid(), new(StatementRecordKind.Transaction, "bank-account", "", 0, 0, 15m, "interest",
            new(2026, 1, 15), Currency: "USD", ExternalTransactionId: "123", Description: "Credit interest account 1"));

    internal static ClassificationHistory History(params AccountingRuleRevision[] rules) =>
        new(Subject, [new ClassificationChange(Guid.NewGuid(), "request", "reviewer", Now, "reviewed", "policy", rules)]);

    private static TransactionClassifier Classifier(params AccountingRuleRevision[] rules) =>
        new(History(rules), Period, "USD", "policy-v1");

    [Fact]
    public void ReplayPinsRulesAndExplainsScopeAndPriority()
    {
        Classifier(Draft()).Evaluate(Credit).Status.Should().Be(ClassificationStatus.Unmatched);
        var first = Approved();
        var second = Draft(Interest with { Priority = 50 }, Guid.NewGuid());
        var later = AccountingRuleBook.Approve([first, second], second.RuleId, 1, "controller", Now, Correct()).Single();
        var result = Classifier(first, later).Evaluate(Credit);
        result.Status.Should().Be(ClassificationStatus.Classified);
        result.Treatment.Should().Be(StatementTreatment.CashInterest);
        result.Rule.Should().Be(later);
        result.Explanation.Should().Contain("controller").And.Contain("priority 50").And.Contain("CREDIT INTEREST");
        Classifier(later, first).Evaluate(Credit).Should().BeEquivalentTo(result);
        Classifier(first).Evaluate(Credit with { Institution = "other" }).Status.Should().Be(ClassificationStatus.Unmatched);
        Classifier(first).Evaluate(Credit with { Record = Credit.Record with { TradeDate = new(2025, 12, 31) } })
            .Status.Should().Be(ClassificationStatus.Unmatched);
    }

    [Fact]
    public void PolicyAndInstrumentEvidenceCannotBeOverriddenByDescription()
    {
        var classifier = Classifier(Approved());
        void Check(StatementCanonicalRecord row, ClassificationStatus expected) =>
            classifier.Evaluate(Credit with { Record = row }).Status.Should().Be(expected);
        Check(Credit.Record with { Currency = null }, ClassificationStatus.MissingEvidence);
        Check(Credit.Record with { Currency = "EUR" }, ClassificationStatus.Unsupported);
        Check(Credit.Record with { CashAmount = 0.001m }, ClassificationStatus.Unsupported);
        Check(Credit.Record with { CashAmount = -10 }, ClassificationStatus.Unmatched);
        Check(Credit.Record with { Description = "Credit Interest REVERSAL" }, ClassificationStatus.Unsupported);
        Check(Credit.Record with { OrderId = "trade" }, ClassificationStatus.Unsupported);
        Check(Credit.Record with { ProviderActivityCode = "Buy" }, ClassificationStatus.Unsupported);
        Check(Credit.Record with { ActivityType = "trade" }, ClassificationStatus.Unsupported);
        Check(Credit.Record with { FeesCommission = 1m }, ClassificationStatus.Unsupported);
        Check(Credit.Record with { SecurityId = Guid.NewGuid() }, ClassificationStatus.Ambiguous);
        Check(Credit.Record with { Description = "Other" }, ClassificationStatus.Unmatched);
    }

    [Fact]
    public void AdjudicationOnlyAppliesToExactSourceRevision()
    {
        var review = new ClassificationReview(Period, Credit, "policy-v1",
            ClassificationReviewAction.Adjudicate, StatementTreatment.CashInterest);
        var history = new ClassificationHistory(Subject,
            [new(Guid.NewGuid(), "digest", "accountant", Now, "Statement shows interest", "statement", Review: review)]);
        var classifier = new TransactionClassifier(history, Period, "USD", "policy-v1");
        classifier.Evaluate(Credit).Treatment.Should().Be(StatementTreatment.CashInterest);
        classifier.Evaluate(Credit with { RevisionId = "v2" }).Status.Should().Be(ClassificationStatus.CorrectionRequired);
        new TransactionClassifier(history, Period, "USD", "policy-v2").Evaluate(Credit).Status.Should().Be(ClassificationStatus.CorrectionRequired);
        new TransactionClassifier(history, Guid.NewGuid(), "USD", "policy-v1").Evaluate(Credit).Status.Should().Be(ClassificationStatus.Unmatched);
    }

    [Theory]
    [InlineData("JPY", "123", ClassificationStatus.Unmatched)]
    [InlineData("JPY", "123.50", ClassificationStatus.Unsupported)]
    [InlineData("KWD", "1.002", ClassificationStatus.Unmatched)]
    [InlineData("KWD", "1.0002", ClassificationStatus.Unsupported)]
    public void NeverRoundsAwaySourcePrecision(string currency, string text, ClassificationStatus status)
    {
        var amount = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var classifier = new TransactionClassifier(History(), Period, currency, "policy-v1");
        var source = Credit with { Record = Credit.Record with { Currency = currency, CashAmount = amount } };
        classifier.Evaluate(source).Status.Should().Be(status);
    }

    [Fact]
    public void LargePopulationRetainsEveryIndependentEvent()
    {
        var classifier = Classifier(Approved());
        var population = Enumerable.Range(1, 10000)
            .Select(index => classifier.Evaluate(Credit with { EconomicId = $"event-{index}" })).ToArray();
        population.Should().OnlyContain(c => c.Status == ClassificationStatus.Classified);
        population.Select(a => a.Source.EconomicId).Distinct().Should().HaveCount(10000);
        population.Sum(a => a.Source.Record.CashAmount).Should().Be(150000m);
    }
}
