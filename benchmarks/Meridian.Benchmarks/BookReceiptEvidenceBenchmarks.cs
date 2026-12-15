using System.Reflection;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Book receipt evidence (<see cref="BookReceiptEvidenceSource.LoadAsync"/>) for one book with
/// <see cref="Runs"/> completed daily statement runs. Each run holds <see cref="ReceiptsPerRun"/>
/// coupon receipts, each matched to its own posted cash journal, and the book also holds
/// <see cref="OtherJournalsPerRun"/> unmatched journals per day. Every receipt and posting is
/// complete, so the whole allocation path is measured.
/// </summary>
[MemoryDiagnoser]
public class BookReceiptEvidenceBenchmarks
{
    private BookReceiptEvidenceWorkload _workload = null!;

    [Params(20, 60)]
    public int Runs;

    [Params(25)]
    public int ReceiptsPerRun;

    [Params(100)]
    public int OtherJournalsPerRun;

    [GlobalSetup]
    public void Setup()
    {
        _workload = BookReceiptEvidenceWorkload.Create(Runs, ReceiptsPerRun, OtherJournalsPerRun);
        // Guard the workload: an incomplete run would skip the allocation work being measured.
        var snapshot = Load().GetAwaiter().GetResult();
        var receipts = Runs * ReceiptsPerRun;
        if (snapshot.Receipts.Count != receipts || snapshot.Postings.Count != receipts
            || snapshot.Coverage.Any(static c => !c.IsComplete))
            throw new InvalidOperationException("The receipt workload must establish every receipt and posting: "
                + string.Join("; ", snapshot.Coverage.Where(static c => !c.IsComplete).Select(static c => $"{c.Area}: {c.Reason}")));
    }

    [Benchmark]
    public Task<BookReceiptSourceSnapshotDto> Load() => _workload.Source.LoadAsync(_workload.Query, _workload.Expectations);
}

/// <summary>Deterministic book, statement runs, matches and journals for <see cref="BookReceiptEvidenceBenchmarks"/>.</summary>
public sealed class BookReceiptEvidenceWorkload
{
    public required BookReceiptEvidenceSource Source { get; init; }
    public required BookReceiptQueryDto Query { get; init; }
    public required IReadOnlyList<BookReceiptExpectationDto> Expectations { get; init; }

