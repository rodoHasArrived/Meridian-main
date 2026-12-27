using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;
using Xunit;

namespace Meridian.Tests.FinancialOperations.Reconciliation;

/// <summary>Operator-written statement classification rules, the rule book and the promotion gate.</summary>
public sealed class StatementClassificationRulesTests
{
    private static readonly DateTimeOffset PromotedAt = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    // 80 of 80 correct gives a Wilson lower bound of about 0.9542.
    private static StatementRulePromotionRecord Evidence(string id, int version = 1) =>
        new("controller", PromotedAt, new StatementRuleReplay(id, version, 80, 80, 1m, 0.9542m, []), 20, 0.95m);

    private static StatementClassificationRule Rent(
        StatementClassificationRuleStatus status = StatementClassificationRuleStatus.Promoted,
        string target = "6400",
        string id = "rent",
        decimal? threshold = 15000m,
        IReadOnlyDictionary<string, string>? dimensions = null) =>
        new(id, 1, status, "DEBIT", "USD", StatementMovementDirection.Outflow, target,
            Counterparty: "Example Landlord LLC", MaximumAbsoluteAmount: 20000m, ApprovalThreshold: threshold,
            Dimensions: dimensions,
            Promotion: status == StatementClassificationRuleStatus.Promoted ? Evidence(id) : null);

    private static StatementMovementForClassification Movement(decimal amount, string counterparty = "Example Landlord LLC", string type = "DEBIT", string currency = "USD", string line = "L-1") =>
        new(line, new DateOnly(2026, 6, 1), amount, currency, type, counterparty, "RENT JUNE", "1000");

