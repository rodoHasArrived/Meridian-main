using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.FinancialOperations.Ledger;

/// <summary>
/// Economic-component posting: one event (a loan payment, a bond purchase, a coupon collection)
/// carries its measured parts, and a Rules Studio rule maps each part to an account.
/// </summary>
/// <remarks>
/// Every expected journal below is written out by hand from the scenario's amounts. None is computed by
/// the code under test. The synthetic methodology (stated per scenario) is: interest not accrued before
/// the event is income; interest already accrued relieves the receivable; accrued interest bought with a
/// bond is a receivable; commission on a purchase is expensed by this synthetic rule (capitalizing it is a
/// different, equally valid rule and is shown not to change any measured amount).
/// </remarks>
public sealed partial class AccountingPostingCandidateServiceTests
{
    private const string LoanPayment = "LoanPaymentReceived";
    private const string BondPurchase = "SecurityPurchaseSettled";

    // xUnit creates one instance per test, so each test gets its own ledger book.
    private readonly Guid _componentBook = Guid.NewGuid();

    [Theory]
    [InlineData(true, "posting.bond-purchase/v1", 4)]
    [InlineData(false, "posting.loan-payment/v1", 3)]
    public async Task EconomicComponents_ImportPreviewUsesConfiguredRuleAndRequiresSourceCash(
        bool purchase, string ruleId, int count)
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);
        var workspace = await config.GetWorkspaceAsync("fund-alpha", _componentBook);
        ActivityComponent Part(string id, decimal amount) => new(id, amount, "USD", id, "T-1", 1);
        var draft = MeasuredActivityJournal.Preview(
            purchase ? MeasuredActivityJournal.Purchase : MeasuredActivityJournal.Repayment,
            Part("cash", purchase ? -10175m : 1200m),
            [
                Part(AccountingEconomicComponents.Principal, purchase ? 10000m : 1000m),
                Part(AccountingEconomicComponents.AccruedInterest, purchase ? 150m : 0m),
                purchase ? Part(AccountingEconomicComponents.Commission, 25m) : Part(AccountingEconomicComponents.Interest, 200m)
            ]);
        ActivityJournalPreview Run(AccountingConfigurationWorkspaceDto rules)
            => AccountingConfigurationService.PreviewMeasuredActivity(rules, draft, new DateOnly(2026, 5, 31),
                "operator", new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master"), null, "stage/2");

        var result = Run(workspace);
        result.ReviewReason.Should().BeNull();
        result.RuleId.Should().Be(ruleId);
        result.JournalLines.Should().HaveCount(count);
        result.JournalLines.Single(l => l.EconomicComponentId is null).AmountFormulaId
            .Should().Be(purchase ? "cash-paid" : "cash-received");

        var fixedCash = workspace with
        {
            PostingRules = workspace.PostingRules.Select(r => r with
            {
                Formulas = r.Formulas.Select(f => f.Kind == AccountingRuleFormulaKindDto.SourceAmount
                    ? f with { Kind = AccountingRuleFormulaKindDto.FixedAmount, Value = Math.Abs(draft.Cash.Amount!.Value) }
                    : f).ToArray()
            }).ToArray()
        };
        Run(fixedCash).JournalLines.Should().BeEmpty();
    }

    // Fixture C: $1,200 payment = $1,000 principal + $200 interest not previously accrued.
    [Fact]
    public async Task EconomicComponents_LoanPayment_WithUnaccruedInterest_SplitsPrincipalAndIncome()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var result = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1200m, new()
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 200m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        }));

        result.SelectedRuleId.Should().Be("posting.loan-payment");
        result.IsPostingBalanced.Should().BeTrue();
        result.ValidationIssues.Should().NotContain(static issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        Lines(result).Should().Equal(
            ("assets/cash", AccountingTemplateLineSideDto.Debit, 1200m),
            ("assets/loans/principal", AccountingTemplateLineSideDto.Credit, 1000m),
            ("income/interest", AccountingTemplateLineSideDto.Credit, 200m));
        result.GeneratedPostingLines.Single(line => line.AccountPath == "income/interest").Description
            .Should().Be("Recognize interest income [component.interest]");
        result.GeneratedPostingLines.Single(line => line.AccountPath == "assets/cash").Description
            .Should().Be("Cash received");
    }

    // Fixture C (accrued variant): the same $200 interest was accrued earlier, so the receivable is
    // relieved and no income is recognized a second time.
    [Fact]
    public async Task EconomicComponents_LoanPayment_WithAccruedInterest_RelievesReceivableWithoutNewIncome()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var result = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1200m, new()
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 0m,
            [AccountingEconomicComponents.AccruedInterest] = 200m,
        }));

        result.IsPostingBalanced.Should().BeTrue();
        Lines(result).Should().Equal(
            ("assets/cash", AccountingTemplateLineSideDto.Debit, 1200m),
            ("assets/loans/principal", AccountingTemplateLineSideDto.Credit, 1000m),
            ("assets/accrued-interest", AccountingTemplateLineSideDto.Credit, 200m));
        result.GeneratedPostingLines.Should().NotContain(line => line.AccountPath == "income/interest");
    }

    // Fixture B: a $500 coupon collected against a $500 receivable recognized earlier.
    [Fact]
    public async Task EconomicComponents_CouponCollection_AgainstReceivable_DoesNotRecognizeIncomeAgain()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var result = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 500m, new()
        {
            [AccountingEconomicComponents.Principal] = 0m,
            [AccountingEconomicComponents.Interest] = 0m,
            [AccountingEconomicComponents.AccruedInterest] = 500m,
        }));

        result.IsPostingBalanced.Should().BeTrue();
        Lines(result).Should().Equal(
            ("assets/cash", AccountingTemplateLineSideDto.Debit, 500m),
            ("assets/accrued-interest", AccountingTemplateLineSideDto.Credit, 500m));
    }

    // Fixture A: a $10,000 cash-settled purchase with no accrued interest and no commission.
    [Fact]
    public async Task EconomicComponents_SimplePurchase_DebitsInvestmentAndCreditsCash()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var result = await config.DryRunPostingRuleAsync(DryRun(BondPurchase, 10_000m, new()
        {
            [AccountingEconomicComponents.Principal] = 10_000m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
            [AccountingEconomicComponents.Commission] = 0m,
        }));

        result.SelectedRuleId.Should().Be("posting.bond-purchase");
        result.IsPostingBalanced.Should().BeTrue();
        result.Currency.Should().Be("USD");
        Lines(result).Should().Equal(
            ("assets/investments/bonds", AccountingTemplateLineSideDto.Debit, 10_000m),
            ("assets/cash", AccountingTemplateLineSideDto.Credit, 10_000m));
    }

    // A purchase paying $10,175 = $10,000 principal + $150 accrued interest bought + $25 commission.
    [Fact]
    public async Task EconomicComponents_PurchaseWithAccruedInterestAndCommission_PostsEachComponentSeparately()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var result = await config.DryRunPostingRuleAsync(DryRun(BondPurchase, 10_175m, new()
        {
            [AccountingEconomicComponents.Principal] = 10_000m,
            [AccountingEconomicComponents.AccruedInterest] = 150m,
            [AccountingEconomicComponents.Commission] = 25m,
        }));

        result.IsPostingBalanced.Should().BeTrue();
        Lines(result).Should().Equal(
            ("assets/investments/bonds", AccountingTemplateLineSideDto.Debit, 10_000m),
            ("assets/accrued-interest", AccountingTemplateLineSideDto.Debit, 150m),
            ("expense/commissions", AccountingTemplateLineSideDto.Debit, 25m),
            ("assets/cash", AccountingTemplateLineSideDto.Credit, 10_175m));
    }

    // Fixture E (component form): the rule posts commission but the event did not say what it was.
    [Fact]
    public async Task EconomicComponents_MissingComponent_IsNotZero_AndProducesNoJournal()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var result = await config.DryRunPostingRuleAsync(DryRun(BondPurchase, 10_000m, new()
        {
            [AccountingEconomicComponents.Principal] = 10_000m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        }));

        result.IsPostingBalanced.Should().BeFalse();
        result.GeneratedPostingLines.Should().BeEmpty();
        result.GeneratedLines.Should().BeEmpty();
        result.ValidationIssues.Should().ContainSingle(issue =>
            issue.Code == "rule-dry-run.economic-component-missing" &&
            issue.TargetId == AccountingEconomicComponents.Commission &&
            issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        result.ValidationIssues.Should().NotContain(issue => issue.Code == "rule.generated-unbalanced");
    }

    [Fact]
    public async Task EconomicComponents_SuppliedComponentTheRuleDoesNotPost_IsUnmapped_AndProducesNoJournal()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        // A $15 servicing fee withheld from the payment has no line in the loan-payment rule. Without
        // the unmapped check it would simply vanish from the journal.
        var result = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1185m, new()
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 200m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
            [AccountingEconomicComponents.Fee] = 15m,
        }));

        result.IsPostingBalanced.Should().BeFalse();
        result.GeneratedPostingLines.Should().BeEmpty();
        result.ValidationIssues.Should().ContainSingle(issue =>
            issue.Code == "rule-dry-run.economic-component-unmapped" &&
            issue.TargetId == AccountingEconomicComponents.Fee);
    }

    [Theory]
    [InlineData("component.dividend", 10, "rule-dry-run.economic-component-unknown")]
    [InlineData("component.interest", -200, "rule-dry-run.economic-component-negative")]
    [InlineData("component.interest", 200.005, "rule-dry-run.economic-component-precision")]
    public async Task EconomicComponents_InvalidComponentValues_AreRejected(string key, double amount, string expectedCode)
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);
        var components = new Dictionary<string, decimal>
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
            [AccountingEconomicComponents.Interest] = 200m,
        };
        components[key] = (decimal)amount;

        var result = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1200m, components));

        result.IsPostingBalanced.Should().BeFalse();
        result.GeneratedPostingLines.Should().BeEmpty();
        result.ValidationIssues.Should().Contain(issue => issue.Code == expectedCode &&
            issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
    }

    [Fact]
    public async Task EconomicComponents_SpellingIsCanonicalized_ButDuplicatesAreRejected()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var canonicalized = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1200m, new()
        {
            [" COMPONENT.PRINCIPAL "] = 1000m,
            ["component.Interest"] = 200m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        }));
        canonicalized.IsPostingBalanced.Should().BeTrue();
        Lines(canonicalized).Should().Contain(("income/interest", AccountingTemplateLineSideDto.Credit, 200m));

        var duplicated = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1200m, new()
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 200m,
            ["COMPONENT.INTEREST"] = 200m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        }));
        duplicated.IsPostingBalanced.Should().BeFalse();
        duplicated.ValidationIssues.Should().Contain(issue => issue.Code == "rule-dry-run.economic-component-duplicate");
    }

    [Fact]
    public async Task EconomicComponents_ThatDoNotReconcileToCash_LeaveTheJournalUnbalanced()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        // $1,200 received, but the components only explain $1,150.
        var result = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1200m, new()
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 150m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        }));

        result.IsPostingBalanced.Should().BeFalse();
        result.ValidationIssues.Should().Contain(issue => issue.Code == "rule.generated-unbalanced" &&
            issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
    }

    [Fact]
    public async Task EconomicComponents_EventWithoutComponents_CannotUseAComponentRule()
    {
        var config = await CreateComponentConfigurationAsync(_componentBook);

        var result = await config.DryRunPostingRuleAsync(DryRun(LoanPayment, 1200m, components: null));

        result.GeneratedPostingLines.Should().BeEmpty();
        result.ValidationIssues.Where(issue => issue.Code == "rule-dry-run.economic-component-missing")
            .Select(issue => issue.TargetId)
            .Should().BeEquivalentTo(
                AccountingEconomicComponents.Principal,
                AccountingEconomicComponents.Interest,
                AccountingEconomicComponents.AccruedInterest);
    }

    [Fact]
    public async Task EconomicComponents_ComponentsOnAnEventWhoseRuleIgnoresThem_AreUnmapped()
    {
        // Only the one-amount accrual rule exists for this source event; a component-bearing event
        // must not post through it and lose the split.
        var book = Guid.NewGuid();
        var config = await CreateSeededConfigurationServiceAsync(ledgerBookId: book);

        var result = await config.DryRunPostingRuleAsync(new RuleDryRunRequestDto(
            "fund-alpha", "CustodianInterestAccrual", 125.44m, "USD", new DateOnly(2026, 5, 31), "controller@meridian.local",
            book, new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master"),
            EconomicComponents: new Dictionary<string, decimal> { [AccountingEconomicComponents.Interest] = 125.44m }));

        result.GeneratedPostingLines.Should().BeEmpty();
        result.ValidationIssues.Should().ContainSingle(issue => issue.Code == "rule-dry-run.economic-component-unmapped");
    }

    [Fact]
    public async Task EconomicComponents_UnsupportedComponentFormula_IsAConfigurationErrorAndNeverMatches()
    {
        var book = Guid.NewGuid();
        var config = await CreateComponentConfigurationAsync(book);
        var workspace = await config.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            new PostingRuleDto(
                "posting.dividend-receipt",
                "Dividend receipt",
                "DividendReceived",
                TemplateId: "generated",
                EffectiveFrom: new DateOnly(2026, 1, 1),
                Priority: 100,
                Formulas:
                [
                    new AccountingRuleFormulaDto("cash", AccountingRuleFormulaKindDto.SourceAmount, 0m),
                    new AccountingRuleFormulaDto("component.dividend", AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                ],
                GeneratedPostings:
                [
                    new GeneratedPostingLineDto("cash", "assets/cash", AccountingTemplateLineSideDto.Debit, "cash", 0m),
                    new GeneratedPostingLineDto("income", "income/interest", AccountingTemplateLineSideDto.Credit, "component.dividend", 0m),
                ]),
            "controller@meridian.local",
            LedgerBookId: book));

        workspace.ValidationIssues.Should().Contain(issue =>
            issue.Code == "posting-rule.economic-component-unsupported" && issue.TargetId == "component.dividend");

        var result = await config.DryRunPostingRuleAsync(new RuleDryRunRequestDto(
            "fund-alpha", "DividendReceived", 80m, "USD", new DateOnly(2026, 5, 31), "controller@meridian.local", book,
            EconomicComponents: new Dictionary<string, decimal> { ["component.dividend"] = 80m }));
        result.SelectedRuleId.Should().BeNull();
        result.GeneratedPostingLines.Should().BeEmpty();
    }

    [Fact]
    public async Task EconomicComponents_RemappingCommission_ChangesTheAccountButNotAnyMeasuredAmount()
    {
        var book = Guid.NewGuid();
        var config = await CreateComponentConfigurationAsync(book);
        var components = new Dictionary<string, decimal>
        {
            [AccountingEconomicComponents.Principal] = 10_000m,
            [AccountingEconomicComponents.AccruedInterest] = 150m,
            [AccountingEconomicComponents.Commission] = 25m,
        };
        var expensed = await config.DryRunPostingRuleAsync(DryRun(BondPurchase, 10_175m, components, book));

        // Revision B capitalizes commission into the investment's cost instead of expensing it.
        await UpsertBondPurchaseRuleAsync(config, book, ruleVersion: "v2", commissionAccountPath: "assets/investments/bonds");
        var capitalized = await config.DryRunPostingRuleAsync(DryRun(BondPurchase, 10_175m, components, book));

        expensed.GeneratedPostingLines.Single(line => line.AmountFormulaId == AccountingEconomicComponents.Commission)
            .AccountPath.Should().Be("expense/commissions");
        capitalized.GeneratedPostingLines.Single(line => line.AmountFormulaId == AccountingEconomicComponents.Commission)
            .AccountPath.Should().Be("assets/investments/bonds");
        capitalized.GeneratedPostingLines.Select(line => (line.AmountFormulaId, line.Side, line.Amount))
            .Should().Equal(expensed.GeneratedPostingLines.Select(line => (line.AmountFormulaId, line.Side, line.Amount)));
        capitalized.IsPostingBalanced.Should().BeTrue();
    }

    [Fact]
    public async Task EconomicComponents_SavedRegressionCase_ReplaysTheComponentsAndPasses()
    {
        var book = Guid.NewGuid();
        var config = await CreateComponentConfigurationAsync(book);
        var scope = new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master");
        var testCase = new AccountingRuleTestCaseDto(
            "loan-payment-unaccrued",
            "Loan payment with unaccrued interest",
            DryRun(LoanPayment, 1200m, new()
            {
                [AccountingEconomicComponents.Principal] = 1000m,
                [AccountingEconomicComponents.Interest] = 200m,
                [AccountingEconomicComponents.AccruedInterest] = 0m,
            }, book),
            ExpectedRuleId: "posting.loan-payment",
            ExpectedRuleVersion: "v1",
            ExpectedGeneratedPostingLines:
            [
                new("cash", "assets/cash", AccountingTemplateLineSideDto.Debit, "cash-received", 1200m, Dimensions: scope),
                new("loan-principal", "assets/loans/principal", AccountingTemplateLineSideDto.Credit, AccountingEconomicComponents.Principal, 1000m, Dimensions: scope),
                new("interest-income", "income/interest", AccountingTemplateLineSideDto.Credit, AccountingEconomicComponents.Interest, 200m, Dimensions: scope),
            ]);

        var suite = await config.ExecuteRuleTestCasesAsync(new ExecuteAccountingRuleTestCasesRequestDto(
            "fund-alpha", "controller@meridian.local", [testCase], book));

        suite.PassedCount.Should().Be(1, string.Join("; ", suite.Results.SelectMany(r => r.AssertionIssues).Select(i => i.Message)));
        suite.Results.Single().DryRunResult.GeneratedPostingLines.Should().HaveCount(3);
    }

    // End to end: preview, review, post, replay, duplicate refusal, rule revision, history unchanged.
    [Fact]
    public async Task EconomicComponents_LoanPayment_PostsOnceThroughTheLedgerAndKeepsItsHistory()
    {
        var book = Guid.NewGuid();
        var period = Guid.NewGuid();
        var config = await CreateComponentConfigurationAsync(book);
        var policy = await CreateComponentPolicyServiceAsync();
        var candidates = new AccountingPostingCandidateService(config,
            new AccountingJournalDraftService(policy, new AccountingBasisProjectionService(policy)));
        var store = new RecordingLedgerJournalStore(BuildLedgerBook(book, AccountingBasisKindDto.Gaap), BuildPeriod(period, book));
        var posting = new AccountingPostingCandidatePostService(candidates, store);
        var source = Guid.NewGuid();
        var payment = new Dictionary<string, decimal>
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 200m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        };
        var request = LoanPaymentPost(book, period, source, 1200m, payment);

        // Preview is read-only.
        var preview = await candidates.BuildCandidateAsync(request.Candidate);
        preview.HasBlockingIssues.Should().BeFalse(string.Join("; ", preview.Issues.Select(i => i.Code)));
        preview.TotalDebits.Should().Be(1200m);
        preview.TotalCredits.Should().Be(1200m);
        preview.SelectedRuleVersion.Should().Be("v1");
        store.Appended.Should().BeEmpty();

        var reviewed = request with { ExpectedResolvedAccounts = preview.ResolvedAccounts };
        var posted = await posting.PostCandidateAsync(reviewed);

        posted.WasReplay.Should().BeFalse();
        store.Appended.Should().ContainSingle();
        var journal = store.Appended.Single();
        journal.LedgerBookId.Should().Be(book);
        journal.SourceEventId.Should().Be(source);
        journal.Entry.Lines.Select(line => (line.Account.Name, line.Account.AccountType, line.Debit, line.Credit))
            .Should().BeEquivalentTo(new[]
            {
                ("Operating Cash", LedgerAccountType.Asset, 1200m, 0m),
                ("Loan Principal", LedgerAccountType.Asset, 0m, 1000m),
                ("Interest Income", LedgerAccountType.Revenue, 0m, 200m),
            });
        // The reviewed result names the component behind each line; the immutable journal keeps the amounts.
        posted.Candidate.GeneratedPostingLines.Select(line => (line.AmountFormulaId, line.Amount)).Should().Equal(
            ("cash-received", 1200m),
            (AccountingEconomicComponents.Principal, 1000m),
            (AccountingEconomicComponents.Interest, 200m));
        // The immutable journal records, per line, which measured component it posts (versioned lineage).
        journal.Entry.Metadata.EconomicComponentLineage.Should().NotBeNull();
        journal.Entry.Metadata.EconomicComponentLineage!.SchemaVersion.Should().Be(AccountingEconomicComponents.LineageSchemaVersion);
        journal.Entry.Metadata.EconomicComponentLineage.Lines.Should().Equal(
            new JournalLineEconomicComponent(1, AccountingEconomicComponents.Principal, false, 1000m,
                "event-supplied via rule:posting.loan-payment/v1"),
            new JournalLineEconomicComponent(2, AccountingEconomicComponents.Interest, false, 200m,
                "event-supplied via rule:posting.loan-payment/v1"));
        var postedLines = journal.Entry.Lines.Select(line => (line.Account.Name, line.Debit, line.Credit)).ToArray();
        var postedLineage = journal.Entry.Metadata.EconomicComponentLineage;

        // Fixture G: the identical event again is a replay, not a second financial effect.
        var replay = await posting.PostCandidateAsync(reviewed);
        replay.WasReplay.Should().BeTrue();
        store.Appended.Should().ContainSingle();

        // A source correction that changes the split under the same source event is not a replay.
        var corrected = LoanPaymentPost(book, period, source, 1200m, new()
        {
            [AccountingEconomicComponents.Principal] = 1050m,
            [AccountingEconomicComponents.Interest] = 150m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        });
        var correctedPreview = await candidates.BuildCandidateAsync(corrected.Candidate);
        var postCorrection = () => posting.PostCandidateAsync(corrected with { ExpectedResolvedAccounts = correctedPreview.ResolvedAccounts });
        await postCorrection.Should().ThrowAsync<InvalidOperationException>();
        store.Appended.Should().ContainSingle();

        // Fixture F / H: revision v2 maps interest to a different income account. A stale review of a new
        // event is refused, the new event posts under v2, and the posted v1 journal is untouched.
        var staleSource = Guid.NewGuid();
        var staleRequest = LoanPaymentPost(book, period, staleSource, 1200m, payment);
        var staleReview = staleRequest with
        {
            ExpectedResolvedAccounts = (await candidates.BuildCandidateAsync(staleRequest.Candidate)).ResolvedAccounts
        };
        await config.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest("fund-alpha",
            new ChartOfAccountsNodeDto("loan-interest-income", "income/loan-interest", "Loan Interest Income", "Revenue"),
            "controller@meridian.local", LedgerBookId: book));
        await UpsertLoanPaymentRuleAsync(config, book, ruleVersion: "v2", interestIncomePath: "income/loan-interest");

        var acceptStale = () => posting.PostCandidateAsync(staleReview);
        await acceptStale.Should().ThrowAsync<InvalidOperationException>().WithMessage("*account binding*");
        store.Appended.Should().ContainSingle();

        var fresh = await candidates.BuildCandidateAsync(staleRequest.Candidate);
        fresh.SelectedRuleVersion.Should().Be("v2");
        var second = await posting.PostCandidateAsync(staleRequest with { ExpectedResolvedAccounts = fresh.ResolvedAccounts });
        second.WasReplay.Should().BeFalse();
        store.Appended.Should().HaveCount(2);
        store.Appended[1].Entry.Lines.Should().Contain(line => line.Account.Name == "Loan Interest Income" && line.Credit == 200m);
        store.Appended[0].Entry.Lines.Select(line => (line.Account.Name, line.Debit, line.Credit)).Should().Equal(postedLines);
        store.Appended[0].Entry.Metadata.EconomicComponentLineage.Should().Be(postedLineage);
        store.Appended[1].Entry.Metadata.EconomicComponentLineage!.Lines.Should().Contain(line =>
            line.ComponentId == AccountingEconomicComponents.Interest && line.MeasuredBy.EndsWith("/v2"));
    }

    // Fixture J: component posting does not bypass the closed-period bar.
    [Fact]
    public async Task EconomicComponents_HardClosedPeriod_BlocksTheComponentJournal()
    {
        var book = Guid.NewGuid();
        var period = Guid.NewGuid();
        var config = await CreateComponentConfigurationAsync(book);
        var policy = await CreateComponentPolicyServiceAsync();
        var candidates = new AccountingPostingCandidateService(config,
            new AccountingJournalDraftService(policy, new AccountingBasisProjectionService(policy)));
        var store = new RecordingLedgerJournalStore(BuildLedgerBook(book, AccountingBasisKindDto.Gaap), BuildPeriod(period, book, "HardClosed"));
        var posting = new AccountingPostingCandidatePostService(candidates, store);
        var request = LoanPaymentPost(book, period, Guid.NewGuid(), 1200m, new()
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 200m,
            [AccountingEconomicComponents.AccruedInterest] = 0m,
        });

        var act = async () => await posting.PostCandidateAsync(await ReviewAsync(candidates, request));

        await act.Should().ThrowAsync<LedgerValidationException>().WithMessage("*hard-closed*");
        store.Appended.Should().BeEmpty();
    }

    [Fact]
    public async Task EconomicComponents_CandidateWithMissingComponent_IsBlockedWithoutAPostingCommand()
    {
        var book = Guid.NewGuid();
        var config = await CreateComponentConfigurationAsync(book);
        var policy = await CreateComponentPolicyServiceAsync();
        var candidates = new AccountingPostingCandidateService(config,
            new AccountingJournalDraftService(policy, new AccountingBasisProjectionService(policy)));
        var request = LoanPaymentPost(book, Guid.NewGuid(), Guid.NewGuid(), 1200m, new()
        {
            [AccountingEconomicComponents.Principal] = 1000m,
            [AccountingEconomicComponents.Interest] = 200m,
        });

        var candidate = await candidates.BuildCandidateAsync(request.Candidate);

        candidate.HasBlockingIssues.Should().BeTrue();
        candidate.CanSubmitForApproval.Should().BeFalse();
        candidate.PostingCommand.Should().BeNull();
        candidate.GeneratedPostingLines.Should().BeEmpty();
        candidate.Issues.Should().Contain(issue => issue.Code == "rule-dry-run.economic-component-missing" && issue.BlocksCandidate);
    }

    [Fact]
    public void EconomicComponents_Vocabulary_IsClosedAndCanonical()
    {
        AccountingEconomicComponents.Definitions.Select(static d => d.ComponentId).Should().Equal(
            "component.principal", "component.interest", "component.accruedInterest", "component.commission", "component.fee",
            "component.withholdingTax");
        AccountingEconomicComponents.Canonicalize(" Component.AccruedInterest ").Should().Be("component.accruedInterest");
        AccountingEconomicComponents.Canonicalize("component.dividend").Should().BeNull();
        AccountingEconomicComponents.Canonicalize(null).Should().BeNull();
    }

    private static IEnumerable<(string AccountPath, AccountingTemplateLineSideDto Side, decimal Amount)> Lines(RuleDryRunResultDto result)
        => result.GeneratedPostingLines.Select(static line => (line.AccountPath, line.Side, line.Amount));

    private RuleDryRunRequestDto DryRun(
        string sourceEventType,
        decimal cash,
        Dictionary<string, decimal>? components,
        Guid? book = null)
        => new(
            "fund-alpha",
            sourceEventType,
            cash,
            "USD",
            new DateOnly(2026, 5, 31),
            "controller@meridian.local",
            book ?? _componentBook,
            new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master"),
            EconomicComponents: components);

    private static PostPostingRuleJournalCandidateRequestDto LoanPaymentPost(
        Guid book,
        Guid period,
        Guid source,
        decimal cash,
        Dictionary<string, decimal> components)
    {
        var candidate = BuildCandidateRequest(book, period, source, AccountingBasisKindDto.Gaap, "gaap-accrual-v1") with
        {
            SourceEventType = LoanPayment,
            EventAmount = cash,
            Description = "Loan payment received",
            TreatmentKind = AccountingTreatmentKindDto.General,
            EvidenceLinks = ["provider://servicer/loan-payments/2026-05"],
            EconomicComponents = components,
        };
        return new PostPostingRuleJournalCandidateRequestDto(
            candidate,
            "reviewer@meridian.local",
            $"approval-{source:D}",
            "Reviewed servicer payment split.",
            EvidenceLinks: [ApprovalEvidence("fund-alpha", book, source)]);
    }

    private static async Task<AccountingPolicyService> CreateComponentPolicyServiceAsync()
    {
        var policyService = new AccountingPolicyService();
        await policyService.CreatePolicyAsync(new CreateAccountingPolicyRequest(
            AccountingBasisKindDto.Gaap,
            PolicyId: "gaap-accrual-v1",
            Version: "v1",
            DisplayName: "GAAP synthetic component posting",
            EffectiveFrom: new DateOnly(2026, 1, 1),
            RulePack: new AccountingPolicyRulePackDto(
                "gaap-component-rules",
                "v1",
                [
                    new AccountingPolicyRuleDto("policy.loan-payment", AccountingTreatmentKindDto.General,
                        SourceEventType: LoanPayment, RequiresEvidence: true, RequiresApproval: true),
                    new AccountingPolicyRuleDto("policy.bond-purchase", AccountingTreatmentKindDto.General,
                        SourceEventType: BondPurchase, RequiresEvidence: true, RequiresApproval: true),
                ])));
        return policyService;
    }

    private static async Task<AccountingConfigurationService> CreateComponentConfigurationAsync(Guid ledgerBookId)
    {
        var config = new AccountingConfigurationService(
            new InMemoryAccountingConfigurationStore(),
            new InMemoryAccountingActionAuditStore());
        await SeedComponentConfigurationAsync(config, ledgerBookId);
        return config;
    }

    private static async Task SeedComponentConfigurationAsync(AccountingConfigurationService config, Guid ledgerBookId)
    {
        foreach (var (id, path, name, type) in new[]
                 {
                     ("cash", "assets/cash", "Operating Cash", "Asset"),
                     ("loan-principal", "assets/loans/principal", "Loan Principal", "Asset"),
                     ("accrued-interest", "assets/accrued-interest", "Accrued Interest Receivable", "Asset"),
                     ("bond-investments", "assets/investments/bonds", "Bond Investments at Cost", "Asset"),
                     ("interest-income", "income/interest", "Interest Income", "Revenue"),
                     ("commission-expense", "expense/commissions", "Brokerage Commissions", "Expense"),
                 })
        {
            await config.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest(
                "fund-alpha", new ChartOfAccountsNodeDto(id, path, name, type), "controller@meridian.local",
                LedgerBookId: ledgerBookId));
        }

        await UpsertLoanPaymentRuleAsync(config, ledgerBookId);
        await UpsertBondPurchaseRuleAsync(config, ledgerBookId);
    }

    private static Task<AccountingConfigurationWorkspaceDto> UpsertLoanPaymentRuleAsync(
        AccountingConfigurationService config,
        Guid ledgerBookId,
        string ruleVersion = "v1",
        string interestIncomePath = "income/interest")
        => config.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            new PostingRuleDto(
                "posting.loan-payment",
                "Loan payment received",
                LoanPayment,
                TemplateId: "generated",
                RuleVersion: ruleVersion,
                EffectiveFrom: new DateOnly(2026, 1, 1),
                Priority: 100,
                Scope: new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master"),
                Formulas:
                [
                    new AccountingRuleFormulaDto("cash-received", AccountingRuleFormulaKindDto.SourceAmount, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.Principal, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.Interest, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.AccruedInterest, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                ],
                GeneratedPostings:
                [
                    new GeneratedPostingLineDto("cash", "assets/cash", AccountingTemplateLineSideDto.Debit, "cash-received", 0m,
                        Description: "Cash received"),
                    new GeneratedPostingLineDto("loan-principal", "assets/loans/principal", AccountingTemplateLineSideDto.Credit,
                        AccountingEconomicComponents.Principal, 0m, Description: "Relieve loan principal"),
                    new GeneratedPostingLineDto("interest-income", interestIncomePath, AccountingTemplateLineSideDto.Credit,
                        AccountingEconomicComponents.Interest, 0m, Description: "Recognize interest income"),
                    new GeneratedPostingLineDto("interest-receivable", "assets/accrued-interest", AccountingTemplateLineSideDto.Credit,
                        AccountingEconomicComponents.AccruedInterest, 0m, Description: "Relieve accrued interest receivable"),
                ]),
            "controller@meridian.local",
            LedgerBookId: ledgerBookId));

    private static Task<AccountingConfigurationWorkspaceDto> UpsertBondPurchaseRuleAsync(
        AccountingConfigurationService config,
        Guid ledgerBookId,
        string ruleVersion = "v1",
        string commissionAccountPath = "expense/commissions")
        => config.UpsertPostingRuleAsync(new UpsertPostingRuleRequest(
            "fund-alpha",
            new PostingRuleDto(
                "posting.bond-purchase",
                "Bond purchase settled",
                BondPurchase,
                TemplateId: "generated",
                RuleVersion: ruleVersion,
                EffectiveFrom: new DateOnly(2026, 1, 1),
                Priority: 100,
                Scope: new LedgerDimensionSetDto(FundId: "fund-alpha", EntityId: "entity-master"),
                Formulas:
                [
                    new AccountingRuleFormulaDto("cash-paid", AccountingRuleFormulaKindDto.SourceAmount, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.Principal, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.AccruedInterest, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                    new AccountingRuleFormulaDto(AccountingEconomicComponents.Commission, AccountingRuleFormulaKindDto.EconomicComponent, 0m),
                ],
                GeneratedPostings:
                [
                    new GeneratedPostingLineDto("investment", "assets/investments/bonds", AccountingTemplateLineSideDto.Debit,
                        AccountingEconomicComponents.Principal, 0m, Description: "Record investment principal"),
                    new GeneratedPostingLineDto("purchased-accrued", "assets/accrued-interest", AccountingTemplateLineSideDto.Debit,
                        AccountingEconomicComponents.AccruedInterest, 0m, Description: "Record accrued interest purchased"),
                    new GeneratedPostingLineDto("commission", commissionAccountPath, AccountingTemplateLineSideDto.Debit,
                        AccountingEconomicComponents.Commission, 0m, Description: "Record commission"),
                    new GeneratedPostingLineDto("cash", "assets/cash", AccountingTemplateLineSideDto.Credit, "cash-paid", 0m,
                        Description: "Cash paid"),
                ]),
            "controller@meridian.local",
            LedgerBookId: ledgerBookId));
}