    public static BookReceiptEvidenceWorkload Create(int runs, int receiptsPerRun, int otherJournalsPerRun)
    {
        var random = new Random(42);
        Guid NextGuid()
        {
            Span<byte> bytes = stackalloc byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }

        var hash = Sha256Digest.ComputeUtf8("synthetic receipt evidence");
        var fundId = NextGuid();
        var fund = fundId.ToString("D");
        var bookId = NextGuid();
        var accountId = NextGuid();
        var periodId = NextGuid();
        var firstDay = new DateOnly(2026, 1, 1);
        var asOf = firstDay.AddDays(runs - 1);
        var opened = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookRecord(bookId, fund, fundId, FundStructureNodeKindDto.Fund, "Book", "USD", opened, opened);
        var period = new LedgerAccountingPeriod(periodId, bookId, 2026, 1, "FY2026", firstDay, new DateOnly(2026, 12, 31),
            "Open", opened, null, 1);
        var securities = Enumerable.Range(0, receiptsPerRun).Select(_ => NextGuid()).ToArray();
        var securityBySymbol = Enumerable.Range(0, receiptsPerRun).ToDictionary(static s => $"BOND{s:D4}",
            s => new WorkstationSecurityReference(securities[s], $"BOND{s:D4}", "Bond", "USD", SecurityStatusDto.Active, $"BOND{s:D4}"));

        var ledger = new List<LedgerJournalEntryRecord>(runs * (receiptsPerRun + otherJournalsPerRun));
        var expectations = new List<BookReceiptExpectationDto>(runs * receiptsPerRun);
        var summaries = new List<StatementRunSummaryDto>(runs);
        var authorizations = new Dictionary<string, StatementReconciliationRunAuthorization>(StringComparer.Ordinal);
        var imports = new Dictionary<string, BrokerStatementImportResult>(StringComparer.Ordinal);
        var artifacts = new Dictionary<string, StatementRunMatchArtifact>(StringComparer.Ordinal);
        var checkpoints = new Dictionary<string, StatementRunRecoveryCheckpoint>(StringComparer.Ordinal);
        long sequence = 0;

        LedgerJournalEntryRecord Journal(DateTimeOffset at, string description, LedgerAccount debit, LedgerAccount credit,
            decimal amount, JournalEntryMetadata metadata)
        {
            var id = NextGuid();
            var entry = new JournalEntry(id, at, description,
                [new LedgerEntry(NextGuid(), id, at, debit, amount, 0m, description),
                 new LedgerEntry(NextGuid(), id, at, credit, 0m, amount, description)], metadata);
            return new LedgerJournalEntryRecord(entry, fundId, periodId, null, null, ++sequence, at);
        }

        var cash = new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: accountId.ToString("D"));
        var income = new LedgerAccount("Interest Income", LedgerAccountType.Revenue);
        var expense = new LedgerAccount("Fund Expenses", LedgerAccountType.Expense);
        for (var day = 0; day < runs; day++)
        {
            var date = firstDay.AddDays(day);
            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var runId = $"statement-{date:yyyyMMdd}";
            var rows = new List<CanonicalStatementRow>(receiptsPerRun);
            var groups = new List<StatementRunMatchGroupRecord>(receiptsPerRun);
            var dayJournals = new List<LedgerJournalEntryRecord>(receiptsPerRun + otherJournalsPerRun);
            for (var s = 0; s < receiptsPerRun; s++)
            {
                var amount = 1_000m + (day * receiptsPerRun + s) % 997 + 0.25m;
                var journal = Journal(at, "Interest receipt", cash, income, amount,
                    new JournalEntryMetadata(ActivityType: "interest", SecurityId: securities[s], EffectiveDate: date));
                dayJournals.Add(journal);
                var row = new CanonicalStatementRow(runId, s + 1, "provider-account", $"BOND{s:D4}", 0m, 0m, amount, "interest",
                    date, $"row-{day}-{s}")
                { Currency = "USD", ExternalTransactionId = $"payment-{day}-{s}" };
                rows.Add(row);
                groups.Add(new StatementRunMatchGroupRecord($"match-{runId}-{s}", "Transaction", "Exact", ["exact"],
                    [$"{runId}:{row.SourceRowNumber}"], [$"internal:journal:{journal.Entry.JournalEntryId:D}"], 1m));
                expectations.Add(new BookReceiptExpectationDto($"coupon-{s}-{date:yyyyMMdd}", NextGuid(), securities[s], "Bond",
                    "Interest", date, "USD", 1m, amount, NextGuid(), "terms", NextGuid(), NextGuid(), [], []));
            }
            for (var o = 0; o < otherJournalsPerRun; o++)
            {
                dayJournals.Add(Journal(at.AddMinutes(o), "Fund expense", expense, cash, 10m + o,
                    new JournalEntryMetadata(ActivityType: "expense", EffectiveDate: date)));
            }
            // Matched receipts are interleaved with the day's other journals, as a posted book would hold them.
            ledger.AddRange(dayJournals.OrderBy(_ => random.Next()));

            var import = new CanonicalStatementImport(runId, "provider", date, at, "retained.csv", hash, rows.Count, rows.Count)
            {
                SourceInstitution = "provider",
                FundAccountId = accountId.ToString("D"),
                ExternalAccountId = "provider-account",
                StatementPeriodStart = date,
                StatementPeriodEnd = date,
                AccountingScope = new StatementAccountingScope(fund, bookId, periodId, date),
                ExecutedMappingFingerprint = hash
            };
            var canonical = new BrokerStatementImportResult(import, rows);
            var artifact = new StatementRunMatchArtifact(runId, runId, [], [], groups.Count)
            {
                MatchGroups = groups,
                SourceComparisonComplete = true,
                SourceComparisonMappingFingerprint = hash,
                SourceComparisonPolicyFingerprint = hash,
                SourceComparisonPopulationKinds = ["Transaction"]
            };
            summaries.Add(new StatementRunSummaryDto(runId, runId, StatementRunStatus.Completed, at, at, 0, 0, rows.Count, 0));
            authorizations[runId] = new StatementReconciliationRunAuthorization(runId, accountId, fund, bookId, periodId, date, date, date);
            imports[runId] = canonical;
            artifacts[runId] = artifact;
            checkpoints[runId] = new StatementRunRecoveryCheckpoint(StatementRunRecoveryCheckpoint.CurrentSchemaVersion, runId, runId,
                hash, hash, StatementRunRecoveryStage.Completed, StatementRunRecoveryStatus.Completed,
                new(StatementDurabilityHashing.Hash(canonical), canonical.Rows.Count),
                new(StatementDurabilityHashing.Hash(artifact), artifact.MatchCount), null, null, artifact.MatchCount,
                null, null, null, at, at);
        }