    [Fact]
    public void RuleWithOnlyATransactionType_IsRefused()
    {
        var rule = new StatementClassificationRule("bad", 1, StatementClassificationRuleStatus.Candidate, "DEBIT", "USD",
            StatementMovementDirection.Outflow, "6400");

        rule.Validate().Should().Contain(p => p.Contains("counterparty or a description"));
        var act = () => new StatementClassificationRuleBook([rule]);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void PromotedRule_ProposesABalancedDraftNamingTheRuleAndPromoter()
    {
        var book = new StatementClassificationRuleBook([Rent()]);

        var decision = book.Classify(Movement(-12000m));

        decision.Outcome.Should().Be(StatementClassificationOutcome.Proposed);
        var proposal = decision.Proposal!;
        proposal.RuleId.Should().Be("rent");
        proposal.PromotedBy.Should().Be("controller");
        proposal.RequiresApproval.Should().BeFalse("12,000 is under the 15,000 threshold");
        proposal.Lines.Should().HaveCount(2);
        proposal.Lines[0].Should().BeEquivalentTo(new { AccountCode = "6400", Debit = 12000m, Credit = 0m });
        proposal.Lines[1].Should().BeEquivalentTo(new { AccountCode = "1000", Debit = 0m, Credit = 12000m });
        proposal.IdempotencyKey.Should().Be("statement-classification:L-1");
    }

    [Fact]
    public void AmountAboveThreshold_RequiresApproval()
    {
        var decision = new StatementClassificationRuleBook([Rent()]).Classify(Movement(-16000m));

        decision.Proposal!.RequiresApproval.Should().BeTrue();
    }

    [Theory]
    [InlineData(12000, "Example Landlord LLC", "DEBIT", "USD")] // wrong direction: inflow
    [InlineData(-12000, "Someone Else", "DEBIT", "USD")]
    [InlineData(-12000, "Example Landlord LLC", "CHECK", "USD")]
    [InlineData(-12000, "Example Landlord LLC", "DEBIT", "EUR")]
    [InlineData(-25000, "Example Landlord LLC", "DEBIT", "USD")] // above the rule's maximum
    public void RuleNeverActsAcrossItsBoundaries(int amount, string counterparty, string type, string currency)
    {
        var decision = new StatementClassificationRuleBook([Rent()]).Classify(Movement((decimal)amount, counterparty, type, currency));

        decision.Outcome.Should().Be(StatementClassificationOutcome.Unmatched);
        decision.Proposal.Should().BeNull();
    }

    [Fact]
    public void CandidateRule_IsSuggestedButNeverActs()
    {
        var decision = new StatementClassificationRuleBook([Rent(StatementClassificationRuleStatus.Candidate)]).Classify(Movement(-12000m));

        decision.Outcome.Should().Be(StatementClassificationOutcome.Unmatched);
        decision.CandidateRuleIds.Should().Equal("rent@v1");
    }

    [Fact]
    public void PromotedRulesWithDifferentTargets_AreAConflict()
    {
        var book = new StatementClassificationRuleBook([Rent(), Rent(target: "6450", id: "rent-alt")]);

        var decision = book.Classify(Movement(-12000m));

        decision.Outcome.Should().Be(StatementClassificationOutcome.Conflict);
        decision.Proposal.Should().BeNull();
        decision.MatchedRuleIds.Should().HaveCount(2);
    }

    [Fact]
    public void KillSwitch_StopsEveryRule()
    {
        var decision = new StatementClassificationRuleBook([Rent()], enabled: false).Classify(Movement(-12000m));

        decision.Outcome.Should().Be(StatementClassificationOutcome.Disabled);
    }

    [Fact]
    public void DescriptionPrefixMatchesFromTheStartOnly()
    {
        var rule = new StatementClassificationRule("fee", 1, StatementClassificationRuleStatus.Promoted, "DEBIT", "USD",
            StatementMovementDirection.Outflow, "6900", DescriptionPrefix: "WIRE FEE", Promotion: Evidence("fee"));
        var book = new StatementClassificationRuleBook([rule]);

        book.Classify(Movement(-25m) with { Description = "wire  fee outgoing" }).Outcome.Should().Be(StatementClassificationOutcome.Proposed);
        book.Classify(Movement(-25m) with { Description = "REFUND OF WIRE FEE" }).Outcome.Should().Be(StatementClassificationOutcome.Unmatched);
    }

    [Fact]
    public void PromotionGate_NeedsSampleSizeAndAPrecisionBound()
    {
        var candidate = Rent(StatementClassificationRuleStatus.Candidate);
        IEnumerable<AdjudicatedStatementMovement> History(int correct, int wrong) =>
            Enumerable.Range(0, correct).Select(i => new AdjudicatedStatementMovement(Movement(-12000m, line: $"ok-{i}"), "6400"))
                .Concat(Enumerable.Range(0, wrong).Select(i => new AdjudicatedStatementMovement(Movement(-12000m, line: $"bad-{i}"), "6450")));

        var tooFew = StatementRulePromotionGate.Evaluate(candidate, History(5, 0));
        tooFew.CanPromote.Should().BeFalse();
        tooFew.Reasons.Should().Contain(r => r.Contains("at least 20"));

        // 20 of 20 correct: Wilson lower bound is about 0.839, below the 0.95 default.
        var perfectButSmall = StatementRulePromotionGate.Evaluate(candidate, History(20, 0));
        perfectButSmall.CanPromote.Should().BeFalse("a raw hit count is never enough");
        perfectButSmall.Replay.PrecisionLowerBound.Should().BeApproximately(0.8389m, 0.0005m);

        var enough = StatementRulePromotionGate.Evaluate(candidate, History(80, 0));
        enough.CanPromote.Should().BeTrue();

        var noisy = StatementRulePromotionGate.Evaluate(candidate, History(80, 6));
        noisy.CanPromote.Should().BeFalse();
        noisy.Replay.IncorrectLineIds.Should().HaveCount(6);
    }

    [Fact]
    public void PromotionGate_RefusesARuleThatIsAlreadyPromoted()
    {
        var decision = StatementRulePromotionGate.Evaluate(Rent(), []);

        decision.CanPromote.Should().BeFalse();
        decision.Reasons.Should().Contain("Only a candidate rule can be promoted.");
    }

    [Fact]
    public void WilsonLowerBound_MatchesHandComputedValues()
    {
        StatementRulePromotionGate.WilsonLowerBound(0, 0).Should().Be(0m);
        StatementRulePromotionGate.WilsonLowerBound(50, 100).Should().BeApproximately(0.4038m, 0.0005m);
    }

    [Fact]
    public void RulesSharingATarget_UseTheStrictestApprovalLimit()
    {
        // "rent" alone would not need approval at 12,000; "rent-strict" requires it above 10,000.
        var book = new StatementClassificationRuleBook([Rent(), Rent(id: "rent-strict", threshold: 10000m)]);

        var decision = book.Classify(Movement(-12000m));

        decision.Outcome.Should().Be(StatementClassificationOutcome.Proposed);
        decision.Proposal!.RuleId.Should().Be("rent-strict");
        decision.Proposal.RequiresApproval.Should().BeTrue();
        decision.MatchedRuleIds.Should().HaveCount(2);
    }

    [Fact]
    public void RuleWithoutAThreshold_GovernsAsTheStrictest()
    {
        var book = new StatementClassificationRuleBook([Rent(), Rent(id: "rent-always", threshold: null)]);

        book.Classify(Movement(-100m)).Proposal!.RequiresApproval.Should().BeTrue();
    }

    [Fact]
    public void RulesSharingATargetWithDifferentDimensions_AreAConflict()
    {
        var book = new StatementClassificationRuleBook(
        [
            Rent(dimensions: new Dictionary<string, string> { ["fund"] = "F1" }),
            Rent(id: "rent-f2", dimensions: new Dictionary<string, string> { ["fund"] = "F2" })
        ]);

        book.Classify(Movement(-12000m)).Outcome.Should().Be(StatementClassificationOutcome.Conflict);
    }

    [Fact]
    public void PromotedRuleWithoutGateEvidence_IsRefused()
    {
        var unproven = Rent() with { Promotion = null };
        var act = () => new StatementClassificationRuleBook([unproven]);
        act.Should().Throw<ArgumentException>().WithMessage("*promotion record*");

        var otherVersion = Rent() with { Promotion = Evidence("rent", version: 2) };
        var act2 = () => new StatementClassificationRuleBook([otherVersion]);
        act2.Should().Throw<ArgumentException>().WithMessage("*different rule or version*");

        var weak = Rent() with { Promotion = Evidence("rent") with { Replay = new StatementRuleReplay("rent", 1, 20, 20, 1m, 0.8389m, []) } };
        var act3 = () => new StatementClassificationRuleBook([weak]);
        act3.Should().Throw<ArgumentException>().WithMessage("*does not meet*");
    }

    [Fact]
    public void Promote_AttachesEvidenceThatTheRuleBookAccepts()
    {
        var history = Enumerable.Range(0, 80)
            .Select(i => new AdjudicatedStatementMovement(Movement(-12000m, line: $"ok-{i}"), "6400")).ToArray();

        var promoted = StatementRulePromotionGate.Promote(Rent(StatementClassificationRuleStatus.Candidate), history, "controller", PromotedAt);

        promoted.Status.Should().Be(StatementClassificationRuleStatus.Promoted);
        promoted.Promotion!.Replay.Matches.Should().Be(80);
        new StatementClassificationRuleBook([promoted]).Classify(Movement(-12000m)).Outcome.Should().Be(StatementClassificationOutcome.Proposed);

        var act = () => StatementRulePromotionGate.Promote(Rent(StatementClassificationRuleStatus.Candidate), history.Take(5), "controller", PromotedAt);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Gate_RefusesLimitsBelowItsFloor()
    {
        var act = () => StatementRulePromotionGate.Evaluate(Rent(StatementClassificationRuleStatus.Candidate), [], minimumMatches: 5);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
