using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.AssetOperations;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// The symbol profit-and-loss sheet of one general-ledger export (<see cref="GeneralLedgerSymbolPnlBuilder"/>):
/// every symbol has open lots, one retained disposal and an independently approved close price.
/// </summary>
[MemoryDiagnoser]
public class GeneralLedgerSymbolPnlBenchmarks
{
    private GeneralLedgerSymbolPnlWorkload _workload = null!;

    [Params(100, 400)]
    public int Symbols;

    [Params(5)]
    public int LotsPerSymbol;

    [GlobalSetup]
    public void Setup()
    {
        _workload = GeneralLedgerSymbolPnlWorkload.Create(Symbols, LotsPerSymbol);
        // Guard the workload: an unavailable row would return before the work being measured.
        var rows = Build();
        if (rows.Count != Symbols || rows.Any(static row => row.UnrealizedAvailability != "Available"
            || row.RealizedAvailability != "AvailableForRetainedDisposals"))
            throw new InvalidOperationException("Every symbol must have established realized and unrealized results: "
                + rows.Select(static row => row.RealizedReason + " " + row.UnrealizedReason).FirstOrDefault());
    }

    [Benchmark]
    public IReadOnlyList<GeneralLedgerSymbolPnlRow> Build()
        => GeneralLedgerSymbolPnlBuilder.Build(_workload.Book, _workload.Snapshot, _workload.Marks);
}

/// <summary>Seed-42 synthetic long USD equity book: 10-unit lots, and 2.5 units of each symbol's first lot sold.</summary>
public sealed record GeneralLedgerSymbolPnlWorkload(LedgerBookRecord Book, LedgerReportingSnapshot Snapshot, GeneralLedgerUnrealizedInputs Marks)
{
    public static GeneralLedgerSymbolPnlWorkload Create(int symbols, int lotsPerSymbol)
    {
        var random = new Random(42);
        Guid NewId()
        {
            var id = new byte[16];
            random.NextBytes(id);
            return new Guid(id);
        }

        var opened = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var evaluated = new DateTimeOffset(2026, 7, 31, 20, 0, 0, TimeSpan.Zero);
        var sold = new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookRecord(NewId(), "fund", NewId(), FundStructureNodeKindDto.Account, "Synthetic book", "USD", opened, opened);
        var accountId = book.FundStructureNodeId.ToString("D");
        var period = new LedgerAccountingPeriod(NewId(), book.LedgerBookId, 2026, 7, "July", new(2026, 7, 1), new(2026, 7, 31), "Open", opened, null, 1);
        var lots = new List<LedgerTaxLotRecord>();
        var journals = new List<LedgerJournalEntryRecord>();
        var disposals = new List<LedgerTaxLotDisposalHistoryRecord>();
        var prices = new List<SecurityClosePriceLineDto>();
        var securities = new List<SecurityDetailDto>();
        for (var index = 0; index < symbols; index++)
        {
            var symbol = $"SYM{index:D5}";
            var (securityId, positionId) = (NewId(), NewId());
            var account = new LedgerAccount("Investments", LedgerAccountType.Asset, symbol);
            for (var lotIndex = 0; lotIndex < lotsPerSymbol; lotIndex++)
            {
                var id = NewId();
                var unitCost = random.Next(1_000, 50_000) / 100m;
                var acquired = new DateOnly(2026, 1, 1 + lotIndex % 28);
                var evidence = new RetainedEvidenceIdentityDto("acquisition:" + id, "evidence://acquisition/" + id, new string('a', 64),
                    "custodian", "retained-source", "Accepted", "reviewer", opened, acquired, 1, opened, "custodian", "OpenLotAcquisition", id.ToString("D"));
                var lot = new LedgerTaxLotRecord(id, book.LedgerBookId, account, $"lot-{index}-{lotIndex}", acquired, 10m, 10m, unitCost, "USD",
                    opened, opened, Version: 1, SecurityId: securityId, BookPositionId: positionId,
                    Acquisition: new(LotQuantityBasis.Units, "USD", "USD", 1m, 10m * unitCost, 10m * unitCost, acquired, null, [evidence]));
                if (lotIndex == 0)
                {
                    var basis = 2.5m * unitCost;
                    var journalId = NewId();
                    var dimensions = new LedgerLineDimensionSet(InstrumentId: securityId) { PositionId = positionId };
                    var journal = new JournalEntry(journalId, sold, "Disposal",
                    [
                        new(NewId(), journalId, sold, LedgerAccounts.Cash, basis + 50m, 0m, "Disposal", dimensions),
                        new(NewId(), journalId, sold, account, 0m, basis, "Disposal", dimensions),
                        new(NewId(), journalId, sold, LedgerAccounts.RealizedGain, 0m, 50m, "Disposal", dimensions)
                    ]);
                    journals.Add(new(journal, NewId(), period.PeriodId, null, null, index + 1, sold));
                    disposals.Add(new(NewId(), journalId, account, LedgerTaxLotReliefMethod.Fifo,
                        [new(lot.LotId, acquired, acquired, 2.5m, unitCost, basis)], [], 0m, [lot.ToOpenLot()]));
                    lot = lot with { OpenQuantity = 7.5m };
                }
                lots.Add(lot);
            }

            var price = random.Next(1_000, 50_000) / 100m;
            var hierarchy = new SecurityPricingHierarchyDto(securityId, accountId, [new(1, "source", "Synthetic source", 1)], evaluated.AddDays(-1), "reviewer");
            prices.Add(new(securityId, new SecurityPriceGoldenCopyDto(securityId, price, SecurityPriceKind.MarketGoldenCopy, "source", evaluated, false, 0, [],
                SecurityPriceUnit.CurrencyPerUnit, evaluated, hierarchy.AsOf, evaluated, NewId(), hierarchy),
                [new("source", price, evaluated, SecurityPriceUnit.CurrencyPerUnit)], null, price, SecurityPriceUnit.CurrencyPerUnit));
            securities.Add(new(securityId, "Equity", SecurityStatusDto.Active, "Synthetic equity", "USD", JsonSerializer.SerializeToElement(new { }),
                JsonSerializer.SerializeToElement(new { }), [], [], 1, evaluated.AddYears(-1), null));
        }

        var close = new SecurityClosePriceSnapshotDto(NewId(), accountId, book.LedgerBookId.ToString("D"), period.EndDate, 1, null, null,
            evaluated, evaluated, 1m, "preparer", evaluated, prices, []);
        var approval = new SecurityClosePriceApprovalDto(close.SnapshotId, SecurityClosePriceEvidence.Digest(close), "checker", "Reviewed", evaluated.AddHours(1));
        return new(book, new(journals, disposals, period) { OpenPositions = new(period.EndDate, lots, []) },
            new(new(close, approval), securities));
    }
}
