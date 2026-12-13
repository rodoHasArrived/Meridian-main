using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;

namespace Meridian.Tests.FinancialOperations.Ledger;

/// <summary>
/// Comparison of two accounting-policy versions before the candidate is relied on. Every expected
/// rule change, routing outcome and finding is stated from the fixture (which rules each pack holds),
/// never by calling the selector or the comparer to compute the expectation.
/// </summary>
public sealed class AccountingPolicyVersionComparerTests
{
    private const string TradeFill = "execution.trade-fill";
    private const string Coupon = "bond.coupon-receipt";
    private const string Fee = "ManagementFee";

    private static readonly DateOnly Jan1 = new(2026, 1, 1);
    private static readonly DateOnly Jun30 = new(2026, 6, 30);
    private static readonly DateOnly Jul1 = new(2026, 7, 1);

    [Fact]
    public void IdenticalVersions_HaveNoChangesFindingsOrReviewRequirement()
    {
        var rules = new[] { Rule("fill", TradeFill), Rule("coupon", Coupon) };
        var baseline = Policy("v1", Jan1, Jun30, rules);
        var candidate = Policy("v1", Jan1, Jun30, rules);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        comparison.PolicyChanges.Should().BeEmpty();
        comparison.Rules.Should().OnlyContain(static rule => rule.Change == AccountingPolicyRuleChangeKindDto.Unchanged);
        comparison.Routing.Select(static r => (r.SourceEventType, r.Change)).Should().BeEquivalentTo(new[]
        {
            (Coupon, AccountingPolicyRoutingChangeDto.Unchanged),
            (TradeFill, AccountingPolicyRoutingChangeDto.Unchanged)
        });
        comparison.RequiresGovernanceReview.Should().BeFalse();
        comparison.HasCriticalFindings.Should().BeFalse();
        comparison.Statement.Should().Contain("Read-only");
    }

