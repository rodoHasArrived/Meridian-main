using FluentAssertions;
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
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The journal index in <see cref="BookReceiptEvidenceSource"/> must return exactly what the
/// previous full-ledger scans returned. <see cref="LegacyBookReceiptEvidenceSource"/> keeps the
/// previous implementation verbatim; both read the same seeded book and must agree on every
/// receipt, posting, amount, order and coverage entry.
/// </summary>
public sealed class BookReceiptEvidenceSourceEquivalenceTests
{
    public static IEnumerable<object[]> Seeds => Enumerable.Range(1, 60).Select(static seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Indexed_journal_lookups_match_the_full_ledger_scan(int seed)
    {
        var book = SeededBook.Create(seed);

        var expected = await book.Load(new LegacyBookReceiptEvidenceSource(book.Reconciliation, book.Statements, book.Matches,
            book.Journals, book.Securities, book.Tenancy, book.Accounts, book.Recovery));
        var actual = await book.Load(new BookReceiptEvidenceSource(book.Reconciliation, book.Statements, book.Matches,
            book.Journals, book.Securities, book.Tenancy, book.Accounts, book.Recovery));

        actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task Seeded_books_reach_postings_overallocation_reversals_and_the_unreadable_ledger_path()
    {
        // Guard the oracle comparison above against a population that never reaches the changed code.
        var snapshots = new List<BookReceiptSourceSnapshotDto>();
        foreach (var seed in Enumerable.Range(1, 60))
        {
            var book = SeededBook.Create(seed);
            snapshots.Add(await book.Load(new BookReceiptEvidenceSource(book.Reconciliation, book.Statements, book.Matches,
                book.Journals, book.Securities, book.Tenancy, book.Accounts, book.Recovery)));
        }

        snapshots.Sum(static s => s.Postings.Count).Should().BeGreaterThan(100);
        snapshots.Should().Contain(static s => s.Postings.Any(static p => p.IsReversed));
        snapshots.Should().Contain(static s => s.Postings.Any(static p => !p.IsInferredAllocation));
        snapshots.Should().Contain(static s => s.Receipts.Any(static r => r.Allocations.Count > 0));
        snapshots.Should().Contain(static s => s.Coverage.Any(static c =>
            c.Reason == "Retained matches allocate the same journal cash more than once."));
        snapshots.Should().Contain(static s => s.Coverage.Any(static c =>
            c.Reason == "A retained journal match lacks unambiguous payment membership."));
        snapshots.Should().Contain(static s => s.Coverage.Any(static c =>
            c.Reason == "Matched journal cash does not equal the provider receipts."));
        // A repeated journal id cannot be read as one record; the whole load stays incomplete.
        snapshots.Should().Contain(static s => s.Coverage.Any(static c =>
            c.Reason == "The book's retained receipt evidence could not be read completely."));
    }

    private sealed class SeededBook
    {
        private static readonly string Hash = Sha256Digest.ComputeUtf8("synthetic receipt evidence");
        private readonly Random _random;
        private readonly List<LedgerJournalEntryRecord> _ledger = [];
        private readonly List<StatementRunSummaryDto> _runs = [];
        private readonly List<BookReceiptExpectationDto> _expectations = [];
        private readonly Guid[] _securities;
        private long _sequence;

        private SeededBook(int seed)
        {
            _random = new Random(seed);
            FundId = NextGuid();
            BookId = NextGuid();
            AccountId = NextGuid();
            PeriodId = NextGuid();
            _securities = [NextGuid(), NextGuid(), NextGuid()];
        }

        public Guid FundId { get; }
        public Guid BookId { get; }
        public Guid AccountId { get; }
        public Guid PeriodId { get; }
        public DateOnly AsOf { get; } = new(2026, 11, 20);
        public IReconciliationApiService Reconciliation { get; } = Substitute.For<IReconciliationApiService>();
        public ICanonicalStatementStore Statements { get; } = Substitute.For<ICanonicalStatementStore>();
        public IStatementRunMatchArtifactStore Matches { get; } = Substitute.For<IStatementRunMatchArtifactStore>();
        public IStatementRunRecoveryRepository Recovery { get; } = Substitute.For<IStatementRunRecoveryRepository>();
        public ILedgerJournalStore Journals { get; } = Substitute.For<ILedgerJournalStore>();
        public ISecurityReferenceLookup Securities { get; } = Substitute.For<ISecurityReferenceLookup>();
        public IFundProfileTenancyRegistry Tenancy { get; } = Substitute.For<IFundProfileTenancyRegistry>();
        public IAccountQueryService Accounts { get; } = Substitute.For<IAccountQueryService>();

        public Task<BookReceiptSourceSnapshotDto> Load(IBookReceiptEvidenceSource source)
            => source.LoadAsync(new(new("tenant", "company", BookId), AsOf), _expectations);

        public static SeededBook Create(int seed)
        {
            var book = new SeededBook(seed);
            book.Populate(seed);
            return book;
        }

        private Guid NextGuid()
        {
            Span<byte> bytes = stackalloc byte[16];
            _random.NextBytes(bytes);
            return new Guid(bytes);
        }

        private void Populate(int seed)
        {
            var opened = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
            Journals.GetLedgerBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(BookId, FundId.ToString("D"),
                FundId, FundStructureNodeKindDto.Fund, "Book", "USD", opened, opened));
            Journals.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).Returns([new LedgerAccountingPeriod(
                PeriodId, BookId, 2026, 11, "November", new(2026, 11, 1), new(2026, 11, 30), "Open", opened, null, 1)]);
            Journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(_ => _ledger);
            Tenancy.ResolveAsync(FundId.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(FundId.ToString("D"), "tenant", "company"));
            Reconciliation.ListStatementRunsAsync(Arg.Any<ReconciliationBreakQueueScope>(), Arg.Any<CancellationToken>()).Returns(_ => _runs);
            Securities.GetByCanonicalAsync(Arg.Any<SecurityReferenceLookupRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var symbol = call.Arg<SecurityReferenceLookupRequest>().Symbol ?? string.Empty;
                    return symbol.StartsWith("BOND", StringComparison.Ordinal)
                        ? new WorkstationSecurityReference(_securities[symbol[^1] - '0'], symbol, "Bond", "USD", SecurityStatusDto.Active, symbol)
                        : null;
                });
            var account = new AccountSummaryDto(AccountId, AccountTypeDto.Custody, null, FundId, null, null, "account", "Custodian",
                "USD", "provider", true, opened, null, null, null, null, null);
            Accounts.GetFundAccountsAsync(FundId, Arg.Any<CancellationToken>()).Returns(new FundAccountsDto(FundId, [account], [], [], []));

            var matched = new List<LedgerJournalEntryRecord>();
            var days = 3 + _random.Next(6);
            for (var day = 0; day < days; day++)
            {
                var date = AsOf.AddDays(day - days + 1);
                var runId = $"run-{day:D2}";
                var rows = new List<CanonicalStatementRow>();
                var groups = new List<StatementRunMatchGroupRecord>();
                var groupCount = 2 + _random.Next(6);
                for (var g = 0; g < groupCount; g++)
                {
                    var security = _random.Next(_securities.Length);
                    var amount = 50m + _random.Next(400) + _random.Next(4) * 0.25m;
                    var groupRows = new List<CanonicalStatementRow>();
                    var journalRefs = new List<string>();
                    var projection = NextGuid();
                    var obligation = $"obligation-{day}-{g}";
                    CanonicalStatementRow NewRow(decimal cash, string? payment = null) => new(runId, rows.Count + groupRows.Count + 1,
                        "provider-account", $"BOND{security}", 0m, 0m, cash, _random.Next(5) == 0 ? "coupon" : "interest", date,
                        $"row-{runId}-{rows.Count + groupRows.Count}")
                    {
                        Currency = "USD",
                        ExternalTransactionId = payment ?? $"payment-{seed}-{day}-{g}-{groupRows.Count}",
                        // Explicit provider identities: an accepted projection, an unknown projection, or the obligation key.
                        ProjectedCashFlowId = _random.Next(8) switch { 0 => projection, 1 => NextGuid(), _ => null },
                        ObligationKey = _random.Next(12) == 0 ? obligation : null
                    };

                    switch (_random.Next(10))
                    {
                        case 0: // Two receipts, one journal.
                            groupRows.Add(NewRow(amount));
                            groupRows.Add(NewRow(amount + 10m));
                            journalRefs.Add(Ref(AddJournal(matched, date, 2 * amount + 10m)));
                            break;
                        case 1: // One receipt, two journals.
                            groupRows.Add(NewRow(amount));
                            journalRefs.Add(Ref(AddJournal(matched, date, amount - 20m)));
                            journalRefs.Add(Ref(AddJournal(matched, date, 20m)));
                            break;
                        case 2: // Journal cash disagrees with the receipt.
                            groupRows.Add(NewRow(amount));
                            journalRefs.Add(Ref(AddJournal(matched, date, amount + 1m)));
                            break;
                        case 3: // The matched journal is not in the book.
                            groupRows.Add(NewRow(amount));
                            journalRefs.Add($"internal:journal:{NextGuid():D}");
                            break;
                        case 4 when matched.Count > 0: // An earlier journal reused by a new payment (overallocation or reimport).
                            var reused = matched[_random.Next(matched.Count)];
                            var reusedCash = reused.Entry.Lines.Where(static l => l.Account.Name == "Cash").Sum(static l => l.Debit - l.Credit);
                            groupRows.Add(NewRow(reusedCash, _random.Next(2) == 0 ? null : $"reimport-{reused.Entry.JournalEntryId:N}"));
                            journalRefs.Add(Ref(reused));
                            break;
                        case 5: // Two receipts, two journals: ambiguous membership.
                            groupRows.Add(NewRow(amount));
                            groupRows.Add(NewRow(amount));
                            journalRefs.Add(Ref(AddJournal(matched, date, amount)));
                            journalRefs.Add(Ref(AddJournal(matched, date, amount)));
                            break;
                        case 6: // Foreign-currency and foreign-account cash lines beside the matched cash.
                            groupRows.Add(NewRow(amount));
                            journalRefs.Add(Ref(AddJournal(matched, date, amount, extraForeignLines: true)));
                            break;
                        case 7: // A malformed internal reference beside a valid one.
                            groupRows.Add(NewRow(amount));
                            journalRefs.Add("internal:journal:not-a-guid");
                            journalRefs.Add("internal:trade:unrelated");
                            journalRefs.Add(Ref(AddJournal(matched, date, amount)));
                            break;
                        default:
                            groupRows.Add(NewRow(amount));
                            journalRefs.Add(Ref(AddJournal(matched, date, amount)));
                            break;
                    }

                    if (_random.Next(4) == 0)
                        _expectations.Add(new($"obligation-{day}-{g}-a", NextGuid(), _securities[security], "Bond", "Interest", date, "USD", 1m,
                            amount / 2m, NextGuid(), "terms", NextGuid(), NextGuid(), [], []));
                    _expectations.Add(new(obligation, NextGuid(), _securities[security], "Bond",
                        _random.Next(6) == 0 ? "Coupon" : "Interest", date, "USD", 1m,
                        _random.Next(4) == 0 ? amount / 2m : amount, NextGuid(), "terms", NextGuid(), projection, [], []));
                    groups.Add(new StatementRunMatchGroupRecord($"match-{runId}-{g}", "Transaction", "Exact", ["exact"],
                        groupRows.Select(r => $"{runId}:{r.SourceRowNumber}").ToArray(), journalRefs, 1m));
                    rows.AddRange(groupRows);
                }
                AddRun(runId, date, rows, groups);
            }

            // Reversals by tag and by an approved governed inverse, plus unrelated book activity.
            foreach (var journal in matched.Where(_ => _random.Next(6) == 0).ToArray())
            {
                if (_random.Next(2) == 0)
                    _ledger.Add(journal with
                    {
                        Entry = LedgerJournalReversal.Reverse(journal.Entry, NextGuid(), journal.Entry.Timestamp.AddHours(1)),
                        GlobalSequence = ++_sequence
                    });
                else
                    _ledger.Add(GovernedInverse(journal));
            }
            for (var i = 0; i < 20; i++)
                AddJournal(null, AsOf.AddDays(-_random.Next(15)), 10m + i, extraForeignLines: _random.Next(3) == 0);
            // A repeated journal id makes the reversal lookup unreadable in both implementations.
            if (seed % 9 == 0 && matched.Count > 0)
                _ledger.Add(matched[0] with { GlobalSequence = ++_sequence });
            Shuffle(_ledger);
        }

