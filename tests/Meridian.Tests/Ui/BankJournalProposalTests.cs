using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Banking;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class BankJournalProposalTests
{
    [Theory]
    [InlineData("Bank fee", "-9007199254740992.123456", AccountingTemplateLineSideDto.Credit, "Expenses:Bank fees")]
    [InlineData("Interest expense", "-3.000001", AccountingTemplateLineSideDto.Credit, "Expenses:Bank fees")]
    [InlineData("Interest income", "0.000001", AccountingTemplateLineSideDto.Debit, "Income:Interest")]
    public async Task CurrentStatementProducesBalancedDirectionsAndExactAmountsWithoutPosting(
        string category, string signed, AccountingTemplateLineSideDto side, string offset)
    {
        var h = new BankProposalHarness(category, signed);
        var first = await h.Review();
        first.BlockedReason.Should().BeNull();
        var proposal = first.Proposal!;
        proposal.Amount.Should().Be(signed.TrimStart('-'));
        proposal.Category.Should().Be(category);
        proposal.AccountingDate.Should().Be(h.Booking);
        proposal.CashSide.Should().Be(side);
        proposal.CashAccountPath.Should().Be("Assets:Cash");
        proposal.OffsetAccountPaths.Should().ContainSingle().Which.Should().Be(offset);
        proposal.StatementLineId.Should().Be(h.Bank.StatementLineIds.Single());
        proposal.BankLineId.Should().Be(h.Bank.Feed.Single().LineId);
        proposal.Fingerprint.Should().HaveLength(64);
        h.Chart = h.Chart with { ChartOfAccounts = h.Chart.ChartOfAccounts.Reverse().ToArray() };
        (await h.Review()).Proposal!.Fingerprint.Should().Be(proposal.Fingerprint);
        h.Chart = h.Chart with { ConfigurationVersion = "changed" };
        (await h.Review()).Proposal!.Fingerprint.Should().NotBe(proposal.Fingerprint);
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(h.Item).Should().Contain("free-form");
        h.Item.StatementEvidence!.Match.Residuals.Should().BeEmpty();
        h.Item.Variance.Should().Be(0);
    }

    [Fact]
    public async Task RejectsMissingDisputedSplitOrContradictoryEvidenceEvenWithMatchingAmounts()
    {
        var h = new BankProposalHarness();
        var bank = h.Bank;
        var movement = bank.Classifications!.Single();
        foreach (var invalid in new[]
        {
            bank with { Status = "StatementOnly" }, bank with { Rule = "bank-amount-date-v1" },
            bank with { CandidateCount = 2 }, bank with { Feed = [] }, bank with { Residual = "0.000001" },
            bank with { Feed = [bank.Feed[0], bank.Feed[0]] }, bank with { LedgerEntryIds = [Guid.NewGuid()] },
            bank with { Classifications = null }, bank with { Classifications = [movement with { ReviewRequired = true }] },
            bank with { Classifications = [movement with { Category = "Interest income", Rule = "bank-class-interest-v1" }] },
            bank with { Classifications = [movement with { Amount = "20" }] },
            bank with { Classifications = [movement with { LineId = Guid.NewGuid() }] },
            bank with { StatementTotal = "-20.10" }, bank with { FeedTotal = "unknown" },
            bank with { StatementLineIds = [] }, bank with { AccountId = Guid.NewGuid() },
            bank with { StatementReceiptId = Guid.NewGuid() }
        })
        {
            h.SetMatch(h.Match with { BankActivity = invalid });
            (await h.Review()).Proposal.Should().BeNull();
        }
    }

    [Fact]
    public async Task RequiresOpenPeriodCurrentComparisonAndAnAuthorizedCaseWithTheSameHash()
    {
        var h = new BankProposalHarness();
        var item = h.Item;
        foreach (var invalid in new[]
        {
            item with { CompanyId = "other" }, item with { TenantId = "other" }, item with { LedgerBookId = Guid.NewGuid() },
            item with { FundProfileId = "different" }, item with { SourceImportId = "successor" },
            item with { FundAccountId = Guid.NewGuid().ToString("D") }, item with { Variance = 1m },
            item with { StatementEvidence = item.StatementEvidence! with { MatchArtifactSha256 = Sha256Digest.ComputeUtf8("other") } },
            item with { StatementEvidence = item.StatementEvidence! with { Match = h.Match with { Tier = "Exact" } } },
            item with { AccountingPeriodId = Guid.NewGuid().ToString() },
            item with { Status = ReconciliationBreakQueueStatus.Resolved }
        })
            (await h.Service.ReviewAsync(invalid, default)).Proposal.Should().BeNull();

        var original = h.Run;
        h.Run = h.Run with { BankReview = h.Run.BankReview! with { Current = false } };
        (await h.Review()).BlockedReason.Should().Contain("Resume");
        h.Run = original with { CaseMatchEvidence = null };
        (await h.Review()).Proposal.Should().BeNull();
        h.Run = original;
        h.Intake.ResolveAccountingScopeAsync(Arg.Any<StatementReconciliationIntakeScopeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<StatementAccountingScope>>(_ => throw new StatementReconciliationIntakeAuthorityException("closed", "period locked"));
        (await h.Review()).BlockedReason.Should().Contain("open accounting period");
    }

    [Fact]
    public async Task OnlyTheLatestUnlinkedOccurrenceCanProposeAndCompetingSettlementDatesBlockIt()
    {
        var h = new BankProposalHarness();
        var at = DateTimeOffset.UnixEpoch;
        var current = new ReconciliationBreakLineageDto("line", "scope", "case", 1, "New", at, at, at, "run");
        var item = h.Item with { Lineage = current };
        (await h.Service.ReviewAsync(item, default)).Proposal.Should().NotBeNull();
        foreach (var stale in new[]
        {
            item with { Lineage = current with { LastObservedRunId = "next" } },
            item with { Lineage = current with { ClearedAt = at, ClearedByRunId = "next" } },
            item with { Lineage = current with { ObservationState = "Cleared" } },
            item with { EvidenceLinks = ["ledger-event:" + Guid.NewGuid()] },
            item with { EvidenceLinks = [ReconciliationBreakAdjustmentService.BuildJournalLink("fund", Guid.NewGuid())] }
        })
            (await h.Service.ReviewAsync(stale, default)).Proposal.Should().BeNull();

        var value = h.Booking.AddDays(2);
        var source = h.Match.SourceAllocations[0] with { SettlementDate = value };
        var movement = h.Bank.Classifications!.Single() with { ValueDate = value };
        h.SetMatch(h.Match with { SourceAllocations = [source], BankActivity = h.Bank with { Classifications = [movement] } });
        (await h.Review()).Proposal.Should().NotBeNull();
        var other = source with { ExternalTransactionId = null, RecordDate = value.AddDays(1), TransactionType = "transaction" };
        h.Run = h.Run with
        {
            CaseMatchEvidence = new Dictionary<string, RetainedStatementMatchEvidence>(h.Run.CaseMatchEvidence!)
            {
                ["ledger-only"] = h.Match with { BankActivity = null, SourceAllocations = [], LedgerAllocations = [other] }
            }
        };
        (await h.Review()).BlockedReason.Should().Contain("competing");
    }

    [Fact]
    public async Task RejectsArchivedAmbiguousCrossAccountCrossCurrencyAndInactiveCharts()
    {
        var h = new BankProposalHarness();
        var chart = h.Chart;
        var cash = chart.ChartOfAccounts[0];
        var expense = chart.ChartOfAccounts[1];
        foreach (var invalid in new[]
        {
            chart with { ChartOfAccounts = [cash with { IsArchived = true }, expense] },
            chart with { ChartOfAccounts = [cash, cash with { Path = "Assets:Operating", NodeId = "other" }, expense] },
            chart with { ChartOfAccounts = [cash with { FinancialAccountId = Guid.NewGuid().ToString() }, expense] },
            chart with { ChartOfAccounts = [cash, expense with { AccountType = "Revenue" }] },
            chart with { Status = AccountingConfigurationStatusDto.Draft },
            chart with { ValidationIssues = [new("chart", AccountingConfigurationValidationSeverityDto.Critical, "Unbalanced")] },
            chart with { LedgerBooks = [chart.LedgerBooks.Single() with { BaseCurrency = "EUR" }] },
            chart with { TenantId = "other" }
        })
        {
            h.Chart = invalid;
            (await h.Review()).Proposal.Should().BeNull();
        }
    }
}

internal sealed class BankProposalHarness
{
    public DateOnly Booking { get; } = new(2026, 5, 15);
    public BankActivityMatchEvidence Bank { get; }
    public RetainedStatementMatchEvidence Match { get; }
    public ReconciliationBreakQueueItem Item { get; private set; }
    public AccountingConfigurationWorkspaceDto Chart { get; set; }
    public StatementRunWorkflowResult Run { get; set; }
    public IStatementReconciliationIntakeAuthority Intake { get; } = Substitute.For<IStatementReconciliationIntakeAuthority>();
    public BankJournalReviewAdapter Service { get; private set; }
    public Dictionary<string, StatementRunWorkflowResult> OtherRuns { get; } = [];
    public Dictionary<Guid, Guid?> Entities { get; } = [];
    private readonly IStatementRunWorkflowService _runs = Substitute.For<IStatementRunWorkflowService>();
    public IAccountingConfigurationService Configuration { get; } = Substitute.For<IAccountingConfigurationService>();

    public Task<BankJournalReview> Review() => Service.ReviewAsync(Item, default);
    public void SetMatch(RetainedStatementMatchEvidence match)
    {
        Item = Item with { StatementEvidence = Item.StatementEvidence! with { Match = match } };
        Run = Run with { CaseMatchEvidence = new Dictionary<string, RetainedStatementMatchEvidence> { ["source"] = match } };
    }

    /// <summary>The capital-call records and bank evidence store a deposit review reads.</summary>
    public List<PrivateCapitalCallDto> Calls { get; } = [];
    public List<BankTransactionDto> RetainedCash { get; } = [];
    public List<PrivateCapitalPostingReceiptDto> Receipts { get; } = [];
    public IPrivateCapitalStore Capital { get; } = Substitute.For<IPrivateCapitalStore>();
    public IBankingStore Banking { get; } = Substitute.For<IBankingStore>();
    public IBankTransactionSource BankSource { get; } = Substitute.For<IBankTransactionSource>();

    /// <summary>Puts the account in a legal-entity book with one posted, unfunded call on two investors.</summary>
    public void UseCapitalCall()
    {
        var entity = Guid.NewGuid();
        Entities[Bank.AccountId] = entity;
        Chart = Chart with
        {
            LedgerBooks = [Chart.LedgerBooks[0] with { FundStructureNodeId = entity, FundStructureNodeKind = FundStructureNodeKindDto.Entity }],
            ChartOfAccounts = [.. Chart.ChartOfAccounts, new("calls", "Assets:Capital calls", "Capital Call Receivable", "Asset")]
        };
        var scope = new PrivateCapitalScopeDto("tenant", "company", entity.ToString("D"), "fund", Item.LedgerBookId!.Value, "USD");
        PrivateCapitalCallLineDto Line(string id, decimal amount) => new($"call-1:{id}", id, 1, $"investor-{id}", $"capital-{id}",
            amount, amount, 0m, IssuedAmount: amount);
        var call = new PrivateCapitalCallDto("call-1", scope, Item.AccountingPeriodId!, Booking.AddDays(-5), Booking.AddDays(5),
            160m, "Investments", "", [Line("a", 100m), Line("b", 60m)], "preparer", DateTimeOffset.UnixEpoch);
        Calls.Add(call with { PlanHash = PrivateCapitalCallPlanHash.Compute(call) });
    }

    /// <summary>Lets a transfer review find the other account's case, as the host does.</summary>
    public void UseQueue(IReconciliationBreakQueueRepository queue, ILedgerJournalStore? journals = null)
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => new AccountSummaryDto(call.Arg<Guid>(),
            AccountTypeDto.Bank, Entities.GetValueOrDefault(call.Arg<Guid>()), null, null, null, "bank", "Account " + call.Arg<Guid>().ToString("D")[..4],
            "USD", null, true, DateTimeOffset.UnixEpoch, null, null, null, null, null));
        Capital.ListCallsAsync(Arg.Any<PrivateCapitalScopeDto>(), Arg.Any<CancellationToken>()).Returns(_ => Calls.ToArray());
        Capital.GetCallAsync(Arg.Any<PrivateCapitalScopeDto>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Calls.SingleOrDefault(row => row.CallId == call.Arg<string>()));
        Capital.ListPostingReceiptsAsync(Arg.Any<PrivateCapitalScopeDto>(), Arg.Any<CancellationToken>()).Returns(_ => Receipts.ToArray());
        Banking.GetBankTransactionsAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns(_ => RetainedCash.ToArray());
        BankSource.GetBankTransactionsAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns(_ => RetainedCash.ToArray());
        Banking.InsertBankTransactionAsync(Arg.Any<BankTransactionDto>(), Arg.Any<CancellationToken>())
            .Returns(call => { RetainedCash.Add(call.Arg<BankTransactionDto>()); return Task.CompletedTask; });
        Service = new(_runs, Intake, Configuration, queue, accounts, Capital, Banking, journals: journals);
    }

    /// <summary>A case from another account's own statement run in the same fund, book and period.</summary>
    public ReconciliationBreakQueueItem OtherCase(string breakId, string amount, string category = "Transfer", DateOnly? booking = null,
        Guid? account = null, string? transactionId = null)
    {
        var date = booking ?? Booking;
        var (run, id, receipt, line) = ("run-" + breakId, account ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var bank = Bank with
        {
            AccountId = id,
            StatementReceiptId = receipt,
            StatementLineIds = [line],
            StatementTotal = amount,
            FeedTotal = amount,
            Feed = [new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, date, amount)],
            Classifications = [new(line, date, date.AddDays(1), amount, category, "bank-class-transfer-v1", "Test classification", true)]
        };
        var match = Match with
        {
            SourceAllocations = [Match.SourceAllocations[0] with { RecordDate = date, SettlementDate = date.AddDays(1), Amount = amount,
                TransactionType = "xfer", ExternalTransactionId = transactionId ?? "movement-" + breakId }],
            BankActivity = bank
        };
        OtherRuns[run] = Run with
        {
            Import = Run.Import with { ImportId = run, FundAccountId = id.ToString("D"), ExternalAccountId = "statement-" + breakId, ExpectedBankStatementReceiptId = receipt },
            Breaks = [Run.Breaks[0] with { ImportId = run }],
            BankReview = Run.BankReview! with { ReceiptId = receipt },
            CaseMatchEvidence = new Dictionary<string, RetainedStatementMatchEvidence> { ["source"] = match }
        };
        return Item with
        {
            BreakId = breakId,
            RunId = run,
            SourceImportId = run,
            FundAccountId = id.ToString("D"),
            StatementEvidence = Item.StatementEvidence! with { RunId = run, Match = match }
        };
    }

    public BankProposalHarness(string category = "Bank fee", string amount = "-20")
    {
        var account = Guid.NewGuid();
        var scope = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 5, 31));
        var receipt = Guid.NewGuid();
        var line = Guid.NewGuid();
        var rule = category switch { "Bank fee" => "bank-class-fee-v1", "Transfer" => "bank-class-transfer-v1", "Deposit" or "Payment" => "bank-class-settlement-v1", _ => "bank-class-interest-v1" };
        var at = DateTimeOffset.UnixEpoch;
        Bank = new("bank-transaction-id-v1", "Confirmed", 1, account, "USD", receipt, Guid.NewGuid(), 2, [line],
            [new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, Booking, amount)], [], amount, amount, "0",
            Sha256Digest.ComputeUtf8("bank"))
        {
            Classifications = [new(line, Booking, Booking, amount, category, rule, "Test classification", category is "Transfer" or "Deposit" or "Payment")]
        };
        Match = new("Unmatched", "No posted entry", null, "Net amount", [Bank.Rule],
            [new("source", "line", null, Booking, Booking, "0", amount, "USD", "0", category, "movement-1")],
            [], [])
        { BankActivity = Bank };
        var policy = new ExecutedStatementTolerancePolicy("policy", 1, scope.AsOfDate, Sha256Digest.ComputeUtf8("policy"));
        var hash = Sha256Digest.ComputeUtf8("match");
        var import = new CanonicalStatementImport("run", "bank", scope.AsOfDate, at, "synthetic", hash, 1, 1)
        {
            ExpectedBankStatementReceiptId = receipt,
            FundAccountId = account.ToString("D"),
            ExternalAccountId = "statement-account-1",
            AccountingScope = scope,
            StatementPeriodStart = new DateOnly(2026, 5, 1)
        };
        Run = new(import, [new("source", "run", "run", "line", "BANK_LEDGER_MISSING", category, 0, 0, true, at, "Open")], [])
        {
            ExecutedTolerancePolicy = policy,
            MatchArtifactSha256 = hash,
            BankReview = new(receipt, Sha256Digest.ComputeUtf8("population"), true, 0, 0, 0, 0)
        };
        Item = new("case", "run", "Statement", ReconciliationBreakCategory.CashMismatch,
            ReconciliationBreakQueueStatus.Open, 0, "Not in ledger", null, at, at,
            FundAccountId: import.FundAccountId, Version: 7, SourceType: "statement", SourceImportId: "run",
            SourceBreakId: "source", LedgerBookId: scope.LedgerBookId, AccountingPeriodId: scope.AccountingPeriodId.ToString("D"),
            AsOfDate: scope.AsOfDate)
        {
            TenantId = "tenant",
            CompanyId = "company",
            FundProfileId = scope.FundProfileId,
            StatementEvidence = new("run", hash, policy, Match)
        };
        SetMatch(Match);
        Chart = new("fund", scope.LedgerBookId, AccountingConfigurationStatusDto.Active, "active-v1", at,
            [new(scope.LedgerBookId, "fund", Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Main", "USD", at, at)],
            [new("cash", "Assets:Cash", "Cash", "Asset"), new("fee", "Expenses:Bank fees", "Bank fees", "Expense"),
             new("income", "Income:Interest", "Interest", "Revenue")], [], [], [], [], TenantId: "tenant", CompanyId: "company");
        Configuration.GetWorkspaceAsync("fund", scope.LedgerBookId, Arg.Any<CancellationToken>(), "tenant", "company").Returns(_ => Chart);
        _runs.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            call.Arg<string>() == "run" ? Run : OtherRuns.GetValueOrDefault(call.Arg<string>()));
        Intake.ResolveAccountingScopeAsync(Arg.Is<StatementReconciliationIntakeScopeRequest>(q =>
            q.TenantId == "tenant" && q.CompanyId == "company" && q.RequestedScope == scope), Arg.Any<CancellationToken>()).Returns(scope);
        Service = new(_runs, Intake, Configuration);
    }
}
