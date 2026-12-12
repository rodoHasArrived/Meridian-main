using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;

namespace Meridian.Tests.FinancialOperations.Ledger;

/// <summary>
/// Deterministic, explainable accounting-policy and policy-rule selection. Every expected outcome
/// here is stated from the fixture itself (which policy or rule the configuration names), never by
/// calling the selector to compute the expectation.
/// </summary>
public sealed class AccountingPolicySelectionGovernanceTests
{
    private static readonly DateOnly PeriodStart = new(2026, 1, 1);
    private static readonly DateOnly Midyear = new(2026, 7, 1);

    // ---------------------------------------------------------------- policy resolution

    [Fact]
    public async Task ResolvePolicy_TwoVersionsTieOnEveryRankingKey_IsAmbiguousAndSelectsNothing()
    {
        // Before: the tie was broken by ConcurrentDictionary enumeration order.
        var service = new AccountingPolicyService();
        await service.CreatePolicyAsync(FundPolicy("fund-tie", "v1", PeriodStart, isDefault: true));
        await service.CreatePolicyAsync(FundPolicy("fund-tie", "v2", PeriodStart, isDefault: true));
        var query = new AccountingPolicyQuery(AccountingBasisKindDto.Gaap, new DateOnly(2026, 3, 31), FundProfileId: "fund-a");

        var act = () => service.ResolvePolicyAsync(query);
        var explanation = await service.ExplainResolutionAsync(query);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>("existing fail-closed handlers keep rejecting"))
            .Which.Message.Should().Contain("ambiguous").And.Contain("fund-tie/v1").And.Contain("fund-tie/v2");
        explanation.Outcome.Should().Be(AccountingPolicyResolutionOutcomeDto.Ambiguous);
        explanation.SelectedPolicyId.Should().BeNull();
        explanation.Candidates.Where(static c => c.Status == AccountingPolicyCandidateStatusDto.Tied)
            .Select(static c => c.Version).Should().BeEquivalentTo("v1", "v2");
    }

    [Fact]
    public async Task ResolvePolicy_DifferentPolicyIdsTie_PolicyIdSpellingDoesNotDecide()
    {
        var service = new AccountingPolicyService();
        await service.CreatePolicyAsync(FundPolicy("aaa-policy", "v1", PeriodStart, isDefault: true));
        await service.CreatePolicyAsync(FundPolicy("zzz-policy", "v1", PeriodStart, isDefault: true));

        var explanation = await service.ExplainResolutionAsync(
            new AccountingPolicyQuery(AccountingBasisKindDto.Gaap, new DateOnly(2026, 3, 31), FundProfileId: "fund-a"));

        explanation.Outcome.Should().Be(AccountingPolicyResolutionOutcomeDto.Ambiguous);
        explanation.SelectedPolicyId.Should().BeNull();
    }

    [Fact]
    public async Task ResolvePolicy_PinnedVersionStillResolvesWhenUnpinnedQueryIsAmbiguous()
    {
        var service = new AccountingPolicyService();
        await service.CreatePolicyAsync(FundPolicy("fund-tie", "v1", PeriodStart, isDefault: true));
        await service.CreatePolicyAsync(FundPolicy("fund-tie", "v2", PeriodStart, isDefault: true));

        var pinned = await service.ResolvePolicyAsync(new AccountingPolicyQuery(
            AccountingBasisKindDto.Gaap, new DateOnly(2026, 3, 31), PolicyId: "fund-tie", FundProfileId: "fund-a", PolicyVersion: "v1"));

        pinned.Version.Should().Be("v1");
    }

    [Fact]
    public async Task ResolvePolicy_MidyearRevision_AppliesToLaterDatesAndLeavesEarlierDatesOnTheOriginalRevision()
    {
        // Fixture F (policy level): revision B becomes effective midway through the year.
        var service = new AccountingPolicyService();
        await service.CreatePolicyAsync(FundPolicy("fund-a-gaap", "rev-a", PeriodStart, isDefault: true));
        await service.CreatePolicyAsync(FundPolicy("fund-a-gaap", "rev-b", Midyear, isDefault: true));

        var before = await service.ResolvePolicyAsync(new AccountingPolicyQuery(AccountingBasisKindDto.Gaap, new DateOnly(2026, 6, 30), FundProfileId: "fund-a"));
        var after = await service.ResolvePolicyAsync(new AccountingPolicyQuery(AccountingBasisKindDto.Gaap, new DateOnly(2026, 7, 1), FundProfileId: "fund-a"));
        var explanation = await service.ExplainResolutionAsync(new AccountingPolicyQuery(AccountingBasisKindDto.Gaap, new DateOnly(2026, 8, 15), FundProfileId: "fund-a"));

        before.Version.Should().Be("rev-a");
        after.Version.Should().Be("rev-b");
        explanation.Candidates.Single(static c => c.Version == "rev-a").Status.Should().Be(AccountingPolicyCandidateStatusDto.OutRanked);
        explanation.Candidates.Single(static c => c.Version == "rev-a").Reasons.Single().Should().Contain("superseded");
    }

    [Fact]
    public async Task CreatePolicy_ResubmittingIdenticalContent_IsIdempotent()
    {
        var service = new AccountingPolicyService();
        var first = await service.CreatePolicyAsync(FundPolicy("fund-a-gaap", "v1", PeriodStart, isDefault: true));

        var second = await service.CreatePolicyAsync(FundPolicy("fund-a-gaap", "v1", PeriodStart, isDefault: true));

        second.Should().BeSameAs(first);
    }

    [Fact]
    public async Task CreatePolicy_EndingBeforeItBegins_IsRejected()
    {
        var service = new AccountingPolicyService();

        var act = () => service.CreatePolicyAsync(FundPolicy("fund-a-gaap", "v1", Midyear, isDefault: true) with { EffectiveTo = PeriodStart });

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ExplainResolution_SeededPrimaryPolicies_SelectsLegacyDefaultAndSaysWhyOthersLost()
    {
        var service = new AccountingPolicyService();

        var explanation = await service.ExplainResolutionAsync(new AccountingPolicyQuery(AccountingBasisKindDto.Primary, new DateOnly(2026, 3, 31)));

        explanation.Outcome.Should().Be(AccountingPolicyResolutionOutcomeDto.Selected);
        explanation.SelectedPolicyId.Should().Be("legacy-v1");
        explanation.EffectiveDateFromClock.Should().BeFalse();
        explanation.Candidates.Where(static c => c.PolicyId.StartsWith("consolidation-v", StringComparison.Ordinal))
            .Should().OnlyContain(c => c.Status == AccountingPolicyCandidateStatusDto.OutRanked && c.Reasons[0].Contains("Not a default policy"));
        explanation.Candidates.Single(static c => c.PolicyId == "gaap-default-v1").Status.Should().Be(AccountingPolicyCandidateStatusDto.Excluded);
    }

    [Fact]
    public async Task ResolvePolicy_NothingEffective_ReportsNoMatchWithExclusionReasons()
    {
        var service = new AccountingPolicyService();
        await service.CreatePolicyAsync(FundPolicy("fund-a-gaap", "v1", Midyear, isDefault: true));

        var query = new AccountingPolicyQuery(AccountingBasisKindDto.Gaap, new DateOnly(2026, 3, 31), PolicyId: "fund-a-gaap", FundProfileId: "fund-a");
        var act = () => service.ResolvePolicyAsync(query);
        var explanation = await service.ExplainResolutionAsync(query);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        explanation.Outcome.Should().Be(AccountingPolicyResolutionOutcomeDto.NoMatch);
        explanation.Candidates.Single(static c => c.PolicyId == "fund-a-gaap").Reasons
            .Should().ContainSingle(static reason => reason.StartsWith("Not yet effective", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- rule selection

    [Fact]
    public void SelectRule_TwoRulesMatchTheSameTreatment_IsAmbiguousNotFirstInPack()
    {
        // Fixture D: two applicable rules, no precedence between them.
        var policy = Policy(
            Rule("accrual.custodian", AccountingTreatmentKindDto.Accrual, "CustodianInterestAccrual"),
            Rule("accrual.loan", AccountingTreatmentKindDto.Accrual, "LoanInterestAccrual"));

        var selection = AccountingPolicyRuleSelector.Select(policy, new(TreatmentKind: AccountingTreatmentKindDto.Accrual));

        selection.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.Ambiguous);
        selection.Rule.Should().BeNull();
        selection.CandidateRuleIds.Should().Equal("accrual.custodian", "accrual.loan");
    }

    [Fact]
    public void SelectRule_TreatmentAndSourceEventTogetherNarrowToOneRule()
    {
        var policy = Policy(
            Rule("accrual.custodian", AccountingTreatmentKindDto.Accrual, "CustodianInterestAccrual"),
            Rule("accrual.loan", AccountingTreatmentKindDto.Accrual, "LoanInterestAccrual"));

        var selection = AccountingPolicyRuleSelector.Select(policy, new(TreatmentKind: AccountingTreatmentKindDto.Accrual, SourceEventType: "LoanInterestAccrual"));

        selection.IsSelected.Should().BeTrue();
        selection.Rule!.RuleId.Should().Be("accrual.loan");
        selection.Basis.Should().Be(AccountingPolicyRuleSelectionBasisDto.TreatmentAndSourceEvent);
    }

    [Fact]
    public void SelectRule_RequestedRuleIdMissing_IsNoMatchAndNoOtherRuleIsSubstituted()
    {
        var policy = Policy(
            Rule("accrual.custodian", AccountingTreatmentKindDto.Accrual, "CustodianInterestAccrual"),
            Rule("fee.management", AccountingTreatmentKindDto.Expense, "ManagementFee"));

        var selection = AccountingPolicyRuleSelector.Select(policy, new(RuleId: "accrual.does-not-exist", TreatmentKind: AccountingTreatmentKindDto.Accrual));

        selection.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.NoMatch);
        selection.Rule.Should().BeNull();
    }

    [Fact]
    public void SelectRule_RequestedRuleContradictsRequestedTreatment_IsConflicting()
    {
        var policy = Policy(
            Rule("accrual.custodian", AccountingTreatmentKindDto.Accrual, "CustodianInterestAccrual"),
            Rule("fee.management", AccountingTreatmentKindDto.Expense, "ManagementFee"));

        var selection = AccountingPolicyRuleSelector.Select(policy, new(RuleId: "fee.management", TreatmentKind: AccountingTreatmentKindDto.Accrual));

        selection.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.Conflicting);
        selection.Reason.Should().Contain("treatment Expense differs from requested Accrual");
    }

    [Fact]
    public void SelectRule_ValidatedRulePackReference_SelectsByIdButStillNeverSubstitutes()
    {
        // Forward and reversal amortization rules share treatment and source event type; only the
        // rule-pack reference distinguishes them. Before, the draft stamped the first rule for both.
        var policy = Policy(
            Rule("canonical-amortization", AccountingTreatmentKindDto.General, "AssetAccounting.DepreciationAmortization"),
            Rule("canonical-amortization-reversal", AccountingTreatmentKindDto.General, "AssetAccounting.DepreciationAmortization"));

        var unreferenced = AccountingPolicyRuleSelector.Select(policy,
            new(TreatmentKind: AccountingTreatmentKindDto.General, SourceEventType: "AssetAccounting.DepreciationAmortization"));
        var referenced = AccountingPolicyRuleSelector.Select(policy,
            new("canonical-amortization-reversal", AccountingTreatmentKindDto.General, "AssetAccounting.DepreciationAmortization", RuleIdFromValidatedRulePackReference: true));
        var crossEvent = AccountingPolicyRuleSelector.Select(policy,
            new("canonical-amortization-reversal", AccountingTreatmentKindDto.General, "AssetAccounting.Disposal", RuleIdFromValidatedRulePackReference: true));
        var missing = AccountingPolicyRuleSelector.Select(policy,
            new("canonical-amortization-v0", RuleIdFromValidatedRulePackReference: true));

        unreferenced.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.Ambiguous);
        referenced.Rule!.RuleId.Should().Be("canonical-amortization-reversal");
        crossEvent.Rule!.RuleId.Should().Be("canonical-amortization-reversal", "a rule-pack reference binds by id");
        missing.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.NoMatch);
    }

    [Fact]
    public void SelectRule_MultiRulePackWithNoMatch_IsNoMatchRatherThanFirstRule()
    {
        // Fixture I: a treatment with no established methodology in this pack.
        var policy = Policy(
            Rule("accrual.custodian", AccountingTreatmentKindDto.Accrual, "CustodianInterestAccrual"),
            Rule("fee.management", AccountingTreatmentKindDto.Expense, "ManagementFee"));

        var selection = AccountingPolicyRuleSelector.Select(policy, new(TreatmentKind: AccountingTreatmentKindDto.EquityMethodInvestment));

        selection.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.NoMatch);
    }

    [Fact]
    public void SelectRule_SingleRulePack_IsReportedAsTheCatchAllDefaultNotASpecificMatch()
    {
        var policy = Policy(Rule("legacy.default", AccountingTreatmentKindDto.General, "ManualJournalEntry"));

        var selection = AccountingPolicyRuleSelector.Select(policy, new(TreatmentKind: AccountingTreatmentKindDto.Accrual, SourceEventType: "bond.coupon"));

        selection.IsSelected.Should().BeTrue();
        selection.Rule!.RuleId.Should().Be("legacy.default");
        selection.Basis.Should().Be(AccountingPolicyRuleSelectionBasisDto.SinglePackDefault);
    }

    [Fact]
    public void RequireAutomaticPostingRule_NeverAcceptsTheCatchAllDefault()
    {
        var policy = Policy(Rule("legacy.default", AccountingTreatmentKindDto.General, "ManualJournalEntry", autoPost: true));

        var act = () => AccountingPolicyRuleSelector.RequireAutomaticPostingRule(policy, "execution.trade-fill");

        act.Should().Throw<InvalidOperationException>().WithMessage("*execution.trade-fill*");
    }

    [Fact]
    public void RequireAutomaticPostingRule_AcceptsTheUniqueEvidenceBackedAutoPostingRule()
    {
        var policy = Policy(
            Rule("fill", AccountingTreatmentKindDto.General, "execution.trade-fill", autoPost: true),
            Rule("commission", AccountingTreatmentKindDto.Expense, "execution.trade-commission", autoPost: true));

        AccountingPolicyRuleSelector.RequireAutomaticPostingRule(policy, "execution.trade-fill").RuleId.Should().Be("fill");
    }

    [Fact]
    public void RequireAutomaticPostingRule_CaseVariantDuplicateRule_IsRefused()
    {
        var policy = Policy(
            Rule("fill", AccountingTreatmentKindDto.General, "execution.trade-fill", autoPost: true),
            Rule("fill-shadow", AccountingTreatmentKindDto.General, "Execution.Trade-Fill", autoPost: true));

        var act = () => AccountingPolicyRuleSelector.RequireAutomaticPostingRule(policy, "execution.trade-fill");

        act.Should().Throw<InvalidOperationException>();
    }

    // ---------------------------------------------------------------- journal-draft consumer

    [Fact]
    public async Task BuildDraft_AmbiguousRules_ProducesNoWriteAndAnActionableIssue()
    {
        var policies = new AccountingPolicyService();
        await policies.CreatePolicyAsync(FundPolicy("fund-a-gaap", "v1", PeriodStart, isDefault: true,
            Rule("accrual.custodian", AccountingTreatmentKindDto.Accrual, "CustodianInterestAccrual"),
            Rule("accrual.loan", AccountingTreatmentKindDto.Accrual, "LoanInterestAccrual")));
        var service = new AccountingJournalDraftService(policies, new AccountingBasisProjectionService(policies));

        var draft = await service.BuildDraftAsync(Request(treatment: AccountingTreatmentKindDto.Accrual));

        draft.Write.Should().BeNull();
        draft.CanSubmitForApproval.Should().BeFalse();
        draft.RuleSelection!.Outcome.Should().Be(AccountingPolicyRuleSelectionOutcomeDto.Ambiguous);
        draft.ValidationIssues.Should().Contain(static issue => issue.Code == "ACCOUNTING_POLICY_RULE_AMBIGUOUS"
            && issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
    }

    [Fact]
    public async Task BuildDraft_RequestedRuleMissing_DoesNotStampAnotherRulesLineage()
    {
        // Before: the pack's first rule was used, and its id was written to the journal lineage.
        var policies = new AccountingPolicyService();
        await policies.CreatePolicyAsync(FundPolicy("fund-a-gaap", "v1", PeriodStart, isDefault: true,
            Rule("accrual.custodian", AccountingTreatmentKindDto.Accrual, "CustodianInterestAccrual"),
            Rule("fee.management", AccountingTreatmentKindDto.Expense, "ManagementFee")));
        var service = new AccountingJournalDraftService(policies, new AccountingBasisProjectionService(policies));

        var draft = await service.BuildDraftAsync(Request(ruleId: "accrual.retired"));

        draft.Write.Should().BeNull();
        draft.Rule.Should().BeNull();
        draft.ValidationIssues.Should().Contain(static issue => issue.Code == "ACCOUNTING_POLICY_RULE_NOT_FOUND");
    }

    [Fact]
    public async Task BuildDraft_SimpleInvestmentPurchase_StampsTheSelectedRuleAndBalancesIndependently()
    {
        // Fixture A: cash-settled purchase, no fees or accrued interest. Expected journal stated
        // directly: Dr investment 10,000 / Cr cash 10,000.
        var policies = new AccountingPolicyService();
        await policies.CreatePolicyAsync(FundPolicy("fund-a-gaap", "v1", PeriodStart, isDefault: true,
            Rule("purchase.cash-settled", AccountingTreatmentKindDto.General, "SecurityPurchase"),
            Rule("fee.management", AccountingTreatmentKindDto.Expense, "ManagementFee")));
        var service = new AccountingJournalDraftService(policies, new AccountingBasisProjectionService(policies));

        var draft = await service.BuildDraftAsync(Request(sourceEventType: "SecurityPurchase",
            lines:
            [
                new(new LedgerAccount("Investments", LedgerAccountType.Asset), 10_000m, 0m),
                new(new LedgerAccount("Cash", LedgerAccountType.Asset), 0m, 10_000m)
            ]));

        draft.Write.Should().NotBeNull();
        draft.Write!.RuleId.Should().Be("purchase.cash-settled");
        draft.Write.AccountingPolicyId.Should().Be("fund-a-gaap");
        draft.Write.AccountingPolicyVersion.Should().Be("v1");
        draft.RuleSelection!.Basis.Should().Be(AccountingPolicyRuleSelectionBasisDto.SourceEventType);
        draft.Write.Entry.Lines.Single(static l => l.Account.Name == "Investments").Debit.Should().Be(10_000m);
        draft.Write.Entry.Lines.Single(static l => l.Account.Name == "Cash").Credit.Should().Be(10_000m);
        draft.TotalDebits.Should().Be(10_000m);
        draft.TotalCredits.Should().Be(10_000m);
    }

    [Fact]
    public async Task BuildDraft_SeededSingleRulePolicy_KeepsItsCatchAllRuleAndSaysItDefaulted()
    {
        var policies = new AccountingPolicyService();
        var service = new AccountingJournalDraftService(policies, new AccountingBasisProjectionService(policies));

        // The seeded GAAP pack's only rule is an Accrual/ManualJournalEntry rule; this request names
        // neither, so the rule applies as the catch-all.
        var draft = await service.BuildDraftAsync(Request(treatment: AccountingTreatmentKindDto.EquityMethodInvestment) with
        {
            AccountingBasis = AccountingBasisKindDto.Gaap,
            FundProfileId = null
        });

        draft.Rule!.RuleId.Should().Be("gaap-default-v1.default");
        draft.Write.Should().NotBeNull();
        draft.ValidationIssues.Should().Contain(static issue => issue.Code == "ACCOUNTING_POLICY_RULE_DEFAULTED"
            && issue.Severity == AccountingConfigurationValidationSeverityDto.Info);
    }

    // ---------------------------------------------------------------- independent journal fixture

    [Fact]
    public void MixedLoanPayment_AgainstAccruedInterest_RelievesTheReceivableAndRecognizesNoIncomeAgain()
    {
        // Fixture C (accrued-interest variant): a 1,200 payment = 1,000 principal + 200 interest that
        // was already accrued. Expected: Dr Cash 1,200 / Cr AccruedInterestReceivable 200 /
        // Cr LoanPrincipal 1,000, and no interest-income line.
        using var payload = JsonDocument.Parse("""
            {"amount":1200,"resolution":{"excessToPrincipal":0,"excessToPrepaidInterest":0,"unappliedAmount":0,
             "prepaymentPenaltyCharged":0,
             "breakdown":{"toInterest":200,"toCommitmentFee":0,"toFees":0,"toPenalty":0,"toPrincipal":1000}}}
            """);

        var lines = DirectLendingJournalLines.ForMixedPayment(payload.RootElement);

        lines.Should().HaveCount(3);
        lines.Should().ContainSingle(static l => l.Account == "Cash" && l.Debit == 1_200m && l.Credit == 0m);
        lines.Should().ContainSingle(static l => l.Account.StartsWith("AccruedInterestReceivable", StringComparison.Ordinal) && l.Credit == 200m);
        lines.Should().ContainSingle(static l => l.Account.StartsWith("LoanPrincipal", StringComparison.Ordinal) && l.Credit == 1_000m);
        lines.Should().NotContain(static l => l.Account.Contains("InterestIncome", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- fixtures

    private static CreateAccountingPolicyRequest FundPolicy(
        string policyId,
        string version,
        DateOnly effectiveFrom,
        bool isDefault,
        params AccountingPolicyRuleDto[] rules)
        => new(
            AccountingBasisKindDto.Gaap,
            policyId,
            version,
            $"{policyId} {version}",
            effectiveFrom,
            IsDefault: isDefault,
            FundProfileId: "fund-a",
            RulePack: new AccountingPolicyRulePackDto(
                $"{policyId}.rules",
                version,
                rules.Length > 0 ? rules : [Rule($"{policyId}.general", AccountingTreatmentKindDto.General, "ManualJournalEntry")]));

    private static AccountingPolicyDto Policy(params AccountingPolicyRuleDto[] rules)
        => new("selector-policy", AccountingBasisKindDto.Gaap, "v1", "Selector policy", PeriodStart, null, true, "{}",
            DateTimeOffset.UnixEpoch, RulePack: new AccountingPolicyRulePackDto("selector.rules", "v1", rules));

    private static AccountingPolicyRuleDto Rule(string ruleId, AccountingTreatmentKindDto treatment, string sourceEventType, bool autoPost = false)
        => new(ruleId, treatment, "v1", sourceEventType, RequiresEvidence: true, RequiresApproval: !autoPost, AllowsAutoPosting: autoPost);

    private static AccountingJournalDraftRequest Request(
        string? ruleId = null,
        AccountingTreatmentKindDto? treatment = null,
        string? sourceEventType = null,
        IReadOnlyList<AccountingJournalDraftLineRequest>? lines = null)
        => new(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            new DateTimeOffset(2026, 3, 31, 21, 0, 0, TimeSpan.Zero),
            "Governed selection fixture",
            lines ??
            [
                new(new LedgerAccount("Accrued Interest Receivable", LedgerAccountType.Asset), 500m, 0m),
                new(new LedgerAccount("Interest Income", LedgerAccountType.Revenue), 0m, 500m)
            ],
            AccountingBasisKindDto.Gaap,
            new DateOnly(2026, 3, 31),
            FundProfileId: "fund-a",
            RuleId: ruleId,
            TreatmentKind: treatment,
            SourceEventType: sourceEventType,
            LedgerBookId: Guid.Parse("33333333-3333-3333-3333-333333333333"),
            EvidenceLinks: ["evidence://synthetic/governed-selection"]);
}
