using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.FinancialOperations.Ledger;

/// <summary>
/// The rule behind a journal: whether it was activated, what the journal keeps about it, and what a later
/// reader can prove.
/// </summary>
/// <remarks>
/// One synthetic event runs through every case: a $1,200 loan payment of $1,000 principal and $200
/// interest not accrued before. Its journal, written by hand, is Dr Operating Cash 1,200 / Cr Loan
/// Principal 1,000 / Cr Interest Income 200.
/// </remarks>
public sealed partial class AccountingPostingCandidateServiceTests
{
    private static readonly string[] RuleActivationEvidence = ["evidence://accounting/configuration/activation-approval"];

    [Fact]
    public async Task RuleEvidence_ActivatedRule_IsShownOnThePreviewAndKeptOnTheJournal()
    {
        var ledger = await RuleLedger.CreateAsync();
        var active = await ledger.ActivateAsync();
        var request = ledger.LoanPayment();

        var preview = await ledger.Candidates().BuildCandidateAsync(request.Candidate);

        preview.HasBlockingIssues.Should().BeFalse(string.Join("; ", preview.Issues.Select(i => i.Code)));
        preview.RuleEvidence!.Standing.Should().Be(PostingRuleActivationStandingDto.Activated);
        preview.RuleEvidence.ActivatedConfigurationVersion.Should().Be(active.ConfigurationVersion);
        preview.RuleEvidence.RuleVersion.Should().Be("v1");
        ledger.Store.Appended.Should().BeEmpty("a preview posts nothing");

        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), request));

        AssertLoanPaymentJournal(ledger.Store.Appended.Should().ContainSingle().Subject.Entry);
        ledger.RecordedEvidence(0).Should().BeEquivalentTo(preview.RuleEvidence);
    }

    [Fact]
    public async Task RuleEvidence_DraftThatChangesNoJournal_StillCountsAsActivated()
    {
        var ledger = await RuleLedger.CreateAsync();
        var active = await ledger.ActivateAsync();
        // Editing an unrelated rule returns the whole configuration to draft.
        await UpsertBondPurchaseRuleAsync(ledger.Configuration, ledger.Book, ruleVersion: "v2");

        var preview = await ledger.Candidates(requireActivated: true).BuildCandidateAsync(ledger.LoanPayment().Candidate);

        preview.HasBlockingIssues.Should().BeFalse();
        preview.RuleEvidence!.ConfigurationStatus.Should().Be(AccountingConfigurationStatusDto.Draft);
        preview.RuleEvidence.Standing.Should().Be(PostingRuleActivationStandingDto.MatchesActivated);
        preview.RuleEvidence.ActivatedConfigurationVersion.Should().Be(active.ConfigurationVersion);
        preview.RuleEvidence.DifferencesFromActivated.Should().BeEmpty();
        preview.RuleEvidence.UnactivatedRule.Should().BeNull();
    }

    // The configuration label does not move on an edit and neither does this rule's label, so without the
    // evidence the journal would read as posted under the activated v1.
    [Fact]
    public async Task RuleEvidence_RuleEditedInPlaceAfterActivation_IsNotMistakenForTheActivatedRule()
    {
        var ledger = await RuleLedger.CreateAsync();
        var active = await ledger.ActivateAsync();
        await ledger.RemapInterestAsync("v1");

        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));

        var evidence = ledger.RecordedEvidence(0);
        evidence.ConfigurationVersion.Should().Be(active.ConfigurationVersion);
        evidence.RuleVersion.Should().Be("v1");
        evidence.Standing.Should().Be(PostingRuleActivationStandingDto.DiffersFromActivated);
        evidence.DifferencesFromActivated.Should().Equal(
            "The rule was edited after activation while keeping the version label v1.",
            "Credit income/interest: 200.00 USD when activated, no line in this journal.",
            "Credit income/loan-interest: no line when activated, 200.00 USD in this journal.");
        evidence.UnactivatedRule!.GeneratedPostings.Should().Contain(line => line.AccountPath == "income/loan-interest");
    }

    [Fact]
    public async Task RuleEvidence_AccountReclassifiedWithoutTouchingTheRule_DiffersFromActivated()
    {
        var ledger = await RuleLedger.CreateAsync();
        await ledger.ActivateAsync();
        await ledger.Configuration.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest("fund-alpha",
            new ChartOfAccountsNodeDto("loan-principal", "assets/loans/principal", "Loan Principal", "Expense"),
            "controller@meridian.local", LedgerBookId: ledger.Book));

        var preview = await ledger.Candidates().BuildCandidateAsync(ledger.LoanPayment().Candidate);

        preview.IsBalanced.Should().BeTrue("the amounts still balance, which is why balance alone proves nothing");
        preview.RuleEvidence!.Standing.Should().Be(PostingRuleActivationStandingDto.DiffersFromActivated);
        preview.RuleEvidence.DifferencesFromActivated.Should().Equal(
            "Account assets/loans/principal was Asset when activated and is Expense in this journal.");
    }

    [Fact]
    public async Task RuleEvidence_ConfigurationNeverActivated_SaysSo()
    {
        var ledger = await RuleLedger.CreateAsync();

        var preview = await ledger.Candidates().BuildCandidateAsync(ledger.LoanPayment().Candidate);

        preview.HasBlockingIssues.Should().BeFalse("requiring activation is off by default");
        preview.RuleEvidence!.Standing.Should().Be(PostingRuleActivationStandingDto.NoActivatedRevision);
        preview.RuleEvidence.ActivatedConfigurationVersion.Should().BeNull();
        preview.RuleEvidence.UnactivatedRule.Should().NotBeNull();
    }

    [Fact]
    public async Task RuleEvidence_WhenActivationIsRequired_UnactivatedEditCannotPostUntilActivated()
    {
        var ledger = await RuleLedger.CreateAsync();
        await ledger.ActivateAsync();
        await ledger.RemapInterestAsync("v2");
        var request = ledger.LoanPayment();
        // Reviewed on a host that does not require activation, so only the posting check can refuse it.
        var reviewed = await ReviewAsync(ledger.Candidates(), request);

        var preview = await ledger.Candidates(requireActivated: true).BuildCandidateAsync(request.Candidate);
        var post = () => ledger.Posting(requireActivated: true).PostCandidateAsync(reviewed);

        preview.HasBlockingIssues.Should().BeTrue();
        preview.PostingCommand.Should().BeNull();
        preview.CanSubmitForApproval.Should().BeFalse();
        preview.Issues.Should().Contain(issue => issue.Code == "posting-candidate.rule-not-activated" && issue.BlocksCandidate);
        await post.Should().ThrowAsync<InvalidOperationException>().WithMessage("*activated rules only*The activated version of this rule is v1.*");
        ledger.Store.Appended.Should().BeEmpty();

        await ledger.ActivateAsync();
        (await ledger.Posting(requireActivated: true).PostCandidateAsync(reviewed)).WasReplay.Should().BeFalse();
        var recorded = ledger.RecordedEvidence(0);
        recorded.Standing.Should().Be(PostingRuleActivationStandingDto.Activated);
        recorded.RuleVersion.Should().Be("v2");

        // An identical retry after another edit returns the same journal and leaves its evidence alone.
        await UpsertBondPurchaseRuleAsync(ledger.Configuration, ledger.Book, ruleVersion: "v2");
        (await ledger.Posting(requireActivated: true).PostCandidateAsync(reviewed)).WasReplay.Should().BeTrue();
        ledger.Store.Appended.Should().ContainSingle();
        ledger.RecordedEvidence(0).Should().BeEquivalentTo(recorded);
    }

    // Same accounts, same amounts, another rule: the account check alone would accept the old review.
    [Fact]
    public async Task RuleEvidence_RuleRevisedAfterReviewWithTheSameLines_NeedsAFreshReview()
    {
        var ledger = await RuleLedger.CreateAsync();
        await ledger.ActivateAsync();
        var request = ledger.LoanPayment();
        var preview = await ledger.Candidates().BuildCandidateAsync(request.Candidate);
        var reviewed = Reviewed(request, preview);
        var workspace = await ledger.Configuration.GetWorkspaceAsync("fund-alpha", ledger.Book);
        await ledger.Configuration.UpsertPostingRuleAsync(new UpsertPostingRuleRequest("fund-alpha",
            workspace.PostingRules.Single(rule => rule.RuleId == "posting.loan-payment") with { EffectiveTo = new DateOnly(2026, 12, 31) },
            "controller@meridian.local", LedgerBookId: ledger.Book));

        var post = () => ledger.Posting().PostCandidateAsync(reviewed);

        await post.Should().ThrowAsync<InvalidOperationException>().WithMessage("*posting rule changed*");
        ledger.Store.Appended.Should().BeEmpty();
        var fresh = await ledger.Candidates().BuildCandidateAsync(request.Candidate);
        fresh.ResolvedAccounts.Should().BeEquivalentTo(preview.ResolvedAccounts, "only the rule changed");
        await ledger.Posting().PostCandidateAsync(Reviewed(request, fresh));
        AssertLoanPaymentJournal(ledger.Store.Appended.Should().ContainSingle().Subject.Entry);

        static PostPostingRuleJournalCandidateRequestDto Reviewed(
            PostPostingRuleJournalCandidateRequestDto request, PostingRuleJournalCandidateResultDto preview)
            => request with
            {
                ExpectedResolvedAccounts = preview.ResolvedAccounts,
                ExpectedPostingRule = new(preview.RuleEvidence!.RuleId, preview.RuleEvidence.RuleVersion, preview.RuleEvidence.RuleDefinitionDigest)
            };
    }

    [Fact]
    public async Task RuleLineage_AfterTheRuleIsRevised_ReturnsTheDefinitionThatPosted()
    {
        var ledger = await RuleLedger.CreateAsync();
        var revisionA = await ledger.ActivateAsync();
        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));
        await ledger.RemapInterestAsync("v2");
        await ledger.ActivateAsync();
        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));

        var first = await ledger.LineageAsync(0);
        var second = await ledger.LineageAsync(1);

        first.State.Should().Be(PostedJournalRuleLineageStateDto.DefinitionRetained);
        first.RuleVersion.Should().Be("v1");
        first.RuleConfigurationVersion.Should().Be(revisionA.ConfigurationVersion);
        first.Rule!.GeneratedPostings.Should().Contain(line => line.AccountPath == "income/interest");
        first.CurrentComparison.Should().Be(PostedJournalRuleComparisonDto.Changed);
        first.CurrentRuleVersion.Should().Be("v2");
        AssertLoanPaymentJournal(ledger.Store.Appended[0].Entry);

        second.RuleVersion.Should().Be("v2");
        second.Rule!.GeneratedPostings.Should().Contain(line => line.AccountPath == "income/loan-interest");
        second.CurrentComparison.Should().Be(PostedJournalRuleComparisonDto.Unchanged);
        ledger.Store.Appended[1].Entry.Lines.Should().Contain(line => line.Account.Name == "Loan Interest Income" && line.Credit == 200m);
    }

    // The edit that posted this journal was overwritten and never activated. Only the journal's copy survives.
    [Fact]
    public async Task RuleLineage_PostedFromAnEditThatWasLaterOverwritten_ReadsTheJournalsOwnCopy()
    {
        var ledger = await RuleLedger.CreateAsync();
        await ledger.ActivateAsync();
        await ledger.RemapInterestAsync("v2");
        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));
        await UpsertLoanPaymentRuleAsync(ledger.Configuration, ledger.Book);

        var lineage = await ledger.LineageAsync(0);

        lineage.State.Should().Be(PostedJournalRuleLineageStateDto.DefinitionRetained);
        lineage.RuleConfigurationVersion.Should().BeNull();
        lineage.Rule!.GeneratedPostings.Should().Contain(line => line.AccountPath == "income/loan-interest");
        lineage.Evidence!.Standing.Should().Be(PostingRuleActivationStandingDto.DiffersFromActivated);
        lineage.CurrentComparison.Should().Be(PostedJournalRuleComparisonDto.Changed);
    }

    [Fact]
    public async Task RuleLineage_WithoutRecordedEvidence_NeverPresentsAGuessAsProof()
    {
        var ledger = await RuleLedger.CreateAsync();
        var active = await ledger.ActivateAsync();
        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));
        var journal = await ledger.JournalAsync(0);

        var older = await ledger.LineageAsync(WithTags(journal, tags => tags.Remove(PostingRuleEvidenceDto.JournalTag)));
        older.State.Should().Be(PostedJournalRuleLineageStateDto.LabelOnly);
        older.Evidence.Should().BeNull();
        older.RuleConfigurationVersion.Should().Be(active.ConfigurationVersion);
        older.Summary.Should().Contain("does not prove");

        // Posted before anything was activated: the later activation cannot explain it.
        var earlier = await ledger.LineageAsync(WithTags(journal, tags => tags.Remove(PostingRuleEvidenceDto.JournalTag)) with
        {
            CreatedAt = active.UpdatedAtUtc.AddDays(-1)
        });
        earlier.State.Should().Be(PostedJournalRuleLineageStateDto.LabelOnly);
        earlier.Rule.Should().BeNull();

        var manual = await ledger.LineageAsync(WithTags(journal, tags => tags.Clear()));
        manual.State.Should().Be(PostedJournalRuleLineageStateDto.RuleNotRecorded);
        manual.Rule.Should().BeNull();
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("other-digest")]
    [InlineData("revision-missing")]
    public async Task RuleLineage_WhenEvidenceCannotBeConfirmed_ReportsTheDefinitionUnavailable(string fault)
    {
        var ledger = await RuleLedger.CreateAsync();
        await ledger.ActivateAsync();
        await ledger.Posting().PostCandidateAsync(await ReviewAsync(ledger.Candidates(), ledger.LoanPayment()));
        var evidence = ledger.RecordedEvidence(0);
        var journal = WithTags(await ledger.JournalAsync(0), tags => tags[PostingRuleEvidenceDto.JournalTag] = fault switch
        {
            "unreadable" => "{",
            "other-digest" => JsonSerializer.Serialize(evidence with { RuleDefinitionDigest = new string('0', 64) }, JsonSerializerOptions.Web),
            _ => JsonSerializer.Serialize(evidence with { ActivatedConfigurationVersion = "v-gone" }, JsonSerializerOptions.Web),
        });

        var lineage = await ledger.LineageAsync(journal);

        lineage.State.Should().Be(PostedJournalRuleLineageStateDto.DefinitionUnavailable);
        lineage.Rule.Should().BeNull("today's rule is never substituted");
    }

    [Fact]
    public async Task RuleEvidence_ConfigurationSavedBetweenRuleAndAccountReads_BlocksTheCandidate()
    {
        var ledger = await RuleLedger.CreateAsync();
        await ledger.ActivateAsync();
        var racing = new EditAfterFirstReadStore(ledger.ConfigurationStore);
        var candidates = ledger.Candidates(new AccountingConfigurationService(
            racing, new InMemoryAccountingActionAuditStore(), revisionStore: ledger.ConfigurationStore));

        var preview = await candidates.BuildCandidateAsync(ledger.LoanPayment().Candidate);

        preview.HasBlockingIssues.Should().BeTrue();
        preview.PostingCommand.Should().BeNull();
        preview.Issues.Should().Contain(issue => issue.Code == "posting-candidate.configuration-changed" && issue.BlocksCandidate);
    }

    [Fact]
    public void RuleEvidence_SurvivesTheAssetCanonicalizer()
    {
        var evidence = new PostingRuleEvidenceDto(1, "rule", "v1", "digest", "v-active", AccountingConfigurationStatusDto.Active,
            DateTimeOffset.UnixEpoch, PostingRuleActivationStandingDto.Activated, "v-active", []);
        var now = DateTimeOffset.UnixEpoch;
        var journalId = Guid.NewGuid();
        LedgerEntry Line(string account, decimal debit, decimal credit)
            => new(Guid.NewGuid(), journalId, now, new LedgerAccount(account, LedgerAccountType.Asset), debit, credit, "entry");
        var write = new LedgerJournalEntryWrite(
            new JournalEntry(journalId, now, "entry", [Line("Cash", 10m, 0m), Line("Loan", 0m, 10m)], new JournalEntryMetadata()),
            Guid.NewGuid(), Guid.NewGuid());
        var candidate = new PostingRuleJournalCandidateResultDto(
            new RuleDryRunResultDto("fund-alpha", null, "event", default, 10m, "USD", true, "rule", [], [], []),
            "rule", "v1", [], null, journalId, 10m, 10m, 0m, true, false, true, false, [], []);

        var canonical = AssetAccountingCandidateCanonicalizer.Canonicalize(
            new AccountingPostingCandidateWriteResult(candidate, write, evidence), Guid.NewGuid(), Guid.NewGuid(), 1, 1);

        canonical.RuleEvidence.Should().BeSameAs(evidence);
        canonical.Candidate.RuleEvidence.Should().BeNull("asset drafts are fingerprinted over the candidate");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(" ", false)]
    [InlineData("false", false)]
    [InlineData(" True ", true)]
    public void RuleActivationOptions_ReadTheSetting(string? value, bool required)
        => PostingRuleActivationOptions.Parse(value).RequireActivatedRules.Should().Be(required);

    [Fact]
    public void RuleActivationOptions_RefuseAnUnclearSettingAndUnknownEvidence()
    {
        var parse = () => PostingRuleActivationOptions.Parse("yes please");
        parse.Should().Throw<InvalidOperationException>().WithMessage("*Accounting:PostingRules:RequireActivatedRules*");
        new PostingRuleActivationOptions(true).Refusal(null).Should().NotBeNull();
        new PostingRuleActivationOptions().Refusal(null).Should().BeNull();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RuleEvidence_PostgresJournalKeepsItAcrossRestartReplayAndRuleRevision()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var book = await database.JournalStore.SaveLedgerBookAsync(BuildLedgerBook(Guid.NewGuid(), AccountingBasisKindDto.Gaap));
        var period = await database.JournalStore.SavePeriodAsync(BuildPeriod(Guid.NewGuid(), book.LedgerBookId), 0);
        var ledger = await RuleLedger.CreateAsync(book.LedgerBookId, period.PeriodId);
        await ledger.ActivateAsync();
        await ledger.RemapInterestAsync("v2");
        var reviewed = await ReviewAsync(ledger.Candidates(), ledger.LoanPayment());
        await new AccountingPostingCandidatePostService(ledger.Candidates(), database.JournalStore).PostCandidateAsync(reviewed);

        var restarted = database.RestartJournalStore();
        var journal = (await restarted.GetByPeriodAsync(period.PeriodId)).Should().ContainSingle().Subject;
        var recorded = journal.Entry.Metadata.Tags![PostingRuleEvidenceDto.JournalTag];
        // Activating the same rule changes what a new posting would record, not whether this is a retry.
        await ledger.ActivateAsync();
        (await new AccountingPostingCandidatePostService(ledger.Candidates(), restarted).PostCandidateAsync(reviewed))
            .WasReplay.Should().BeTrue();

        var after = (await restarted.GetByPeriodAsync(period.PeriodId)).Should().ContainSingle().Subject;
        after.Entry.Metadata.Tags![PostingRuleEvidenceDto.JournalTag].Should().Be(recorded);
        after.Entry.Lines.Select(line => (line.Account.Name, line.Debit, line.Credit)).Should().BeEquivalentTo(new[]
        {
            ("Operating Cash", 1200m, 0m), ("Loan Principal", 0m, 1000m), ("Loan Interest Income", 0m, 200m),
        });
        var lineage = await new PostedJournalRuleLineageReader(ledger.ConfigurationStore, ledger.Configuration).ReadAsync(after, book);
        lineage.State.Should().Be(PostedJournalRuleLineageStateDto.DefinitionRetained);
        lineage.Evidence!.Standing.Should().Be(PostingRuleActivationStandingDto.DiffersFromActivated,
            "it was not activated when it posted, and activating it later does not change that");
        lineage.CurrentComparison.Should().Be(PostedJournalRuleComparisonDto.Unchanged);
    }

    private static void AssertLoanPaymentJournal(JournalEntry entry)
        => entry.Lines.Select(line => (line.Account.Name, line.Account.AccountType, line.Debit, line.Credit))
            .Should().BeEquivalentTo(new[]
            {
                ("Operating Cash", LedgerAccountType.Asset, 1200m, 0m),
                ("Loan Principal", LedgerAccountType.Asset, 0m, 1000m),
                ("Interest Income", LedgerAccountType.Revenue, 0m, 200m),
            });

    private static LedgerJournalEntryRecord WithTags(LedgerJournalEntryRecord journal, Action<Dictionary<string, string>> change)
    {
        var tags = new Dictionary<string, string>(journal.Entry.Metadata.Tags!, StringComparer.OrdinalIgnoreCase);
        change(tags);
        return journal with
        {
            Entry = new JournalEntry(journal.Entry.JournalEntryId, journal.Entry.Timestamp, journal.Entry.Description,
                journal.Entry.Lines, journal.Entry.Metadata with { Tags = tags })
        };
    }

    /// <summary>One synthetic GAAP book with the loan-payment rule configured and revisions retained.</summary>
    private sealed class RuleLedger
    {
        private RuleLedger(Guid book, Guid period, AccountingPolicyService policy)
        {
            Book = book;
            Period = period;
            Policy = policy;
            Store = new RecordingLedgerJournalStore(BuildLedgerBook(book, AccountingBasisKindDto.Gaap), BuildPeriod(period, book));
            Configuration = new AccountingConfigurationService(
                ConfigurationStore, new InMemoryAccountingActionAuditStore(), revisionStore: ConfigurationStore);
        }

        public Guid Book { get; }
        public Guid Period { get; }
        private AccountingPolicyService Policy { get; }
        public RecordingLedgerJournalStore Store { get; }
        public InMemoryAccountingConfigurationStore ConfigurationStore { get; } = new();
        public AccountingConfigurationService Configuration { get; }

        public static async Task<RuleLedger> CreateAsync(Guid? book = null, Guid? period = null)
        {
            var ledger = new RuleLedger(book ?? Guid.NewGuid(), period ?? Guid.NewGuid(), await CreateComponentPolicyServiceAsync());
            await SeedComponentConfigurationAsync(ledger.Configuration, ledger.Book);
            // Activation requires the template the rules name to exist. Their generated postings, not its lines, build journals.
            await ledger.Configuration.UpsertTemplateAsync(new UpsertJournalEntryTemplateRequest("fund-alpha",
                new JournalEntryTemplateDto("generated", "Generated postings", "Reference only",
                [
                    new("debit", "assets/cash", AccountingTemplateLineSideDto.Debit, 1m),
                    new("credit", "assets/loans/principal", AccountingTemplateLineSideDto.Credit, 1m),
                ]), "controller@meridian.local", LedgerBookId: ledger.Book));
            return ledger;
        }

        public AccountingPostingCandidateService Candidates(bool requireActivated = false)
            => Candidates(Configuration, requireActivated);

        public AccountingPostingCandidateService Candidates(IAccountingConfigurationService configuration, bool requireActivated = false)
            => new(configuration, new AccountingJournalDraftService(Policy, new AccountingBasisProjectionService(Policy)),
                activationOptions: new PostingRuleActivationOptions(requireActivated));

        public AccountingPostingCandidatePostService Posting(bool requireActivated = false)
            => new(Candidates(requireActivated), Store, activationOptions: new PostingRuleActivationOptions(requireActivated));

        public Task<AccountingConfigurationWorkspaceDto> ActivateAsync()
            => Configuration.ActivateAsync(new ActivateAccountingConfigurationRequest(
                "fund-alpha", "controller@meridian.local", Book, EvidenceLinks: RuleActivationEvidence));

        public async Task RemapInterestAsync(string ruleVersion)
        {
            await Configuration.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest("fund-alpha",
                new ChartOfAccountsNodeDto("loan-interest-income", "income/loan-interest", "Loan Interest Income", "Revenue"),
                "controller@meridian.local", LedgerBookId: Book));
            await UpsertLoanPaymentRuleAsync(Configuration, Book, ruleVersion, "income/loan-interest");
        }

        public PostPostingRuleJournalCandidateRequestDto LoanPayment()
            => LoanPaymentPost(Book, Period, Guid.NewGuid(), 1200m, new()
            {
                [AccountingEconomicComponents.Principal] = 1000m,
                [AccountingEconomicComponents.Interest] = 200m,
                [AccountingEconomicComponents.AccruedInterest] = 0m,
            });

        public PostingRuleEvidenceDto RecordedEvidence(int index)
            => JsonSerializer.Deserialize<PostingRuleEvidenceDto>(
                Store.Appended[index].Entry.Metadata.Tags![PostingRuleEvidenceDto.JournalTag], JsonSerializerOptions.Web)!;

        public async Task<LedgerJournalEntryRecord> JournalAsync(int index)
            => (await Store.GetByPeriodAsync(Period)).Single(record => record.Entry.JournalEntryId == Store.Appended[index].Entry.JournalEntryId);

        public async Task<PostedJournalRuleLineageDto> LineageAsync(int index) => await LineageAsync(await JournalAsync(index));

        public Task<PostedJournalRuleLineageDto> LineageAsync(LedgerJournalEntryRecord journal)
            => new PostedJournalRuleLineageReader(ConfigurationStore, Configuration)
                .ReadAsync(journal, BuildLedgerBook(Book, AccountingBasisKindDto.Gaap));
    }

    /// <summary>Returns a later save from the second read on, as a concurrent editor would cause.</summary>
    private sealed class EditAfterFirstReadStore(IAccountingConfigurationStore inner) : IAccountingConfigurationStore
    {
        private int _reads;

        public async Task<AccountingConfigurationWorkspaceDto?> GetAsync(
            string fundProfileId, Guid? ledgerBookId = null, CancellationToken ct = default, string? tenantId = null, string? companyId = null)
        {
            var workspace = await inner.GetAsync(fundProfileId, ledgerBookId, ct, tenantId, companyId);
            return Interlocked.Increment(ref _reads) == 1 || workspace is null
                ? workspace
                : workspace with { UpdatedAtUtc = workspace.UpdatedAtUtc.AddSeconds(1) };
        }

        public Task SaveAsync(AccountingConfigurationWorkspaceDto workspace, CancellationToken ct = default) => inner.SaveAsync(workspace, ct);
    }
}