        var account = new AccountSummaryDto(accountId, AccountTypeDto.Custody, null, fundId, null, null, "account", "Custodian",
            "USD", "provider", true, opened, null, null, null, null, null);
        var inventory = new FundAccountsDto(fundId, [account], [], [], []);
        var ownership = new FundProfileOwnership(fund, "tenant", "company");
        IReadOnlyList<LedgerJournalEntryRecord> posted = ledger;
        IReadOnlyList<LedgerAccountingPeriod> periods = [period];
        IReadOnlyList<StatementRunSummaryDto> runList = summaries;

        var source = new BookReceiptEvidenceSource(
            Fake<IReconciliationApiService>((name, args) => name switch
            {
                nameof(IReconciliationApiService.ListStatementRunsAsync) => Task.FromResult(runList),
                nameof(IReconciliationApiService.GetStatementRunAuthorizationAsync) =>
                    Task.FromResult<StatementReconciliationRunAuthorization?>(authorizations.GetValueOrDefault((string)args[0]!)),
                _ => null
            }),
            Fake<ICanonicalStatementStore>((name, args) => name == nameof(ICanonicalStatementStore.GetImportAsync)
                ? Task.FromResult<BrokerStatementImportResult?>(imports.GetValueOrDefault((string)args[0]!)) : null),
            Fake<IStatementRunMatchArtifactStore>((name, args) => name == nameof(IStatementRunMatchArtifactStore.GetAsync)
                ? Task.FromResult<StatementRunMatchArtifact?>(artifacts.GetValueOrDefault((string)args[0]!)) : null),
            Fake<ILedgerJournalStore>((name, _) => name switch
            {
                nameof(ILedgerJournalStore.GetLedgerBookAsync) => Task.FromResult<LedgerBookRecord?>(book),
                nameof(ILedgerJournalStore.ListPeriodsAsync) => Task.FromResult(periods),
                nameof(ILedgerJournalStore.QueryAsync) => Task.FromResult(posted),
                _ => null
            }),
            Fake<ISecurityReferenceLookup>((name, args) => name == nameof(ISecurityReferenceLookup.GetByCanonicalAsync)
                ? Task.FromResult(securityBySymbol.GetValueOrDefault(((SecurityReferenceLookupRequest)args[0]!).Symbol ?? string.Empty)) : null),
            Fake<IFundProfileTenancyRegistry>((name, _) => name == nameof(IFundProfileTenancyRegistry.ResolveAsync)
                ? Task.FromResult<FundProfileOwnership?>(ownership) : null),
            Fake<IAccountQueryService>((name, _) => name == nameof(IAccountQueryService.GetFundAccountsAsync)
                ? Task.FromResult(inventory) : null),
            Fake<IStatementRunRecoveryRepository>((name, args) => name == nameof(IStatementRunRecoveryRepository.GetAsync)
                ? Task.FromResult<StatementRunRecoveryCheckpoint?>(checkpoints.GetValueOrDefault((string)args[0]!)) : null));

        return new BookReceiptEvidenceWorkload
        {
            Source = source,
            Query = new BookReceiptQueryDto(new BookReceiptScopeDto("tenant", "company", bookId), asOf),
            Expectations = expectations
        };
    }

    private static T Fake<T>(Func<string, object?[], object?> handler) where T : class
    {
        var fake = DispatchProxy.Create<T, FakeService>();
        ((FakeService)(object)fake).Handler = handler;
        return fake;
    }

    /// <summary>Serves only the reads the evidence source makes; every other member throws.</summary>
    public class FakeService : DispatchProxy
    {
        internal Func<string, object?[], object?> Handler { get; set; } = static (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler(targetMethod?.Name ?? string.Empty, args ?? []) ?? throw new NotSupportedException(targetMethod?.Name);
    }
}
