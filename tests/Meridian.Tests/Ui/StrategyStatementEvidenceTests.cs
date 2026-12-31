using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Archival;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class StrategyStatementEvidenceTests
{
    [Fact]
    public void ExactTrade_UsesRealMatcherAndRetainedCashLine()
    {
        var row = Read().Should().ContainSingle().Subject;
        row.RowReference.Should().Be("S1:1");
        row.MatchGroupId.Should().NotBeNullOrEmpty();
        row.CaseId.Should().BeNull();
        row.StatementAmount.Should().Be("-330");
        row.LedgerMinusStatement.Should().Be("0");
        row.Tolerance.Should().Be("0");
    }

    [Fact]
    public void IndependentReportActivity_RequiredWhenLedgerOmitsInternalFillId()
    {
        var result = Read("internal").Should().ContainSingle().Subject;
        result.RuleId.Should().Be("statement-transaction-exact-v1");
    }

    [Fact]
    public void AmountBreak_IsNotAMatchedAllocationOrAFee()
    {
        var row = Read("partial").Should().ContainSingle().Subject;
        row.MatchGroupId.Should().BeNull();
        row.BreakId.Should().NotBeNullOrEmpty();
        row.CaseId.Should().Be("case:" + row.BreakId);
        row.StatementAmount.Should().Be("-300");
        row.LedgerAmount.Should().Be("-330");
        row.LedgerMinusStatement.Should().Be("-30");
        row.Component.Should().Be("Trade");
    }

    [Theory]
    [InlineData("account")]
    [InlineData("book")]
    [InlineData("period")]
    [InlineData("line")]
    [InlineData("foreign-activity")]
    [InlineData("bundled")]
    [InlineData("security")]
    [InlineData("competing")]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("legacy")]
    [InlineData("duplicate")]
    [InlineData("source")]
    [InlineData("mapping")]
    [InlineData("policy")]
    [InlineData("hash")]
    [InlineData("future")]
    [InlineData("incomplete")]
    [InlineData("heuristic")]
    [InlineData("population")]
    public void IncompleteOrAmbiguousEvidence_NeverClears(string defect) => Read(defect).Should().BeEmpty();

    [Theory]
    [InlineData("S2,S1", true)]
    [InlineData("S1,S1", false)]
    [InlineData("S1,s1", false)]
    [InlineData("S1,,S2", false)]
    [InlineData("S1,S2,S3,S4,S5", false)]
    [InlineData("S1,../S2", false)]
    public void SelectedIds_AreBoundedUniqueAndCanonical(string selection, bool valid)
    {
        StrategyStatementEvidence.TrySelectIds(null, selection, out var ids).Should().Be(valid);
        if (valid)
            ids.Should().Equal("S1", "S2");
        else
            ids.Should().BeEmpty();
        StrategyStatementEvidence.TrySelectIds("S1", selection, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("duplicate-fill")]
    [InlineData("duplicate-journal")]
    [InlineData("changed")]
    public async Task SelectedComparisons_RequireCompleteStableNoncompetingEvidence(string defect)
    {
        var first = Read().Single();
        var second = first with { StatementRunId = "S2", FillId = Guid.NewGuid(), JournalId = Guid.NewGuid() };
        second = defect switch
        {
            "foreign" => second with { StatementRunId = "foreign" },
            "duplicate-fill" => second with { FillId = first.FillId },
            "duplicate-journal" => second with { JournalId = first.JournalId },
            _ => second
        };
        var calls = new List<string>();
        Task<IReadOnlyList<StrategyStatementAllocation>> ReadSelected(string id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(id);
            if (id == "S1")
                return Task.FromResult<IReadOnlyList<StrategyStatementAllocation>>([first]);
            return Task.FromResult<IReadOnlyList<StrategyStatementAllocation>>(defect == "missing" ? []
                : defect == "changed" && calls.Count == 4 ? [second with { StatementAmount = "-300" }] : [second]);
        }
        var result = await StrategyStatementEvidence.ReadSelectedAsync(["S1", "S2"], ReadSelected, default);
        if (defect == "valid")
        {
            result.Should().Equal(first, second);
            calls.Should().Equal("S1", "S2", "S1", "S2");
        }
        else
            result.Should().BeEmpty();
        calls.Should().OnlyContain(id => id == "S1" || id == "S2");
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("new-candidate")]
    [InlineData("removed")]
    [InlineData("overflow")]
    public async Task DiscoveredComparisons_WithholdAllocationWhenCandidatePopulationChanges(string scenario)
    {
        var row = Read().Single();
        var observations = 0;
        Task<string[]?> Discover(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<string[]?>(++observations == 1 ? ["S1"] : scenario switch
            {
                "new-candidate" => ["S1", "S2"],
                "removed" => [],
                "overflow" => null,
                _ => ["S1"]
            });
        }
        var result = await StrategyStatementEvidence.ReadDiscoveredAsync(Discover, (id, _) =>
            Task.FromResult<IReadOnlyList<StrategyStatementAllocation>>(id == "S1" ? [row] : []), default);
        result.Changed.Should().Be(scenario != "stable");
        result.Rows.Should().HaveCount(scenario == "stable" ? 1 : 0);
        observations.Should().Be(2);
    }

    [Fact]
    public async Task RecoveryLookup_DoesNotInitializeMissingStore()
    {
        using var root = new TemporaryRoot();
        var reader = new FileStatementRunRecoveryRepository(root.Path);
        (await reader.GetAsync("S1")).Should().BeNull();
        Directory.Exists(root.Path).Should().BeFalse();
    }

    private sealed class TemporaryRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, true);
        }
    }

    [Fact]
    public async Task RetainedFiles_RequireExactOriginAndMapping_RepeatedReadsDoNotChangeFiles()
    {
        using var root = new TemporaryRoot();
        var fixture = Fixture("internal");
        var (account, binding, trade, canonical, checkpoint, artifact, at) = fixture;
        var writer = new AtomicFileWriterAdapter();
        var store = new JsonCanonicalStatementStore(root.Path, writer);
        var matches = new FileStatementRunMatchArtifactStore(root.Path, writer);
        var recovery = new FileStatementRunRecoveryRepository(root.Path);
        (await store.TrySaveImportWithSourceAsync(canonical.Import, canonical.Rows, Source, Source)).Should().BeTrue();
        await matches.SaveAsync(artifact);
        (await recovery.TryCreateAsync(checkpoint)).Should().BeTrue();
        var accounts = Substitute.For<IAccountQueryService>();
        var active = new AccountSummaryDto(account, AccountTypeDto.Custody, null, Guid.Parse(binding.FundProfileId),
            null, null, "external", "Custodian", "USD", "synthetic", true, at.AddYears(-1), null, null, null, null, null);
        accounts.GetAccountAsync(account, Arg.Any<CancellationToken>()).Returns(active);
        var time = Substitute.For<TimeProvider>();
        time.GetUtcNow().Returns(at);
        using var services = new ServiceCollection().AddSingleton(accounts).AddSingleton(time)
            .AddSingleton<ICanonicalStatementStore>(store).AddSingleton<IStatementRunMatchArtifactStore>(matches)
            .AddSingleton<IStatementRunRecoveryRepository>(recovery).BuildServiceProvider();
        var book = new LedgerBookRecord(binding.LedgerBookId, binding.FundProfileId, account,
            FundStructureNodeKindDto.Account, "synthetic", "USD", at.AddYears(-1), at);
        var period = new LedgerAccountingPeriod(binding.AccountingPeriodId, book.LedgerBookId,
            2026, 12, "December", canonical.Import.StatementPeriodStart, binding.AsOfDate, "Open", at.AddMonths(-1), null, 1);
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>()).Returns(period);

        const string scope = "local-paper:paper";
        var report = new ExecutionReport
        {
            OrderId = trade.Order,
            ReportType = ExecutionReportType.PartialFill,
            OrderStatus = OrderStatus.PartiallyFilled,
            Symbol = trade.Symbol,
            Side = OrderSide.Buy,
            ExecutionId = "execution-2",
            BrokerActivityId = trade.BrokerActivityId,
            FilledQuantity = 70,
            FillPrice = 11,
            Timestamp = trade.Created
        };
        var admission = new ExecutionJournalEntry(1, "event", scope, account, trade.Order, "PartialFill", trade.Created, Report: report);
        var order = new JournalOrder(trade.Order, scope, account, trade.Symbol, "Buy", "PartiallyFilled", 100, 70,
            null, "strategy", "run", null, trade.Created, trade.Created, [admission], trade.Attempt);
        var fill = new StrategyExecutionEvidence(trade.Fill, "event", trade.Created, trade.Created, "30", "Shares",
            "11", "1", "1.50", "0", trade.Security, "Failed")
        {
            CurrentHandoff = new("Pending", book.LedgerBookId, period.PeriodId, trade.Created, null, [], "1.5", "USD")
        };
        var attempt = new StrategyAttemptEvidence(order.OrderId, trade.Attempt, "local-paper", trade.Symbol,
            "Buy", order.Status, "100", "70", "30", null, "admitted", trade.Created, [fill], []);
        var commission = new StrategyCommissionEvidence(trade.Fill, book.LedgerBookId, period.PeriodId, trade.Journal,
            null, order.OrderId, trade.Attempt, "Failed", at, "30", "0", "USD", "1.5", "0", "1.5", "-331.5", "-330");
        var tags = new Dictionary<string, string>
        {
            ["source.orderId"] = trade.Order,
            ["source.attemptId"] = trade.Attempt,
            ["source.executionScope"] = scope,
            ["source.reportHash"] = PaperSessionFillRecord.ComputeCanonicalHash(report),
            ["externalTransactionId"] = trade.Fill.ToString("D")
        };
        var journal = new JournalEntry(trade.Journal, trade.Created, "trade",
            [new LedgerEntry(trade.CashLine, trade.Journal, trade.Created, LedgerAccounts.CashFor(account.ToString("D")), 0, 330, "trade"),
             new LedgerEntry(Guid.NewGuid(), trade.Journal, trade.Created, new LedgerAccount("Shares", LedgerAccountType.Asset), 330, 0, "trade")],
            new JournalEntryMetadata(SecurityId: trade.Security, FillId: trade.Fill, FinancialAccountId: account.ToString("D"),
                EffectiveDate: trade.Date, Tags: tags));
        var posting = new LedgerExecutionPosting(new(journal, account, period.PeriodId, null, null, 1, trade.Created), null);
        Task<IReadOnlyList<StrategyStatementAllocation>> Load(JournalOrder selected, JournalOrder? extra = null) =>
            StrategyStatementEvidence.ReadAsync(services, ledger, new("tenant", "company"), book, "S1",
                [attempt], [selected], new(extra == null ? [selected] : [selected, extra], Guid.NewGuid(), 1),
                [commission], [posting], default);
        Dictionary<string, string> Files() => Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => Sha256Digest.Compute(File.ReadAllBytes(path)));
        var before = Files();
        (await Load(order)).Should().ContainSingle().Which.LedgerAmount.Should().Be("-330");
        (await Load(order)).Should().ContainSingle().Which.StatementRunId.Should().Be("S1");
        (await Load(order with { Scope = "paper:other" })).Should().BeEmpty();
        (await Load(order, order with { AttemptId = "another-attempt" })).Should().BeEmpty();
        var retry = admission with { EventId = "repeat" };
        (await Load(order with { Events = [admission, retry] })).Should().ContainSingle();
        var conflict = retry with { Report = report with { ExecutionId = "another-execution" } };
        (await Load(order with { Events = [admission, conflict] })).Should().BeEmpty();
        accounts.GetAccountAsync(account, Arg.Any<CancellationToken>()).Returns(active with { Institution = "other" });
        (await Load(order)).Should().BeEmpty();
        Files().Should().BeEquivalentTo(before);
    }

    private static readonly byte[] Source = "external,ABC,30,11,-330,trade,2026-12-27,USD,broker-123"u8.ToArray();

    private static IReadOnlyList<StrategyStatementAllocation> Read(string defect = "")
    {
        var (account, binding, trade, canonical, checkpoint, artifact, at) = Fixture(defect);
        return StrategyStatementEvidence.Project(account, binding, [trade], canonical, checkpoint, artifact,
            defect == "future" ? at.AddTicks(-1) : at, default);
    }

    private static (Guid, StatementAccountingScope, StrategyStatementEvidence.Trade, BrokerStatementImportResult,
        StatementRunRecoveryCheckpoint, StatementRunMatchArtifact, DateTimeOffset) Fixture(string defect)
    {
        var hash = Sha256Digest.Compute(Source);
        var account = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-12-31T23:00:00Z");
        var day = new DateOnly(2026, 12, 27);
        var binding = new StatementAccountingScope(Guid.NewGuid().ToString("D"), Guid.NewGuid(), Guid.NewGuid(), new(2026, 12, 31));
        var trade = new StrategyStatementEvidence.Trade(Guid.NewGuid(), "O1", "A1", Guid.NewGuid(), Guid.NewGuid(), -330, day, at.AddDays(-4), Guid.NewGuid(), "ABC", "30", "11", "broker-123", hash);
        var profile = StatementToleranceProfile.Default;
        var import = new CanonicalStatementImport("S1", "synthetic", binding.AsOfDate, at, "synthetic.csv", hash, 1, 1)
        {
            SourceInstitution = "synthetic",
            ExternalAccountId = "external",
            FundAccountId = account.ToString("D"),
            AccountingScope = binding,
            StatementPeriodStart = new(2026, 12, 1),
            ToleranceProfileId = profile.ProfileId,
            ExecutedMappingFingerprint = hash
        };
        var external = defect == "foreign-activity" ? "another-activity" : trade.BrokerActivityId;
        var row = new CanonicalStatementRow("S1", 1, "external", "ABC", 30, 11, defect == "partial" ? -300 : -330,
            "trade", day, hash)
        { ExternalTransactionId = defect == "heuristic" ? null : external };
        row = defect switch
        {
            "bundled" => row with { FeesCommission = 1.50m },
            "security" => row with { SecurityId = Guid.NewGuid() },
            "competing" => row with { ObligationKey = "other" },
            _ => row
        };
        var canonical = new BrokerStatementImportResult(import, [row]);
        var txn = new InternalLedgerTransaction($"internal-txn:external:{trade.Journal:D}", defect == "internal" ? null : external, "external",
            "ABC", "USD", day, day, "trade", 30, -330, $"internal:journal:{trade.Journal:D}")
        {
            Price = 11,
            LedgerOperand = defect == "legacy" ? null : new(
                defect == "book" ? Guid.NewGuid() : binding.LedgerBookId,
                defect == "period" ? Guid.NewGuid() : binding.AccountingPeriodId,
                defect == "account" ? Guid.NewGuid() : account, trade.Journal,
                [defect == "line" ? Guid.NewGuid() : trade.CashLine], defect == "currency" ? "CAD" : "USD",
                defect == "amount" ? "-300" : "-330")
        };
        var populations = new InternalReconciliationPopulations([], [], [txn]);
        var match = StatementRunMatcher.Match(import, canonical.Rows, populations, profile,
            IdentityReconciliationFxRateProvider.Instance, "USD", at);
        var artifact = StatementRunComparisonEvidence.Retain(new StatementRunMatchArtifact("S1", "S1",
            match.Breaks.Select(b => b.Record).ToArray(),
            match.Breaks.Select(b => new ReconciliationCase("case:" + b.Record.BreakId, "S1", "Closed", "amount", 1,
                "synthetic", at, [])
            {
                EvidenceReferences = ["statement-row:S1:1", $"statement-hash:{hash}", $"internal-record:{txn.EvidenceReference}"]
            }).ToArray(), match.MatchCount)
        {
            MatchGroups = match.MatchGroups,
            MatchGroupAllocations = match.GroupAllocations,
            CaseMatchEvidence = match.Breaks.ToDictionary(b => b.Record.BreakId, b => b.MatchEvidence)
        }, canonical.Rows, populations, profile, hash, binding.AsOfDate);
        if (defect == "duplicate")
        {
            var group = match.MatchGroups.Single();
            var copies = match.GroupAllocations.ToDictionary();
            copies.Add("duplicate", copies[group.MatchGroupId]);
            artifact = artifact with { MatchCount = 2, MatchGroups = [group, group with { MatchGroupId = "duplicate" }], MatchGroupAllocations = copies };
        }
        artifact = defect switch
        {
            "mapping" => artifact with { SourceComparisonMappingFingerprint = new string('b', 64) },
            "policy" => artifact with { ExecutedTolerancePolicy = null },
            "population" => artifact with { SourceComparisonPopulationKinds = ["cash"] },
            _ => artifact
        };
        var checkpoint = new StatementRunRecoveryCheckpoint(StatementRunRecoveryCheckpoint.CurrentSchemaVersion,
            "S1", "S1", hash, hash, StatementRunRecoveryStage.Completed, StatementRunRecoveryStatus.Completed,
            new(StatementDurabilityHashing.Hash(canonical), 1),
            new(defect == "hash" ? hash : StatementDurabilityHashing.Hash(artifact), artifact.MatchCount + artifact.Breaks.Count),
            null, null, artifact.MatchCount, null, null, null, at, at);
        if (defect == "incomplete")
            checkpoint = checkpoint with { Status = default };
        if (defect == "source")
            canonical = canonical with { Rows = [row with { CashAmount = -20 }] };
        return (account, binding, trade, canonical, checkpoint, artifact, at);
    }
}
