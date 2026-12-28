using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed class GeneralLedgerSymbolPnlTests
{
    [Fact]
    public void GoldenCase_RealizedDisposalAndApprovedUnrealizedReconcileToIndependentArithmetic()
    {
        var (book, snapshot, marks) = CreateGoldenCase();
        var row = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks).Should().ContainSingle().Which;
        // Sold 2.5 units: proceeds 350 less retained basis 300 = 50.
        row.RealizedAvailability.Should().Be("AvailableForRetainedDisposals");
        decimal.Parse(row.Proceeds!).Should().Be(350m);
        decimal.Parse(row.CostBasis!).Should().Be(300m);
        decimal.Parse(row.BookRealizedGainLoss!).Should().Be(50m);
        // Remaining 7.5 units: approved 125 per unit less historical basis 900 = 37.5.
        row.UnrealizedAvailability.Should().Be("Available");
        decimal.Parse(row.UnrealizedGainLoss!).Should().Be(37.5m);
    }

    [Theory]
    [InlineData("USD", true)]
    [InlineData("EUR", false)]
    public void AnApprovedMarkStatedInAnotherCurrency_WithholdsUnrealized(string quoteCurrency, bool available)
    {
        var (book, snapshot, marks) = CreateGoldenCase();
        var close = marks.ClosePrices.Snapshot;
        var line = close.Lines[0];
        close = close with
        {
            Lines = [line with
            {
                Selection = line.Selection! with { QuoteCurrency = quoteCurrency },
                Observations = [line.Observations[0] with { QuoteCurrency = quoteCurrency }]
            }]
        };
        marks = marks with
        {
            ClosePrices = new(close, marks.ClosePrices.Approval! with { SnapshotSha256 = SecurityClosePriceEvidence.Digest(close) })
        };

        var row = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks).Should().ContainSingle().Which;

        row.UnrealizedAvailability.Should().Be(available ? "Available" : "Unavailable");
        if (available)
            decimal.Parse(row.UnrealizedGainLoss!).Should().Be(37.5m);
        else
            row.UnrealizedGainLoss.Should().BeNull();
    }

    [Fact]
    public void MissingOrUnapprovedMarksAndIncompleteBasisNeverBecomeZeroUnrealized()
    {
        var (book, snapshot, marks) = CreateGoldenCase();
        var missing = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot);
        var unapproved = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot,
            marks with { ClosePrices = marks.ClosePrices with { Approval = null } });
        var badBasis = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot with
        {
            OpenPositions = snapshot.OpenPositions! with { Blockers = ["Missing historical basis"] }
        }, marks);
        foreach (var row in new[] { missing.Single(), unapproved.Single(), badBasis.Single() })
        {
            row.UnrealizedAvailability.Should().Be("Unavailable");
            row.UnrealizedGainLoss.Should().BeNull();
            row.UnrealizedReason.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void MissingCanonicalDisposalEvidenceIsUnavailableRatherThanZeroRealized()
    {
        var (book, snapshot, marks) = CreateGoldenCase();
        var missing = snapshot with
        {
            TaxLotDisposalHistory = [snapshot.TaxLotDisposalHistory[0] with { CanonicalLots = null }]
        };
        var row = GeneralLedgerSymbolPnlBuilder.Build(book, missing, marks).Single();
        row.RealizedAvailability.Should().Be("MissingEvidence");
        row.BookRealizedGainLoss.Should().BeNull();
        row.CostBasis.Should().BeNull();
        row.UnrealizedGainLoss.Should().NotBeNull();
    }

    [Fact]
    public void EmptyCanonicalPopulationDoesNotTurnNonzeroJournalSecuritiesIntoZeroUnrealized()
    {
        var (book, snapshot, marks) = CreateGoldenCase();
        var missing = snapshot with { OpenPositions = snapshot.OpenPositions! with { Lots = [] } };
        var row = GeneralLedgerSymbolPnlBuilder.Build(book, missing, marks).Single();
        row.UnrealizedAvailability.Should().Be("Unavailable");
        row.UnrealizedGainLoss.Should().BeNull();
        row.UnrealizedReason.Should().Contain("No captured canonical open lot");
    }

    [Fact]
    public void RetainedCanonicalClosureCanEstablishZeroUnrealized()
    {
        var (book, snapshot, marks) = CreateGoldenCase();
        var closedLot = snapshot.OpenPositions!.Lots[0] with { OpenQuantity = 0m };
        var closed = snapshot with { OpenPositions = snapshot.OpenPositions with { Lots = [], ClosedLots = [closedLot] } };
        var row = GeneralLedgerSymbolPnlBuilder.Build(book, closed, marks).Single();
        row.UnrealizedAvailability.Should().Be("Available");
        row.UnrealizedGainLoss.Should().Be("0");
        row.UnrealizedReason.Should().Contain("establish closure");
    }

    [Fact]
    public void ChangedMarkEvidenceChangesBoundExportSnapshot()
    {
        var (book, snapshot, marks) = CreateGoldenCase();
        var first = GeneralLedgerExportBuilder.BuildDataset(book, snapshot, marks);
        var changed = GeneralLedgerExportBuilder.BuildDataset(book, snapshot, marks with
        {
            Securities = [marks.Securities[0] with { Version = marks.Securities[0].Version + 1 }]
        });
        first.SnapshotSha256.Should().NotBe(changed.SnapshotSha256);
    }

    [Fact]
    public void EachSymbolKeepsItsOwnLotsDisposalsAndMarkWhenOneExportHoldsMany()
    {
        var (book, snapshot, marks) = CreateBook(3);
        // Lots can spell a symbol differently from the journal line; case is ignored.
        snapshot = snapshot with
        {
            OpenPositions = snapshot.OpenPositions! with
            {
                Lots = [.. snapshot.OpenPositions.Lots.Select(lot => lot with { Account = lot.Account with { Symbol = lot.Account.Symbol!.ToLowerInvariant() } })]
            }
        };

        var rows = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks);

        rows.Select(row => row.Symbol).Should().Equal("SYM0", "SYM1", "SYM2");
        rows.Should().OnlyContain(row => row.RealizedAvailability == "AvailableForRetainedDisposals" && row.UnrealizedAvailability == "Available");
        rows.Select(row => decimal.Parse(row.BookRealizedGainLoss!)).Should().OnlyContain(gain => gain == 50m);
        rows.SelectMany(row => row.DisposalJournalIds).Should().Equal(snapshot.Journals.Select(record => record.Entry.JournalEntryId));
        // 7.5 units left on a basis of 900, marked at 121, 122 and 123.
        rows.Select(row => decimal.Parse(row.UnrealizedGainLoss!)).Should().Equal(7.5m, 15m, 22.5m);
    }

    [Fact]
    public void OneSymbolHeldInSeveralAccountsKeepsEachAccountSeparate()
    {
        var (book, snapshot, marks) = CreateBook(3, index => ("SAME", new[] { null, "acct-a", "acct-b" }[index]));

        var rows = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks);

        rows.Select(row => (row.Symbol, row.FinancialAccountId)).Should().Equal(("SAME", null), ("SAME", "ACCT-A"), ("SAME", "ACCT-B"));
        rows.Select(row => decimal.Parse(row.UnrealizedGainLoss!)).Should().Equal(7.5m, 15m, 22.5m);
        rows.Select(row => row.DisposalJournalIds.Single()).Should().Equal(snapshot.TaxLotDisposalHistory.Select(item => item.JournalEntryId));
    }

    [Fact]
    public void OneInvalidApprovalWithholdsUnrealizedForEverySymbol()
    {
        var (book, snapshot, marks) = CreateBook(3);
        var close = marks.ClosePrices;
        // The digest covers every line, so a changed price for one symbol leaves none approved.
        var tampered = marks with
        {
            ClosePrices = close with { Approval = close.Approval! with { SnapshotSha256 = new string('0', 64) } }
        };

        var rows = GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, tampered);

        rows.Should().HaveCount(3).And.OnlyContain(row => row.UnrealizedAvailability == "Unavailable" && row.UnrealizedGainLoss == null
            && row.UnrealizedReason.Contains("independent approval evidence is invalid"));
        // The next export with a valid approval is checked again, not answered from this one.
        GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks).Should().OnlyContain(row => row.UnrealizedAvailability == "Available");
    }

    [Fact]
    public void RepeatedSecurityIdentityIsStillRefused()
    {
        var (book, snapshot, marks) = CreateBook(2);
        var act = () => GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks with { Securities = [.. marks.Securities, marks.Securities[0]] });
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void AllocationPerSymbolDoesNotGrowWithTheNumberOfSymbols()
    {
        static long PerSymbol(int symbols)
        {
            var (book, snapshot, marks) = CreateBook(symbols);
            GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks);
            var before = GC.GetAllocatedBytesForCurrentThread();
            GeneralLedgerSymbolPnlBuilder.Build(book, snapshot, marks);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / symbols;
        }

        // Checking the price approval once per symbol made this grow about eightfold.
        PerSymbol(160).Should().BeLessThan(PerSymbol(20) * 2);
    }

    private static LedgerTaxLotRecord UsdLot()
    {
        var lot = CanonicalOpenLotConsumerTests.DurableLot(1);
        return lot with
        {
            Acquisition = lot.Acquisition! with
            {
                AcquisitionCurrency = "USD",
                AcquisitionFxRateToFunctional = 1m,
                TransactionCostBasis = lot.Acquisition.FunctionalCostBasis
            }
        };
    }

    /// <summary>The golden case repeated for several symbols, marked at 121, 122 and so on.</summary>
    private static (LedgerBookRecord Book, LedgerReportingSnapshot Snapshot, GeneralLedgerUnrealizedInputs Marks) CreateBook(int symbols,
        Func<int, (string Symbol, string? Account)>? account = null)
    {
        var (book, snapshot, _) = CreateGoldenCase();
        var lots = new List<LedgerTaxLotRecord>();
        var journals = new List<LedgerJournalEntryRecord>();
        var disposals = new List<LedgerTaxLotDisposalHistoryRecord>();
        var marks = new List<GeneralLedgerUnrealizedInputs>();
        for (var index = 0; index < symbols; index++)
        {
            var (symbol, financialAccount) = account?.Invoke(index) ?? ($"SYM{index}", null);
            var lot = UsdLot();
            lot = lot with { SecurityId = Guid.NewGuid(), Account = lot.Account with { Symbol = symbol, FinancialAccountId = financialAccount } };
            var journal = CanonicalOpenLotConsumerTests.DisposalJournal(lot);
            journals.Add(snapshot.Journals[0] with { Entry = journal, GlobalSequence = index + 2 });
            disposals.Add(CanonicalOpenLotConsumerTests.History(lot, journal, lot.ToOpenLot()));
            lots.Add(lot with { OpenQuantity = 7.5m });
            marks.Add(CreateApprovedMarks(book, lot, snapshot.Period!.EndDate, 121m + index));
        }
        var close = marks[0].ClosePrices.Snapshot with { Lines = [.. marks.SelectMany(mark => mark.ClosePrices.Snapshot.Lines)] };
        var approval = marks[0].ClosePrices.Approval! with { SnapshotSha256 = SecurityClosePriceEvidence.Digest(close) };
        return (book, new(journals, disposals, snapshot.Period) { OpenPositions = new(snapshot.Period!.EndDate, lots, []) },
            new(new(close, approval), [.. marks.SelectMany(mark => mark.Securities)]));
    }

    internal static (LedgerBookRecord Book, LedgerReportingSnapshot Snapshot, GeneralLedgerUnrealizedInputs Marks) CreateGoldenCase()
    {
        var (baseBook, baseSnapshot) = GeneralLedgerExportTestData.Create();
        var lot = UsdLot();
        var book = baseBook with { LedgerBookId = lot.LedgerBookId };
        var period = baseSnapshot.Period! with
        {
            LedgerBookId = book.LedgerBookId,
            PeriodNo = 7,
            StartDate = new(2026, 7, 1),
            EndDate = new(2026, 7, 31)
        };
        var journal = CanonicalOpenLotConsumerTests.DisposalJournal(lot);
        var disposal = CanonicalOpenLotConsumerTests.History(lot, journal, lot.ToOpenLot());
        var snapshot = new LedgerReportingSnapshot([new(journal, Guid.NewGuid(), period.PeriodId, null, null, 2, journal.Timestamp)],
            [disposal], period)
        {
            OpenPositions = new(period.EndDate, [lot with { OpenQuantity = 7.5m }], [])
        };
        return (book, snapshot, CreateApprovedMarks(book, lot, period.EndDate, 125m));
    }

    internal static GeneralLedgerUnrealizedInputs CreateApprovedMarks(LedgerBookRecord book, LedgerTaxLotRecord lot,
        DateOnly valuationDate, decimal closePrice)
    {
        var evaluated = new DateTimeOffset(valuationDate.ToDateTime(new TimeOnly(20, 0)), TimeSpan.Zero);
        var account = book.FundStructureNodeId.ToString("D");
        var hierarchy = new SecurityPricingHierarchyDto(lot.SecurityId, account,
            [new(1, "synthetic-source", "Synthetic source", 1)], evaluated.AddDays(-1), "reviewer");
        var selection = new SecurityPriceGoldenCopyDto(lot.SecurityId, closePrice, SecurityPriceKind.MarketGoldenCopy,
            "synthetic-source", evaluated, false, 0, [], SecurityPriceUnit.CurrencyPerUnit,
            evaluated, hierarchy.AsOf, evaluated, Guid.NewGuid(), hierarchy);
        var close = new SecurityClosePriceSnapshotDto(Guid.NewGuid(), account, book.LedgerBookId.ToString("D"),
            valuationDate, 1, null, null, evaluated, evaluated, 1m, "preparer", evaluated,
            [new(lot.SecurityId, selection, [new("synthetic-source", closePrice, evaluated, SecurityPriceUnit.CurrencyPerUnit)],
                null, closePrice, SecurityPriceUnit.CurrencyPerUnit)], []);
        var approved = new SecurityClosePriceSetDto(close, new(close.SnapshotId, SecurityClosePriceEvidence.Digest(close),
            "independent-checker", "Reviewed synthetic mark", evaluated.AddHours(1)));
        var detail = new SecurityDetailDto(lot.SecurityId, "Equity", SecurityStatusDto.Active, "Synthetic equity", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), [], [], 1, evaluated.AddYears(-1), null);
        return new(approved, [detail]);
    }
}