        private static string Ref(LedgerJournalEntryRecord journal) => $"internal:journal:{journal.Entry.JournalEntryId:D}";

        private LedgerJournalEntryRecord AddJournal(List<LedgerJournalEntryRecord>? matched, DateOnly date, decimal amount,
            bool extraForeignLines = false)
        {
            var id = NextGuid();
            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var cash = new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: AccountId.ToString("D"));
            var lines = new List<LedgerEntry>
            {
                new(NextGuid(), id, at, cash, amount, 0m, "Interest receipt"),
                new(NextGuid(), id, at, new LedgerAccount("Interest Income", LedgerAccountType.Revenue), 0m, amount, "Interest receipt")
            };
            if (extraForeignLines)
            {
                var fx = 7m + _random.Next(20);
                lines.Add(new(NextGuid(), id, at, new LedgerAccount("Cash (EUR)", LedgerAccountType.Asset, "EUR",
                    FinancialAccountId: AccountId.ToString("D")), fx, 0m, "Interest receipt", currency: new LedgerEntryCurrency("EUR", "USD", fx, 0m, 1m)));
                lines.Add(new(NextGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: "elsewhere"),
                    3m, 0m, "Interest receipt"));
                lines.Add(new(NextGuid(), id, at, new LedgerAccount("FX Clearing", LedgerAccountType.Liability), 0m, fx + 3m, "Interest receipt"));
            }
            var entry = new JournalEntry(id, at, "Interest receipt", lines,
                new JournalEntryMetadata(ActivityType: "interest", SecurityId: _securities[_random.Next(_securities.Length)], EffectiveDate: date));
            var record = new LedgerJournalEntryRecord(entry, FundId, PeriodId, null, null, ++_sequence, at);
            _ledger.Add(record);
            matched?.Add(record);
            return record;
        }

        private LedgerJournalEntryRecord GovernedInverse(LedgerJournalEntryRecord original)
        {
            var id = NextGuid();
            var timestamp = original.Entry.Timestamp.AddHours(1);
            var lines = original.Entry.Lines.Reverse().Select(line => new LedgerEntry(NextGuid(), id, timestamp, line.Account,
                line.Credit, line.Debit, "Approved journal adjustment", line.Dimensions,
                line.Currency is { } currency ? new LedgerEntryCurrency(currency.TransactionCurrency, currency.FunctionalCurrency,
                    currency.TransactionCredit, currency.TransactionDebit, currency.FxRateToFunctional) : null)).ToArray();
            return original with
            {
                Entry = new JournalEntry(id, timestamp, "Approved journal adjustment", lines, original.Entry.Metadata),
                GlobalSequence = ++_sequence,
                CreatedAt = timestamp,
                SourceJournalEntryId = original.Entry.JournalEntryId,
                PostingKind = LedgerPostingKindDto.Adjustment,
                AdjustmentApproval = new("approved-inverse", LedgerAdjustmentApprovalStatusDto.Approved, "reviewer", timestamp,
                    "approved-reversal", GovernanceCaseId: "receipt-case")
            };
        }

        private void AddRun(string runId, DateOnly date, IReadOnlyList<CanonicalStatementRow> rows, IReadOnlyList<StatementRunMatchGroupRecord> groups)
        {
            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero);
            var import = new CanonicalStatementImport(runId, "provider", date, at, "retained.csv", Hash, rows.Count, rows.Count)
            {
                SourceInstitution = "provider",
                FundAccountId = AccountId.ToString("D"),
                ExternalAccountId = "provider-account",
                StatementPeriodStart = date,
                StatementPeriodEnd = date,
                AccountingScope = new StatementAccountingScope(FundId.ToString("D"), BookId, PeriodId, date),
                ExecutedMappingFingerprint = Hash
            };
            var canonical = new BrokerStatementImportResult(import, rows);
            var artifact = new StatementRunMatchArtifact(runId, runId, [], [], groups.Count)
            {
                MatchGroups = groups,
                SourceComparisonComplete = true,
                SourceComparisonMappingFingerprint = Hash,
                SourceComparisonPolicyFingerprint = Hash,
                SourceComparisonPopulationKinds = ["Transaction"]
            };
            _runs.Add(new(runId, runId, StatementRunStatus.Completed, at, at, 0, 0, rows.Count, 0));
            Reconciliation.GetStatementRunAuthorizationAsync(runId, Arg.Any<ReconciliationBreakQueueScope>(), Arg.Any<CancellationToken>())
                .Returns(new StatementReconciliationRunAuthorization(runId, AccountId, FundId.ToString("D"), BookId, PeriodId, date, date, date));
            Statements.GetImportAsync(runId, Arg.Any<CancellationToken>()).Returns(canonical);
            Matches.GetAsync(runId, Arg.Any<CancellationToken>()).Returns(artifact);
            Recovery.GetAsync(runId, Arg.Any<CancellationToken>()).Returns(new StatementRunRecoveryCheckpoint(
                StatementRunRecoveryCheckpoint.CurrentSchemaVersion, runId, runId, Hash, Hash,
                StatementRunRecoveryStage.Completed, StatementRunRecoveryStatus.Completed,
                new(StatementDurabilityHashing.Hash(canonical), canonical.Rows.Count),
                new(StatementDurabilityHashing.Hash(artifact), artifact.MatchCount), null, null, artifact.MatchCount,
                null, null, null, at, at));
        }

        private void Shuffle(List<LedgerJournalEntryRecord> items)
        {
            for (var i = items.Count - 1; i > 0; i--)
            {
                var j = _random.Next(i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
        }
    }
}
