using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Retained configuration revisions, the retained-rule-version activation control, and rule-change
/// impact assessment.
/// </summary>
/// <remarks>
/// Every expected journal below is written out by hand from the stated synthetic event and the
/// stated rule mapping; no expectation is produced by the evaluator under test.
/// </remarks>
public sealed class AccountingConfigurationRevisionTests
{
    private const string Fund = "fund-revisions";
    private const string Purchase = "SecurityPurchase";
    private const string CouponCollection = "AccruedCouponCollection";
    private static readonly string[] ActivationEvidence = ["evidence://accounting/configuration/activation-approval"];

    [Fact]
    public async Task Activation_retains_an_immutable_revision_of_the_active_content()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);

        var activated = await ActivateAsync(service);

        var revisions = await service.ListConfigurationRevisionsAsync(Fund);
        revisions.Should().ContainSingle();
        var summary = revisions[0];
        summary.ConfigurationVersion.Should().Be(activated.ConfigurationVersion);
        summary.Capture.Should().Be(AccountingConfigurationRevisionCaptureDto.Activation);
        summary.PostingRuleCount.Should().Be(2);

        var revision = await service.GetConfigurationRevisionAsync(Fund, activated.ConfigurationVersion);
        revision.Should().NotBeNull();
        AccountingConfigurationRevisions.IsContentIntact(revision!).Should().BeTrue();
        revision!.RuleDefinitions.Select(static item => (item.RuleId, item.RuleVersion))
            .Should().BeEquivalentTo(new[] { ("rule-coupon-collection", "v1"), ("rule-security-purchase", "v1") });
        revision.PostingRules.Single(static rule => rule.RuleId == "rule-security-purchase").GeneratedPostings
            .Select(static line => (line.AccountPath, line.Side))
            .Should().Equal(("Assets:Investments", AccountingTemplateLineSideDto.Debit), ("Assets:Cash", AccountingTemplateLineSideDto.Credit));
    }

    [Fact]
    public async Task Fixture_F_a_rule_revision_leaves_the_historical_revision_and_its_mapping_intact()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        var revisionA = await ActivateAsync(service);
        var retainedA = await service.GetConfigurationRevisionAsync(Fund, revisionA.ConfigurationVersion);

        await UpsertRuleAsync(service, PurchaseRule("v2", debitAccount: "Assets:Investments Restricted"));
        await UpsertPurchaseTestAsync(service, "v2", "Assets:Investments Restricted");
        var revisionB = await ActivateAsync(service);

        revisionB.ConfigurationVersion.Should().NotBe(revisionA.ConfigurationVersion);
        var revisions = await service.ListConfigurationRevisionsAsync(Fund);
        revisions.Select(static item => item.ConfigurationVersion)
            .Should().Equal(revisionA.ConfigurationVersion, revisionB.ConfigurationVersion);

        var historical = await service.GetConfigurationRevisionAsync(Fund, revisionA.ConfigurationVersion);
        historical!.ContentDigest.Should().Be(retainedA!.ContentDigest);
        var historicalRule = historical.PostingRules.Single(static rule => rule.RuleId == "rule-security-purchase");
        historicalRule.RuleVersion.Should().Be("v1");
        historicalRule.GeneratedPostings.Single(static line => line.Side == AccountingTemplateLineSideDto.Debit)
            .AccountPath.Should().Be("Assets:Investments");

        // A new eligible event evaluates under revision B: Dr Investments Restricted 10,000 / Cr Cash 10,000.
        var dryRun = await service.DryRunPostingRuleAsync(PurchaseEvent(10_000m));
        dryRun.IsPostingBalanced.Should().BeTrue();
        dryRun.GeneratedPostingLines.Select(static line => (line.AccountPath, line.Side, line.Amount, line.Currency))
            .Should().BeEquivalentTo(new[]
            {
                ("Assets:Investments Restricted", AccountingTemplateLineSideDto.Debit, 10_000m, "USD"),
                ("Assets:Cash", AccountingTemplateLineSideDto.Credit, 10_000m, "USD"),
            });
    }

    [Fact]
    public async Task Activation_refuses_a_retained_rule_version_redefined_in_place()
    {
        var store = new InMemoryAccountingConfigurationStore();
        var audit = new InMemoryAccountingActionAuditStore();
        var service = new AccountingConfigurationService(store, audit, revisionStore: store);
        await SeedAsync(service);
        await ActivateAsync(service);

        // Same label "v1", different debit account: journals already posted as v1 would become
        // unexplainable. The saved regression is updated too, so it is not what blocks activation.
        await UpsertRuleAsync(service, PurchaseRule("v1", debitAccount: "Assets:Investments Restricted"));
        await UpsertPurchaseTestAsync(service, "v1", "Assets:Investments Restricted");
        var redefined = async () => await ActivateAsync(service);
        await redefined.Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation issues*");
        (await service.ListConfigurationRevisionsAsync(Fund)).Should().ContainSingle();

        // Control: the same workspace activates when no revision history is consulted, so the
        // refusal above is the retained-version check and nothing else.
        var withoutHistory = new AccountingConfigurationService(store, audit);
        (await ActivateAsync(withoutHistory)).Status.Should().Be(AccountingConfigurationStatusDto.Active);

        // Labelling the change as a new version is accepted by the governed service. The
        // in-place activation above is retained as it was active, before v2 supersedes it.
        await UpsertRuleAsync(service, PurchaseRule("v2", debitAccount: "Assets:Investments Restricted"));
        await UpsertPurchaseTestAsync(service, "v2", "Assets:Investments Restricted");
        var activated = await ActivateAsync(service);
        activated.Status.Should().Be(AccountingConfigurationStatusDto.Active);
        (await service.ListConfigurationRevisionsAsync(Fund)).Select(static item => item.Capture).Should().Equal(
            AccountingConfigurationRevisionCaptureDto.Activation,
            AccountingConfigurationRevisionCaptureDto.SupersededActiveWorkspace,
            AccountingConfigurationRevisionCaptureDto.Activation);
    }

    [Fact]
    public async Task An_active_configuration_without_an_activation_capture_is_retained_before_a_draft_supersedes_it()
    {
        var store = new InMemoryAccountingConfigurationStore();
        var audit = new InMemoryAccountingActionAuditStore();
        // Activated by a composition without revision retention (an older build, or an interrupted capture).
        var legacy = new AccountingConfigurationService(store, audit);
        await SeedAsync(legacy);
        var activated = await ActivateAsync(legacy);
        (await store.ListRevisionsAsync(Fund)).Should().BeEmpty();

        var service = new AccountingConfigurationService(store, audit, revisionStore: store);
        await UpsertRuleAsync(service, PurchaseRule("v2", debitAccount: "Assets:Investments Restricted"));

        var revision = (await store.ListRevisionsAsync(Fund)).Should().ContainSingle().Subject;
        revision.ConfigurationVersion.Should().Be(activated.ConfigurationVersion);
        revision.Capture.Should().Be(AccountingConfigurationRevisionCaptureDto.SupersededActiveWorkspace);
        // The retained content is what was active, not the edit that superseded it.
        revision.PostingRules.Single(static rule => rule.RuleId == "rule-security-purchase").RuleVersion.Should().Be("v1");
        revision.PostingRules.Single(static rule => rule.RuleId == "rule-security-purchase").GeneratedPostings
            .Should().Contain(static line => line.AccountPath == "Assets:Investments");

        // A second draft edit does not capture the draft.
        await UpsertRuleAsync(service, PurchaseRule("v3", debitAccount: "Assets:Investments"));
        (await store.ListRevisionsAsync(Fund)).Should().ContainSingle();
    }

    [Fact]
    public async Task Impact_reports_a_mapping_change_as_a_changed_journal_against_the_active_revision()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        var active = await ActivateAsync(service);
        await UpsertRuleAsync(service, PurchaseRule("v2", debitAccount: "Assets:Investments Restricted"));

        var impact = await service.AssessConfigurationImpactAsync(new AccountingConfigurationImpactRequestDto(Fund, "reviewer"));

        impact.Baseline!.ConfigurationVersion.Should().Be(active.ConfigurationVersion);
        impact.CandidateStatus.Should().Be(AccountingConfigurationStatusDto.Draft);
        impact.CandidateMatchesBaseline.Should().BeFalse();
        impact.RuleChanges.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            RuleId = "rule-security-purchase",
            Change = AccountingRuleDefinitionChangeKindDto.Revised,
            BaselineRuleVersion = "v1",
            CandidateRuleVersion = "v2",
        });
        impact.AccountChanges.Should().BeEmpty("the restricted account already existed; only the rule's mapping changed");

        var purchase = impact.Scenarios.Single(static item => item.ScenarioId == "purchase-10000");
        purchase.Impact.Should().Be(AccountingScenarioImpactKindDto.JournalChanged);
        purchase.BaselineSelectedRuleVersion.Should().Be("v1");
        purchase.CandidateSelectedRuleVersion.Should().Be("v2");
        purchase.LineDifferences.Should().BeEquivalentTo(new[]
        {
            new AccountingScenarioLineDifferenceDto("Assets:Investments", AccountingTemplateLineSideDto.Debit, "USD", 10_000m, null),
            new AccountingScenarioLineDifferenceDto("Assets:Investments Restricted", AccountingTemplateLineSideDto.Debit, "USD", null, 10_000m),
        });

        // Fixture B: the coupon rule did not change, so collecting the $500 receivable is unaffected.
        var coupon = impact.Scenarios.Single(static item => item.ScenarioId == "coupon-collection-500");
        coupon.Impact.Should().Be(AccountingScenarioImpactKindDto.Unchanged);
        coupon.LineDifferences.Should().BeEmpty();
        impact.ChangedScenarioCount.Should().Be(1);
    }

    [Fact]
    public async Task Fixture_E_a_draft_mapping_to_an_unmapped_account_is_reported_newly_blocked_and_posts_nothing()
    {
        var (service, audit) = CreateService();
        await SeedAsync(service);
        await ActivateAsync(service);
        await UpsertRuleAsync(service, PurchaseRule("v2", debitAccount: "Assets:Unmapped Holding"));
        var before = await service.GetWorkspaceAsync(Fund);
        var auditCount = (await audit.ListAsync(Fund)).Count;

        var impact = await service.AssessConfigurationImpactAsync(new AccountingConfigurationImpactRequestDto(Fund, "reviewer"));

        var purchase = impact.Scenarios.Single(static item => item.ScenarioId == "purchase-10000");
        purchase.Impact.Should().Be(AccountingScenarioImpactKindDto.NewlyBlocked);
        purchase.BaselinePostable.Should().BeTrue();
        purchase.CandidatePostable.Should().BeFalse();
        purchase.CandidateBlockingIssueCodes.Should().Contain("rule.generated-account-missing");
        impact.NewlyBlockedScenarioCount.Should().Be(1);

        // Assessment is read-only: no audit event, no configuration change, no revision.
        var after = await service.GetWorkspaceAsync(Fund);
        after.ConfigurationVersion.Should().Be(before.ConfigurationVersion);
        after.Status.Should().Be(AccountingConfigurationStatusDto.Draft);
        (await audit.ListAsync(Fund)).Should().HaveCount(auditCount);
        (await service.ListConfigurationRevisionsAsync(Fund)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("Expense", "Investments", null, AccountingChartAccountChangeKindDto.AccountTypeChanged)]
    [InlineData("Asset", "Investments", "restricted-custody", AccountingChartAccountChangeKindDto.BindingChanged)]
    [InlineData("Asset", "Equity holdings", null, AccountingChartAccountChangeKindDto.BindingChanged)]
    public async Task Impact_identifies_a_used_chart_mapping_change_even_when_purchase_amounts_match(
        string draftType, string draftName, string? custodyAccount, AccountingChartAccountChangeKindDto expectedChange)
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        await ActivateAsync(service);
        var investment = Chart().Single(node => node.NodeId == "investments");
        await service.UpsertChartNodeAsync(new(Fund,
            investment with { AccountType = draftType, AccountName = draftName, FinancialAccountId = custodyAccount }, "maker"));

        var impact = await service.AssessConfigurationImpactAsync(new(Fund, "reviewer"));

        var purchase = impact.Scenarios.Single(item => item.ScenarioId == "purchase-10000");
        purchase.Impact.Should().Be(AccountingScenarioImpactKindDto.AccountMappingChanged);
        purchase.LineDifferences.Should().BeEmpty();
        purchase.AffectedAccountMappings.Should().ContainSingle().Which.Should().Be(
            new AccountingChartAccountChangeDto("Assets:Investments", expectedChange, "Asset", draftType)
            {
                BaselineBinding = new("Investments", null, null),
                CandidateBinding = new(draftName, null, custodyAccount),
            });
        var coupon = impact.Scenarios.Single(item => item.ScenarioId == "coupon-collection-500");
        coupon.Impact.Should().Be(AccountingScenarioImpactKindDto.Unchanged);
        coupon.AffectedAccountMappings.Should().BeEmpty();
        impact.ChangedScenarioCount.Should().Be(1);
    }

    [Fact]
    public async Task Reclassifying_an_investment_with_an_enum_ordinal_blocks_purchase_rehearsal_and_activation()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        var active = await ActivateAsync(service);
        var investment = Chart().Single(node => node.NodeId == "investments");
        await service.UpsertChartNodeAsync(new(Fund, investment with { AccountType = "0" }, "maker"));

        var preview = await service.PreviewTemplateAsync(new(Fund, "template-cash-transfer", "reviewer"));
        preview.ValidationIssues.Should().Contain(issue =>
            issue.Code == "posting-candidate.account-type-unsupported" &&
            issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);

        var impact = await service.AssessConfigurationImpactAsync(new(Fund, "reviewer"));
        var purchase = impact.Scenarios.Single(item => item.ScenarioId == "purchase-10000");
        purchase.Impact.Should().Be(AccountingScenarioImpactKindDto.NewlyBlocked);
        purchase.CandidateBlockingIssueCodes.Should().Contain("posting-candidate.account-type-unsupported");
        var activate = async () => await ActivateAsync(service);
        await activate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation issues*");

        var retained = await service.GetConfigurationRevisionAsync(Fund, active.ConfigurationVersion);
        retained!.ChartOfAccounts.Single(node => node.NodeId == "investments").AccountType.Should().Be("Asset");
        (await service.ListConfigurationRevisionsAsync(Fund)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_and_historical_nodes_sharing_a_cash_path_block_rule_and_template_review(bool archivedDuplicate)
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        await service.UpsertChartNodeAsync(new(Fund,
            new ChartOfAccountsNodeDto("other-cash", " assets:CASH ", "Other cash", "Asset", IsArchived: archivedDuplicate),
            "maker"));

        var preview = await service.PreviewTemplateAsync(new(Fund, "template-cash-transfer", "reviewer"));
        preview.ValidationIssues.Should().Contain(issue =>
            issue.Code == "posting-candidate.account-ambiguous" && issue.TargetId == "debit-cash");
        var purchase = await service.DryRunPostingRuleAsync(PurchaseEvent(10_000m));
        purchase.ValidationIssues.Should().Contain(issue =>
            issue.Code == "posting-candidate.account-ambiguous" && issue.TargetId == "credit-cash");
        purchase.IsPostingBalanced.Should().BeFalse();

        var activate = async () => await ActivateAsync(service);
        await activate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*critical validation issues*");
        (await service.ListConfigurationRevisionsAsync(Fund)).Should().BeEmpty();
    }

    [Fact]
    public async Task Desktop_amortization_template_preserves_the_manual_contra_asset_classification()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        const string expense = "Expenses:Amortization Expense";
        const string contraAsset = "Assets:Accumulated Amortization";
        const string eventType = "ManualJournalEntry.Amortization";
        const string templateId = "desktop-amortization-v1";
        await service.UpsertChartNodeAsync(new(Fund,
            new ChartOfAccountsNodeDto("expense", expense, "Amortization expense", "Expense"), "maker"));
        await service.UpsertChartNodeAsync(new(Fund,
            new ChartOfAccountsNodeDto("accumulated", contraAsset, "Accumulated amortization", "ContraAsset"), "maker"));
        await service.UpsertTemplateAsync(new(Fund, new(templateId, "Amortization", "Desktop preset",
        [
            new("amortization-debit", expense, AccountingTemplateLineSideDto.Debit, 1m),
            new("amortization-credit", contraAsset, AccountingTemplateLineSideDto.Credit, 1m),
        ]), "maker"));
        await UpsertRuleAsync(service, new("manual-amortization-policy-v1", "Amortization policy", eventType, templateId));

        var preview = await service.PreviewTemplateAsync(new(Fund, templateId, "reviewer"));
        preview.IsBalanced.Should().BeTrue();
        var rehearsal = await service.DryRunPostingRuleAsync(new(Fund, eventType, 1m, "USD", new DateOnly(2026, 5, 31), "reviewer"));
        rehearsal.IsPostingBalanced.Should().BeTrue();
        rehearsal.GeneratedPostingLines.Select(line => (line.AccountPath, line.Side, line.Amount))
            .Should().BeEquivalentTo(new[]
            {
                (expense, AccountingTemplateLineSideDto.Debit, 1m),
                (contraAsset, AccountingTemplateLineSideDto.Credit, 1m),
            });
        (await ActivateAsync(service)).Status.Should().Be(AccountingConfigurationStatusDto.Active);
    }

    [Fact]
    public async Task Fixture_D_a_conflicting_draft_rule_is_reported_newly_blocked_by_ambiguity()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        await ActivateAsync(service);
        await UpsertRuleAsync(service, PurchaseRule("v1", debitAccount: "Assets:Investments Restricted") with
        {
            RuleId = "rule-security-purchase-restricted",
            DisplayName = "Restricted security purchase",
        });

        var impact = await service.AssessConfigurationImpactAsync(new AccountingConfigurationImpactRequestDto(Fund, "reviewer"));

        impact.RuleChanges.Should().ContainSingle(static change =>
            change.RuleId == "rule-security-purchase-restricted" && change.Change == AccountingRuleDefinitionChangeKindDto.Added);
        var purchase = impact.Scenarios.Single(static item => item.ScenarioId == "purchase-10000");
        purchase.Impact.Should().Be(AccountingScenarioImpactKindDto.NewlyBlocked);
        purchase.CandidateSelectedRuleId.Should().BeNull("two rules at one priority must not be resolved by ordering");
        purchase.CandidateBlockingIssueCodes.Should().Contain("posting-rule.priority-conflict");
    }

    [Fact]
    public async Task Fixture_I_an_event_without_an_established_treatment_stays_blocked_with_no_invented_lines()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        await ActivateAsync(service);

        var impact = await service.AssessConfigurationImpactAsync(new AccountingConfigurationImpactRequestDto(
            Fund,
            "reviewer",
            AdditionalScenarios: [PurchaseEvent(250m) with { SourceEventType = "PikInterestCapitalization" }]));

        var pik = impact.Scenarios.Single(static item => item.Origin == "request");
        pik.Impact.Should().Be(AccountingScenarioImpactKindDto.BlockedInBoth);
        pik.BaselineBlockingIssueCodes.Should().Contain("rule.none");
        pik.CandidateBlockingIssueCodes.Should().Contain("rule.none");
        pik.LineDifferences.Should().BeEmpty();
        impact.CandidateMatchesBaseline.Should().BeTrue();
    }

    [Fact]
    public async Task Impact_without_any_retained_revision_compares_against_an_empty_configuration_and_says_so()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);

        var impact = await service.AssessConfigurationImpactAsync(new AccountingConfigurationImpactRequestDto(Fund, "reviewer"));

        impact.Baseline.Should().BeNull();
        impact.Issues.Should().ContainSingle(static issue => issue.Code == "configuration-impact.baseline-not-retained");
        impact.Scenarios.Should().OnlyContain(static item => item.Impact == AccountingScenarioImpactKindDto.NewlyPostable);
        impact.RuleChanges.Should().OnlyContain(static change => change.Change == AccountingRuleDefinitionChangeKindDto.Added);
    }

    [Fact]
    public async Task Impact_refuses_a_baseline_version_that_was_never_retained()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        await ActivateAsync(service);

        var unknown = async () => await service.AssessConfigurationImpactAsync(
            new AccountingConfigurationImpactRequestDto(Fund, "reviewer", BaselineConfigurationVersion: "v-never-activated"));

        await unknown.Should().ThrowAsync<ArgumentException>().WithMessage("*no retained revision*");
    }

    [Fact]
    public async Task Fixture_B_collecting_an_accrued_coupon_relieves_the_receivable_without_recognising_income_again()
    {
        var (service, _) = CreateService();
        await SeedAsync(service);
        await ActivateAsync(service);

        var dryRun = await service.DryRunPostingRuleAsync(CouponEvent(500m));

        dryRun.IsPostingBalanced.Should().BeTrue();
        dryRun.GeneratedPostingLines.Select(static line => (line.AccountPath, line.Side, line.Amount))
            .Should().BeEquivalentTo(new[]
            {
                ("Assets:Cash", AccountingTemplateLineSideDto.Debit, 500m),
                ("Assets:Interest Receivable", AccountingTemplateLineSideDto.Credit, 500m),
            });
        dryRun.GeneratedPostingLines.Should().NotContain(static line => line.AccountPath.StartsWith("Income:", StringComparison.Ordinal));
    }

    [Fact]
    public void Rule_definition_digest_ignores_labels_and_descriptions_but_not_mappings()
    {
        var rule = PurchaseRule("v1", "Assets:Investments");

        var relabelled = rule with { RuleVersion = "v9", DisplayName = "Renamed", Description = "Different words" };
        var remapped = PurchaseRule("v1", "Assets:Investments Restricted");

        AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(relabelled)
            .Should().Be(AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(rule));
        AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(remapped)
            .Should().NotBe(AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(rule));
    }

    [Fact]
    public async Task Stores_retain_revisions_idempotently_and_refuse_different_content_under_a_retained_version()
    {
        var path = Path.Combine(Path.GetTempPath(), "meridian-revisions-" + Guid.NewGuid().ToString("N"), "accounting-configuration.json");
        try
        {
            var file = new FileAccountingConfigurationStore(path);
            IAccountingConfigurationRevisionStore[] stores = [new InMemoryAccountingConfigurationStore(), file];
            var revision = AccountingConfigurationRevisions.Capture(ActiveWorkspace(PurchaseRule("v1", "Assets:Investments")),
                AccountingConfigurationRevisionCaptureDto.Activation, DateTimeOffset.UnixEpoch);
            var conflicting = AccountingConfigurationRevisions.Capture(ActiveWorkspace(PurchaseRule("v1", "Assets:Investments Restricted")),
                AccountingConfigurationRevisionCaptureDto.Activation, DateTimeOffset.UnixEpoch);

            foreach (var store in stores)
            {
                await store.RetainRevisionAsync(revision);
                await store.RetainRevisionAsync(revision);
                var conflict = async () => await store.RetainRevisionAsync(conflicting);
                await conflict.Should().ThrowAsync<InvalidOperationException>().WithMessage("*never replaced*");

                var tampered = revision with { ConfigurationVersion = "v-other", PostingRules = conflicting.PostingRules };
                var tamper = async () => await store.RetainRevisionAsync(tampered);
                await tamper.Should().ThrowAsync<InvalidOperationException>().WithMessage("*content digest*");

                var listed = await store.ListRevisionsAsync(Fund);
                listed.Should().ContainSingle().Which.ContentDigest.Should().Be(revision.ContentDigest);
                (await store.ListRevisionsAsync("another-fund")).Should().BeEmpty();
            }

            // The file store reads back what it wrote, digest intact.
            var reopened = new FileAccountingConfigurationStore(path);
            var reloaded = (await reopened.ListRevisionsAsync(Fund)).Should().ContainSingle().Subject;
            AccountingConfigurationRevisions.IsContentIntact(reloaded).Should().BeTrue();
        }
        finally
        {
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static (AccountingConfigurationService Service, InMemoryAccountingActionAuditStore Audit) CreateService()
    {
        var store = new InMemoryAccountingConfigurationStore();
        var audit = new InMemoryAccountingActionAuditStore();
        return (new AccountingConfigurationService(store, audit, revisionStore: store), audit);
    }

    private static async Task SeedAsync(AccountingConfigurationService service)
    {
        foreach (var node in Chart())
            await service.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest(Fund, node, "maker"));
        await service.UpsertTemplateAsync(new UpsertJournalEntryTemplateRequest(Fund, ReferenceTemplate(), "maker"));
        await UpsertRuleAsync(service, PurchaseRule("v1", "Assets:Investments"));
        await UpsertRuleAsync(service, CouponRule());
        await UpsertPurchaseTestAsync(service, "v1", "Assets:Investments");
        // Fixture B, written out by hand: collecting a recognised $500 receivable is
        // Dr Cash 500 / Cr Interest Receivable 500, with no second recognition of income.
        await service.UpsertRuleTestCaseAsync(new UpsertAccountingRuleTestCaseRequest(
            Fund,
            new AccountingRuleTestCaseDto(
                "coupon-collection-500",
                "Collection of a recognised $500 interest receivable",
                CouponEvent(500m),
                ExpectedRuleId: "rule-coupon-collection",
                ExpectedRuleVersion: "v1",
                ExpectedGeneratedPostingLines:
                [
                    new GeneratedPostingLineDto("debit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Debit, "source-amount", 500m),
                    new GeneratedPostingLineDto("credit-receivable", "Assets:Interest Receivable", AccountingTemplateLineSideDto.Credit, "source-amount", 500m),
                ],
                EvidenceLinks: ["evidence://accounting/rule-tests/coupon-collection-500/rule-coupon-collection/v1"]),
            "maker"));
    }

    /// <summary>
    /// Fixture A, written out by hand: a cash-settled $10,000 purchase with no fees or accrued
    /// interest is Dr investment asset 10,000 / Cr Cash 10,000.
    /// </summary>
    private static Task<AccountingConfigurationWorkspaceDto> UpsertPurchaseTestAsync(
        AccountingConfigurationService service, string version, string debitAccount)
        => service.UpsertRuleTestCaseAsync(new UpsertAccountingRuleTestCaseRequest(
            Fund,
            new AccountingRuleTestCaseDto(
                "purchase-10000",
                "Cash-settled purchase, no fees or accrued interest",
                PurchaseEvent(10_000m),
                ExpectedRuleId: "rule-security-purchase",
                ExpectedRuleVersion: version,
                ExpectedGeneratedPostingLines:
                [
                    new GeneratedPostingLineDto("debit-investment", debitAccount, AccountingTemplateLineSideDto.Debit, "source-amount", 10_000m),
                    new GeneratedPostingLineDto("credit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Credit, "source-amount", 10_000m),
                ],
                EvidenceLinks: [$"evidence://accounting/rule-tests/purchase-10000/rule-security-purchase/{version}"]),
            "maker"));

    private static JournalEntryTemplateDto ReferenceTemplate()
        => new(
            TemplateId: "template-cash-transfer",
            DisplayName: "Cash transfer",
            Description: "Reference template; the rules here generate their own lines.",
            Lines:
            [
                new JournalEntryTemplateLineDto("debit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Debit, 1m),
                new JournalEntryTemplateLineDto("credit-investments", "Assets:Investments", AccountingTemplateLineSideDto.Credit, 1m),
            ]);

    private static Task<AccountingConfigurationWorkspaceDto> UpsertRuleAsync(AccountingConfigurationService service, PostingRuleDto rule)
        => service.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(Fund, rule, "maker"));

    private static Task<AccountingConfigurationWorkspaceDto> ActivateAsync(AccountingConfigurationService service)
        => service.ActivateAsync(new ActivateAccountingConfigurationRequest(Fund, "controller", EvidenceLinks: ActivationEvidence));

    private static ChartOfAccountsNodeDto[] Chart() =>
    [
        new("cash", "Assets:Cash", "Cash", "Asset"),
        new("investments", "Assets:Investments", "Investments", "Asset"),
        new("investments-restricted", "Assets:Investments Restricted", "Restricted investments", "Asset"),
        new("interest-receivable", "Assets:Interest Receivable", "Interest receivable", "Asset"),
        new("interest-income", "Income:Interest", "Interest income", "Revenue"),
    ];

    private static PostingRuleDto PurchaseRule(string version, string debitAccount)
        => new(
            "rule-security-purchase",
            "Cash-settled security purchase",
            Purchase,
            TemplateId: string.Empty,
            RuleVersion: version,
            Formulas: [new AccountingRuleFormulaDto("source-amount", AccountingRuleFormulaKindDto.SourceAmount, 0m)],
            GeneratedPostings:
            [
                new GeneratedPostingLineDto("debit-investment", debitAccount, AccountingTemplateLineSideDto.Debit, "source-amount", 0m),
                new GeneratedPostingLineDto("credit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Credit, "source-amount", 0m),
            ]);

    private static PostingRuleDto CouponRule()
        => new(
            "rule-coupon-collection",
            "Collection of accrued coupon",
            CouponCollection,
            TemplateId: string.Empty,
            RuleVersion: "v1",
            Formulas: [new AccountingRuleFormulaDto("source-amount", AccountingRuleFormulaKindDto.SourceAmount, 0m)],
            GeneratedPostings:
            [
                new GeneratedPostingLineDto("debit-cash", "Assets:Cash", AccountingTemplateLineSideDto.Debit, "source-amount", 0m),
                new GeneratedPostingLineDto("credit-receivable", "Assets:Interest Receivable", AccountingTemplateLineSideDto.Credit, "source-amount", 0m),
            ]);

    private static RuleDryRunRequestDto PurchaseEvent(decimal amount)
        => new(Fund, Purchase, amount, "USD", new DateOnly(2026, 11, 30), "maker");

    private static RuleDryRunRequestDto CouponEvent(decimal amount)
        => new(Fund, CouponCollection, amount, "USD", new DateOnly(2026, 11, 30), "maker");

    private static AccountingConfigurationWorkspaceDto ActiveWorkspace(PostingRuleDto rule)
        => new(
            Fund,
            null,
            AccountingConfigurationStatusDto.Active,
            "v-test",
            DateTimeOffset.UnixEpoch,
            LedgerBooks: [],
            ChartOfAccounts: Chart(),
            JournalTemplates: [],
            PostingRules: [rule],
            ValidationIssues: [],
            AuditTrail: []);
}