    [Fact]
    public void SuccessorVersion_ReportsAddedRemovedAndRevisedRulesAndTheirRouting()
    {
        // v1 routes trade fills and coupons; v2 changes the trade-fill journal template (new rule
        // version), drops the coupon rule and adds a management-fee rule.
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill, template: "tpl-fill-a"), Rule("coupon", Coupon)]);
        var candidate = Policy("v2", Jul1, null,
            [Rule("fill", TradeFill, template: "tpl-fill-b", version: "v2"), Rule("fee", Fee, treatment: AccountingTreatmentKindDto.Expense)]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        comparison.PolicyChanges.Select(static c => c.Field).Should().BeEquivalentTo(
            nameof(AccountingPolicyDto.EffectiveFrom), nameof(AccountingPolicyDto.EffectiveTo), nameof(AccountingPolicyRulePackDto.RulePackVersion));
        comparison.Rules.Select(static r => (r.RuleId, r.Change)).Should().Equal(
            ("coupon", AccountingPolicyRuleChangeKindDto.Removed),
            ("fee", AccountingPolicyRuleChangeKindDto.Added),
            ("fill", AccountingPolicyRuleChangeKindDto.Modified));
        comparison.Rules.Single(static r => r.RuleId == "fill").FieldChanges
            .Should().BeEquivalentTo(new[]
            {
                new AccountingPolicyFieldChangeDto(nameof(AccountingPolicyRuleDto.RuleVersion), "v1", "v2"),
                new AccountingPolicyFieldChangeDto(nameof(AccountingPolicyRuleDto.JournalTemplateId), "tpl-fill-a", "tpl-fill-b")
            });

        Routing(comparison, TradeFill).Change.Should().Be(AccountingPolicyRoutingChangeDto.RuleRevised);
        Routing(comparison, Fee).Change.Should().Be(AccountingPolicyRoutingChangeDto.NewlyResolved);
        var coupon = Routing(comparison, Coupon);
        coupon.Change.Should().Be(AccountingPolicyRoutingChangeDto.NewlyUnresolved);
        coupon.Candidate.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.NoMatch);

        comparison.Findings.Should().ContainSingle(static f => f.Code == "routing-newly-unresolved")
            .Which.Should().Match<AccountingPolicyComparisonFindingDto>(f =>
                f.Severity == AccountingPolicyComparisonSeverityDto.Critical && f.SourceEventType == Coupon && f.RuleId == "coupon");
        comparison.Findings.Should().Contain(static f => f.Code == "rule-removed" && f.RuleId == "coupon");
        comparison.Findings.Should().NotContain(static f => f.Code == "rule-changed-without-new-version");
        comparison.Findings.Should().NotContain(static f => f.Code.StartsWith("effective-window"), "v1 ends Jun 30 and v2 starts Jul 1");
        comparison.HasCriticalFindings.Should().BeTrue();
        comparison.RequiresGovernanceReview.Should().BeTrue();
    }

    [Fact]
    public void AutomaticPosting_CaseOnlyEventChangeShowsBothRoutes()
    {
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", "TradeFill", requiresApproval: false, autoPost: true)]);
        var candidate = Policy("v2", Jul1, null, [Rule("fill", "tradefill", version: "v2", requiresApproval: false, autoPost: true)]);
        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        Routing(comparison, "TradeFill").BaselineAuthorizesAutomaticPosting.Should().BeTrue();
        Routing(comparison, "TradeFill").CandidateAuthorizesAutomaticPosting.Should().BeFalse();
        Routing(comparison, "tradefill").CandidateAuthorizesAutomaticPosting.Should().BeTrue();
        Routing(comparison, "tradefill").BaselineAuthorizesAutomaticPosting.Should().BeFalse();
    }

    [Fact]
    public void EnablingAutomaticPosting_IsAGovernanceRelaxationAndGrantsAutomaticAuthority()
    {
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill), Rule("coupon", Coupon)]);
        var candidate = Policy("v2", Jul1, null,
            [Rule("fill", TradeFill, version: "v2", requiresApproval: false, autoPost: true), Rule("coupon", Coupon)]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        var fill = comparison.Rules.Single(static r => r.RuleId == "fill");
        fill.GovernanceEffect.Should().Be(AccountingPolicyGovernanceEffectDto.Relaxed);
        fill.GovernanceChanges.Should().BeEquivalentTo("Approval is no longer required.", "Automatic posting is now allowed.");

        var routing = Routing(comparison, TradeFill);
        routing.BaselineAuthorizesAutomaticPosting.Should().BeFalse();
        routing.CandidateAuthorizesAutomaticPosting.Should().BeTrue();
        Routing(comparison, Coupon).CandidateAuthorizesAutomaticPosting.Should().BeFalse();

        comparison.Findings.Where(static f => f.Severity == AccountingPolicyComparisonSeverityDto.Warning)
            .Select(static f => f.Code).Should().BeEquivalentTo("automatic-posting-granted", "governance-relaxed");
        comparison.HasCriticalFindings.Should().BeFalse();
        comparison.RequiresGovernanceReview.Should().BeTrue();
    }

    [Fact]
    public void WithdrawingAutomaticPosting_IsATighteningAndOnlyInformational()
    {
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill, requiresApproval: false, autoPost: true)]);
        var candidate = Policy("v2", Jul1, null, [Rule("fill", TradeFill, version: "v2")]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        comparison.Rules.Single().GovernanceEffect.Should().Be(AccountingPolicyGovernanceEffectDto.Tightened);
        comparison.Findings.Should().ContainSingle(static f => f.Code == "automatic-posting-withdrawn")
            .Which.Severity.Should().Be(AccountingPolicyComparisonSeverityDto.Info);
        comparison.Findings.Should().NotContain(static f => f.Severity != AccountingPolicyComparisonSeverityDto.Info);
    }

    [Fact]
    public void ConflictingCandidateRules_AreCriticalAndRouteNowhere()
    {
        // Fixture D: two candidate rules apply to the same trade fill with no precedence between them.
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill)]);
        var candidate = Policy("v2", Jul1, null, [Rule("fill", TradeFill), Rule("fill-alt", TradeFill)]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        var routing = Routing(comparison, TradeFill);
        routing.Candidate.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.Ambiguous);
        routing.Candidate.Rule.Should().BeNull();
        routing.Candidate.CandidateRuleIds.Should().BeEquivalentTo("fill", "fill-alt");
        routing.Change.Should().Be(AccountingPolicyRoutingChangeDto.NewlyUnresolved);
        comparison.Findings.Where(static f => f.Severity == AccountingPolicyComparisonSeverityDto.Critical)
            .Select(static f => f.Code).Should().BeEquivalentTo("candidate-duplicate-applicability", "candidate-routing-ambiguous");
    }

    [Fact]
    public void ChangingARuleWithoutBumpingItsVersion_IsFlaggedBecauseLineageRecordsTheVersion()
    {
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill, template: "tpl-a")]);
        var candidate = Policy("v2", Jul1, null, [Rule("fill", TradeFill, template: "tpl-b")]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        comparison.Findings.Should().ContainSingle(static f => f.Code == "rule-changed-without-new-version")
            .Which.Message.Should().Contain("JournalTemplateId").And.Contain("'v1'");
        Routing(comparison, TradeFill).Change.Should().Be(AccountingPolicyRoutingChangeDto.RuleRevised);
    }

    [Fact]
    public void IntersectingScopesOfEqualRank_IdentifyResolutionTieOnlyForSharedPostings()
    {
        var baseline = Policy("v1", Jan1, null, [Rule("fill", TradeFill)]);
        var candidate = Policy("v2", Jan1, null, [Rule("fill", TradeFill)]) with { FundProfileId = null, InstrumentId = "XYZ" };
        AccountingPolicyVersionComparer.Compare(baseline, candidate).Findings.Should()
            .ContainSingle(f => f.Code == "effective-window-tie" && f.Severity == AccountingPolicyComparisonSeverityDto.Critical);

        var disjoint = candidate with { FundProfileId = "fund-b", InstrumentId = null };
        AccountingPolicyVersionComparer.Compare(baseline, disjoint).Findings.Should().NotContain(f => f.Code == "effective-window-tie");
        var narrower = candidate with { FundProfileId = "fund-a" };
        AccountingPolicyVersionComparer.Compare(baseline, narrower).Findings.Should().NotContain(f => f.Code == "effective-window-tie");
    }

    [Fact]
    public void SameEffectiveDateAndDefaultFlag_IsACriticalResolutionTie()
    {
        var baseline = Policy("v1", Jan1, null, [Rule("fill", TradeFill)]);
        var candidate = Policy("v2", Jan1, null, [Rule("fill", TradeFill)]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        comparison.Findings.Should().ContainSingle(static f => f.Code == "effective-window-tie")
            .Which.Severity.Should().Be(AccountingPolicyComparisonSeverityDto.Critical);
    }

    [Fact]
    public void MidPeriodSuccessorThatLeavesTheBaselineOpen_OverlapsAndALaterStartLeavesAGap()
    {
        var openBaseline = Policy("v1", Jan1, null, [Rule("fill", TradeFill)]);
        var midYear = Policy("v2", Jul1, null, [Rule("fill", TradeFill)]);
        var overlap = AccountingPolicyVersionComparer.Compare(openBaseline, midYear);
        overlap.Findings.Should().ContainSingle(static f => f.Code == "effective-window-overlap")
            .Which.Severity.Should().Be(AccountingPolicyComparisonSeverityDto.Warning);

        var endsMay31 = Policy("v1", Jan1, new DateOnly(2026, 5, 31), [Rule("fill", TradeFill)]);
        var gap = AccountingPolicyVersionComparer.Compare(endsMay31, midYear);
        gap.Findings.Should().ContainSingle(static f => f.Code == "effective-window-gap")
            .Which.Message.Should().Contain("2026-06-01").And.Contain("2026-06-30");

        var backdated = AccountingPolicyVersionComparer.Compare(midYear, Policy("v3", Jan1, Jun30, [Rule("fill", TradeFill)]));
        backdated.Findings.Should().Contain(static f => f.Code == "candidate-backdated");
    }

    [Fact]
    public void CandidateThatOnlyHasACatchAll_IsReportedAsDefaultedAndNeverAutoPosts()
    {
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill, requiresApproval: false, autoPost: true), Rule("coupon", Coupon)]);
        var candidate = Policy("v2", Jul1, null, [Rule("catch-all", "ManualJournalEntry")]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        var fill = Routing(comparison, TradeFill);
        fill.Candidate.Basis.Should().Be(AccountingPolicyRuleSelectionBasisDto.SinglePackDefault);
        fill.Change.Should().Be(AccountingPolicyRoutingChangeDto.Rerouted);
        fill.CandidateAuthorizesAutomaticPosting.Should().BeFalse();
        comparison.Findings.Should().Contain(static f => f.Code == "routes-to-catch-all" && f.SourceEventType == TradeFill);
        comparison.Findings.Should().Contain(static f => f.Code == "automatic-posting-withdrawn" && f.SourceEventType == TradeFill);
    }

    [Fact]
    public void AdditionalSourceEventTypes_AreRoutedEvenWhenNoRuleNamesThem()
    {
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill), Rule("coupon", Coupon)]);
        var candidate = Policy("v2", Jul1, null, [Rule("fill", TradeFill), Rule("coupon", Coupon)]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate, ["fx.revaluation", " "]);

        var fx = Routing(comparison, "fx.revaluation");
        fx.Change.Should().Be(AccountingPolicyRoutingChangeDto.StillUnresolved);
        fx.Baseline.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.NoMatch);
        comparison.Routing.Should().HaveCount(3, "blank extra source types are ignored");
    }

    [Fact]
    public void DifferentAccountingBasis_IsABasisComparisonNotARevision()
    {
        var gaap = Policy("v1", Jan1, null, [Rule("fill", TradeFill)]);
        var tax = Policy("v1", Jan1, null, [Rule("fill", TradeFill)]) with { AccountingBasis = AccountingBasisKindDto.Tax };

        var comparison = AccountingPolicyVersionComparer.Compare(gaap, tax);

        comparison.Findings.Should().ContainSingle().Which.Code.Should().Be("accounting-basis-differs");
        comparison.PolicyChanges.Should().ContainSingle()
            .Which.Should().Be(new AccountingPolicyFieldChangeDto(nameof(AccountingPolicyDto.AccountingBasis), "Gaap", "Tax"));
    }

    [Fact]
    public void Comparison_DoesNotMutateEitherPolicy()
    {
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", TradeFill)]);
        var candidate = Policy("v2", Jul1, null, [Rule("fill", TradeFill, version: "v2", autoPost: true, requiresApproval: false)]);
        var baselineBefore = baseline with { };
        var candidateRules = candidate.RulePack!.Rules.ToArray();

        _ = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        baseline.Should().Be(baselineBefore);
        candidate.RulePack.Rules.Should().Equal(candidateRules);
    }

    [Fact]
    public void CasingChangeOfAnAutoPostingSource_ReportsTheGrantAndTheWithdrawalPerExactSpelling()
    {
        // Automatic-posting authority matches source spellings exactly; rule selection does not.
        var baseline = Policy("v1", Jan1, Jun30, [Rule("fill", "EXECUTION.TRADE-FILL", requiresApproval: false, autoPost: true)]);
        var candidate = Policy("v2", Jul1, null, [Rule("fill", TradeFill, version: "v2", requiresApproval: false, autoPost: true)]);

        var comparison = AccountingPolicyVersionComparer.Compare(baseline, candidate);

        comparison.Routing.Select(static r => r.SourceEventType).Should().BeEquivalentTo("EXECUTION.TRADE-FILL", TradeFill);
        var lower = Routing(comparison, TradeFill);
        lower.BaselineAuthorizesAutomaticPosting.Should().BeFalse();
        lower.CandidateAuthorizesAutomaticPosting.Should().BeTrue();
        var upper = Routing(comparison, "EXECUTION.TRADE-FILL");
        upper.BaselineAuthorizesAutomaticPosting.Should().BeTrue();
        upper.CandidateAuthorizesAutomaticPosting.Should().BeFalse();
        comparison.Findings.Should().Contain(static f => f.Code == "automatic-posting-granted" && f.SourceEventType == TradeFill);
        comparison.Findings.Should().Contain(static f => f.Code == "automatic-posting-withdrawn" && f.SourceEventType == "EXECUTION.TRADE-FILL");
    }

    [Fact]
    public void DifferentButIntersectingScopesOfEqualSpecificity_AreACriticalResolutionTie()
    {
        // Fund-only and instrument-only policies both apply to an XYZ posting for fund-a, each with
        // one scoped dimension, the same default flag and the same effective-from date.
        var fundScoped = Policy("v1", Jan1, null, [Rule("fill", TradeFill)]);
        var instrumentScoped = Policy("v2", Jan1, null, [Rule("fill", TradeFill)]) with { FundProfileId = null, InstrumentId = "XYZ" };

        var comparison = AccountingPolicyVersionComparer.Compare(fundScoped, instrumentScoped);

        comparison.Findings.Should().ContainSingle(static f => f.Code == "effective-window-tie")
            .Which.Severity.Should().Be(AccountingPolicyComparisonSeverityDto.Critical);
        comparison.Findings.Should().Contain(static f => f.Code == "scope-differs");
        comparison.HasCriticalFindings.Should().BeTrue();
    }

    [Fact]
    public void IntersectingScopesOfDifferentSpecificity_OverlapWithoutATie_AndDisjointScopesSkipWindowChecks()
    {
        var fundScoped = Policy("v1", Jan1, null, [Rule("fill", TradeFill)]);
        var fundAndInstrument = Policy("v2", Jan1, null, [Rule("fill", TradeFill)]) with { InstrumentId = "XYZ" };
        var otherFund = Policy("v3", Jan1, null, [Rule("fill", TradeFill)]) with { FundProfileId = "fund-b" };

        var nested = AccountingPolicyVersionComparer.Compare(fundScoped, fundAndInstrument);
        var disjoint = AccountingPolicyVersionComparer.Compare(fundScoped, otherFund);

        nested.Findings.Should().ContainSingle(static f => f.Code == "effective-window-overlap");
        nested.Findings.Should().NotContain(static f => f.Code == "effective-window-tie", "the instrument-scoped version is more specific");
        disjoint.Findings.Should().ContainSingle(static f => f.Code == "scope-differs");
        disjoint.Findings.Should().NotContain(static f => f.Code.StartsWith("effective-window"));
    }

    private static AccountingPolicyRoutingImpactDto Routing(AccountingPolicyComparisonDto comparison, string sourceEventType)
        => comparison.Routing.Single(r => r.SourceEventType == sourceEventType);

    private static AccountingPolicyRuleDto Rule(
        string id,
        string sourceEventType,
        string version = "v1",
        AccountingTreatmentKindDto treatment = AccountingTreatmentKindDto.General,
        string? template = null,
        bool requiresApproval = true,
        bool autoPost = false)
        => new(id, treatment, version, sourceEventType, template, RequiresEvidence: true, RequiresApproval: requiresApproval, AllowsAutoPosting: autoPost);

    private static AccountingPolicyDto Policy(string version, DateOnly from, DateOnly? to, IReadOnlyList<AccountingPolicyRuleDto> rules)
        => new("fund-a-gaap", AccountingBasisKindDto.Gaap, version, "Fund A GAAP", from, to, IsDefault: true, "{}",
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), FundProfileId: "fund-a",
            RulePack: new AccountingPolicyRulePackDto("fund-a.rules", version, rules));
}
