using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.FinancialOperations.FileExchange;

namespace Meridian.Tests.Application.Subscriptions;

/// <summary>
/// Spreadsheet workbook (<c>.xlsx</c>) interchange for the holdings-snapshot and account-activity
/// exchanges. Source workbooks are assembled here from raw sheet XML, the way a spreadsheet tool
/// stores them (shared strings, date serials, binary floating-point literals, formulas), and never
/// by the production writer. Expected values are worked out by hand in the comments.
/// </summary>
public sealed class ExchangeWorkbookTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string ActivityHeader = "schema_version,activity_type,account_id,trade_date,settlement_date,instrument_id_type,instrument_id,quantity,price,gross_amount,fees,net_cash_amount,currency,source_transaction_id,source_revision";
    private const string HoldingsHeader = "schema_version,record_type,account_id,as_of_date,instrument_id_type,instrument_id,asset_class,quantity,currency,cost_basis_per_unit,market_value,amount,source_record_id";

    // 1900 date system: 2025-01-01 is serial 45658, so 2026-01-01 is 46023 (2025 has 365 days) and
    // 2026-12-02, the 336th day of 2026, is 46023 + 335 = 46358. 2026-12-04 is 46360.
    private const string TradeSerial = "46358";
    private const string SettleSerial = "46360";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-exchange-workbook-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ExcelAuthoredActivityWorkbook_StagesExactlyLikeTheEquivalentCsv()
    {
        // Fixture A as a spreadsheet tool stores it: text in shared strings, dates as serials with a
        // built-in date format (numFmtId 14 → style 1), the typed 1000.10 stored as the literal 1000.1,
        // and a numeric-looking transaction identity kept as text so its leading zeros survive.
        var workbook = Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("buy"), S("ACCT-001"), D(TradeSerial), D(SettleSerial), S("TICKER"), S("EXAMPLE"),
                N("100"), N("10"), N("1000.1"), N("5"), N("-1005.1"), S("USD"), S("000123"), N("1")));
        var csv = Csv(ActivityHeader, "1,buy,ACCT-001,2026-12-02,2026-12-04,TICKER,EXAMPLE,100,10,1000.1,5,-1005.1,USD,000123,1");

        var fromWorkbook = StageActivity(workbook);
        var fromCsv = StageActivity(csv);

        fromWorkbook.Status.Should().Be(ActivityStageStatus.Ready);
        var row = fromWorkbook.Rows.Should().ContainSingle().Subject;
        row.TradeDate.Should().Be(new DateOnly(2026, 12, 2));
        row.SettlementDate.Should().Be(new DateOnly(2026, 12, 4));
        row.SourceTransactionId.Should().Be("000123", "a text cell keeps the identity's leading zeros");
        (row.Quantity, row.GrossAmount, row.Fees, row.NetCashAmount).Should().Be((100m, 1000.1m, 5m, -1005.1m));
        row.Should().BeEquivalentTo(fromCsv.Rows.Single(), options => options.Excluding(r => r.SourceValues));
        fromWorkbook.ControlTotals.Should().BeEquivalentTo(fromCsv.ControlTotals);
        fromWorkbook.Diagnostics.Should().ContainSingle(d => d.Code == "WorkbookSource" && d.Severity == HoldingsDiagnosticSeverity.Warning)
            .Which.Message.Should().Contain("'data'");
    }

    [Fact]
    public void FormulaCells_AreRefusedWithTheirCachedResultAndOnlyTheirRowIsExcluded()
    {
        // Row 3's net cash is a formula whose cached result (-1005) happens to be right. It is still
        // refused: a cached result is not evidence of what the source system recorded.
        var workbook = Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("buy"), S("ACCT-001"), D(TradeSerial), Empty(), S("TICKER"), S("EXAMPLE"),
                N("100"), N("10"), N("1000"), N("5"), N("-1005"), S("USD"), S("T-1"), N("1")),
            Row(3, S("1"), S("buy"), S("ACCT-001"), D(TradeSerial), Empty(), S("TICKER"), S("OTHER"),
                N("100"), N("10"), N("1000"), N("5"), F("-(J3+K3)", "-1005"), S("USD"), S("T-2"), N("1")));

        var stage = StageActivity(workbook);

        stage.Status.Should().Be(ActivityStageStatus.ReadyWithExclusions);
        stage.Rows.Select(r => (r.SourceTransactionId, r.Disposition)).Should().Equal(
            ("T-1", ActivityRowDisposition.Accepted), (null, ActivityRowDisposition.Rejected));
        stage.Diagnostics.Should().ContainSingle(d => d.RowNumber == 3 && d.Code == "FormulaCell")
            .Which.Field.Should().Be("net_cash_amount");
        var rejections = AccountActivityCsvWriter.Rejections(stage);
        rejections.Should().Contain("'=-(J3+K3)", "the refused formula is evidence, neutralized so it cannot run in a spreadsheet");
        stage.ControlTotals.Currencies.Single().NetCash.Should().Be(-1005m, "only the accepted row counts");
    }

    [Fact]
    public void BinaryFloatingPointArtefactsAndTruncatedIdentifiers_AreRefusedNeverRounded()
    {
        // 0.1 + 0.2 typed as a formula result and pasted as a value is stored as 0.30000000000000004 (17
        // significant digits). An 18-digit account number typed as a number keeps only 15 digits.
        var workbook = Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("fee"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), N("0.30000000000000004"), Empty(), N("-0.3"), S("USD"), S("F-1"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), N("1.23456789012346E+17"), N("1")),
            Row(4, S("1"), S("deposit"), S("ACCT-001"), D("46358.5"), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-2"), N("1")),
            Row(5, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("25"), S("USD"), S("D-3"), N("1")));

        var stage = StageActivity(workbook);

        stage.Diagnostics.Should().Contain(d => d.RowNumber == 2 && d.Code == "InexactNumber" && d.Field == "gross_amount");
        stage.Diagnostics.Should().Contain(d => d.RowNumber == 3 && d.Code == "NumberBeyondSpreadsheetPrecision" && d.Field == "source_transaction_id");
        stage.Diagnostics.Should().Contain(d => d.RowNumber == 4 && d.Code == "DateTimeCell" && d.Field == "trade_date");
        stage.Rows.Where(r => r.Disposition == ActivityRowDisposition.Accepted).Select(r => (r.SourceTransactionId, r.NetCashAmount))
            .Should().Equal(("D-3", 25m));
    }

    [Fact]
    public void Date1904Workbooks_AndCustomDateFormats_ResolveToTheSameCalendarDate()
    {
        // The 1904 system counts from 1904-01-01, 1462 days after the 1900 system's day 0, so
        // 2026-12-02 is 46358 - 1462 = 44896. Style 2 uses the custom format "dd.mm.yyyy".
        var workbook = Build(Header(ActivityColumns), [Row(2, S("1"), S("deposit"), S("ACCT-001"), Cell("44896", style: 2), Empty(), Empty(), Empty(),
            Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("1"))], date1904: true);

        var stage = StageActivity(workbook);

        stage.Rows.Single().TradeDate.Should().Be(new DateOnly(2026, 12, 2));
        ExchangeWorkbookReader.IsDateFormatCode("dd.mm.yyyy").Should().BeTrue();
        ExchangeWorkbookReader.IsDateFormatCode("#,##0.00\" days\"").Should().BeFalse("quoted text is not a format token");
        ExchangeWorkbookReader.IsDateFormatCode("[Red]0.00").Should().BeFalse();
        ExchangeWorkbookReader.IsDateFormatCode("mmm").Should().BeTrue("a month-name format displays a date");
        ExchangeWorkbookReader.SignificantDigits("1.23456789012346E+17").Should().Be(15);
        ExchangeWorkbookReader.SignificantDigits("-1005.10").Should().Be(5);
    }

    [Fact]
    public async Task ActivityRegister_RoundTripsThroughAnEditableWorkbook_AndASpreadsheetCorrectionIsARevision()
    {
        var service = ActivityService(out _);
        // Fixture C, native currencies: a USD buy and a EUR deposit. Never summed across currencies.
        var original = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "a.csv", Stream(Csv(ActivityHeader,
            "1,buy,ACCT-001,2026-12-02,2026-12-04,TICKER,EXAMPLE,100,10,1000.10,5.00,-1005.10,USD,000123,1",
            "1,deposit,ACCT-001,2026-12-03,,,,,,,,50.00,EUR,D-7,1")));
        await service.RetainAsync(original, new(original.StageHash), "operator-a");
        var register = await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001");
        var export = AccountActivityCsvWriter.FromRegister(register);

        var workbook = ExchangeWorkbookWriter.FromCanonicalCsv(export, AccountActivitySchema.WorkbookLayout);

        ExchangeWorkbookWriter.FromCanonicalCsv(export, AccountActivitySchema.WorkbookLayout).Should().Equal(workbook, "exports are deterministic");
        var sheet = Part(workbook, "xl/worksheets/sheet1.xml");
        sheet.Should().Contain("<v>1000.10</v>", "the stored literal is the canonical decimal, scale included");
        sheet.Should().NotContain("<f>", "no cell is written as a formula");
        Part(workbook, "xl/worksheets/sheet3.xml").Should().Contain(export.ContentHash);

        var reimported = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "a.xlsx", new MemoryStream(workbook));
        reimported.Rows.Select(r => r.Classification).Should().AllBeEquivalentTo(ActivityRegisterClassification.Unchanged);
        var usd = reimported.Rows.Single(r => r.Currency == "USD");
        usd.GrossAmount!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture).Should().Be("1000.10");
        usd.SourceTransactionId.Should().Be("000123");
        usd.SettlementDate.Should().Be(new DateOnly(2026, 12, 4));
        reimported.ControlTotals.Currencies.Select(c => (c.Currency, c.NetCash)).Should().Equal(("EUR", 50m), ("USD", -1005.10m));

        // The operator corrects the commission in the spreadsheet (5.00 → 6.00, net -1005.10 → -1006.10)
        // and raises the revision. The edit is a correction of T-000123, not a new transaction.
        var edited = EditRow(workbook, 2, row => row.Replace("<v>5.00</v>", "<v>6.00</v>").Replace("<v>-1005.10</v>", "<v>-1006.10</v>")
            .Replace(">1</v></c></row>", ">2</v></c></row>"));
        var correction = await service.StageAsync(Tenant, Company, "operator-a", AccountActivitySchema.CanonicalProfileId, "a-edited.xlsx", new MemoryStream(edited));
        correction.Rows.Select(r => (r.SourceTransactionId, r.Classification)).Should().BeEquivalentTo(new[]
        {
            ("000123", (ActivityRegisterClassification?)ActivityRegisterClassification.Revision),
            ("D-7", (ActivityRegisterClassification?)ActivityRegisterClassification.Unchanged)
        });
        var receipt = await service.RetainAsync(correction, new(correction.StageHash), "operator-a");
        (receipt.NewTransactions, receipt.Revisions).Should().Be((0, 1));
        var after = await service.GetRegisterAsync(Tenant, Company, "meridian", "ACCT-001");
        after.Entries.Where(e => e.SourceTransactionId == "000123").Select(e => e.Row.NetCashAmount)
            .Should().Equal([-1005.10m, -1006.10m], "the original observation is kept beside its correction");
    }

    [Fact]
    public async Task HoldingsSnapshot_RoundTripsThroughAWorkbook_AndReconcilesWithTheSource()
    {
        var service = HoldingsService();
        // Fixture D: A 100, B 250 (unknown cost), USD 10,000 and EUR 2,000 cash.
        var source = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.csv", Stream(Csv(HoldingsHeader,
            "1,position,ACCT-001,2026-12-01,TICKER,AAA,equity,100,USD,12.50,,,",
            "1,position,ACCT-001,2026-12-01,TICKER,BBB,equity,250,USD,,,,",
            "1,cash,ACCT-001,2026-12-01,,,,,USD,,,10000.00,",
            "1,cash,ACCT-001,2026-12-01,,,,,EUR,,,2000.00,")));
        source.Status.Should().Be(HoldingsStageStatus.Ready);

        var workbook = ExchangeWorkbookWriter.FromCanonicalCsv(HoldingsSnapshotCsvWriter.FromStage(source), HoldingsSnapshotSchema.WorkbookLayout);
        var destination = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.xlsx", new MemoryStream(workbook));

        destination.Status.Should().Be(HoldingsStageStatus.Ready);
        destination.AsOfDate.Should().Be(new DateOnly(2026, 12, 1));
        destination.Rows.Single(r => r.InstrumentId == "BBB").CostBasisPerUnit.Should().BeNull("unknown cost stays unknown through the workbook");
        var report = await service.ReconcileAsync(Tenant, Company, source.StageId, destination.StageId, null);
        report.Status.Should().Be(HoldingsReconciliationStatus.NotComparable, "cost basis is unverifiable while one position's cost is unknown");
        report.QuantityBreaks.Should().BeEmpty();
        report.MonetaryBreaks.Should().ContainSingle("cash agrees in both native currencies; only the unverifiable cost line remains")
            .Which.Should().Match<HoldingsMonetaryBreak>(b => b.Currency == "USD" && b.Measure == "CostBasis" && b.Difference == null);
        report.MatchedInstruments.Should().Be(2);
    }

    [Fact]
    public void UntrustedArchives_AreRefusedBeforeAnyRowIsInterpreted()
    {
        // Not a workbook: a ZIP archive without xl/workbook.xml.
        var notWorkbook = Zip(("readme.txt", "hello"));
        Diagnose(notWorkbook).Should().Be("UnsupportedWorkbook");

        // A DTD (the vehicle for external-entity and entity-expansion attacks) is prohibited.
        var dtd = SheetOnly(Header(ActivityColumns)).Replace("<worksheet ", "<!DOCTYPE worksheet [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><worksheet ");
        Diagnose(Zip(PartsOf(dtd))).Should().Be("UnreadableWorkbook");

        // A buffered part that decompresses beyond the per-part limit is refused by counting real bytes.
        Diagnose(Padded("xl/sharedStrings.xml", "</sst>", 65)).Should().Be("WorkbookLimitExceeded");
    }

    [Fact]
    public void ProfileSchemaDrift_IsReportedForWorkbooksJustAsForCsv()
    {
        var columns = ActivityColumns.Where(c => c != "fees").ToArray();
        var stage = StageActivity(Xlsx(Header(columns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("1"))));

        stage.Status.Should().Be(ActivityStageStatus.Blocked);
        stage.Diagnostics.Should().Contain(d => d.Code == "MissingMappedColumn" && d.Field == "fees");
    }

    [Fact]
    public void FormattingOnlyHeaderCells_PastTheTableAreNotColumns()
    {
        // A styled but empty cell at P1 (three columns past the 15-column header) used to add three
        // unnamed duplicate columns and block an otherwise valid file.
        var header = Header(ActivityColumns).Concat([Empty(), Empty(), Empty(), new CellSpec("s=\"1\">")]).ToArray();
        var stage = StageActivity(Xlsx(header,
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("1"))));

        stage.Status.Should().Be(ActivityStageStatus.Ready);
        stage.SourceHeaders.Should().Equal(ActivityColumns);
    }

    [Fact]
    public void LiteralsThatDecimalParsingWouldRoundOrUnderflow_AreRefused()
    {
        // 1E-29 is below decimal's 28-digit scale: parsing yields 0, which must never become a zero balance.
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), N("1E-29"), S("USD"), S("D-1"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), N("1E-3"), S("USD"), S("D-2"), N("1"))));

        stage.Diagnostics.Should().Contain(d => d.RowNumber == 2 && d.Code == "InexactNumber" && d.Field == "net_cash_amount");
        stage.Rows.Single(r => r.Disposition == ActivityRowDisposition.Accepted).NetCashAmount.Should().Be(0.001m);
        ExchangeWorkbookReader.PreservesLiteral("1000.10", 1000.10m).Should().BeTrue();
        ExchangeWorkbookReader.PreservesLiteral("1E-29", 0m).Should().BeFalse();
    }

    [Fact]
    public async Task ValuesBeyondSpreadsheetPrecision_ExportAsTextAndReimportExactly()
    {
        // 1234567890123.456 has 16 significant digits: a spreadsheet number cell cannot hold it.
        var service = HoldingsService();
        var source = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.csv", Stream(Csv(HoldingsHeader,
            "1,cash,ACCT-001,2026-12-01,,,,,USD,,,1234567890123.456,",
            "1,cash,ACCT-001,2026-12-01,,,,,EUR,,,2000.00,")));

        var workbook = ExchangeWorkbookWriter.FromCanonicalCsv(HoldingsSnapshotCsvWriter.FromStage(source), HoldingsSnapshotSchema.WorkbookLayout);
        var sheet = Part(workbook, "xl/worksheets/sheet1.xml");
        sheet.Should().NotContain("<v>1234567890123.456</v>").And.Contain("<t xml:space=\"preserve\">1234567890123.456</t>");
        sheet.Should().Contain("<v>2000.00</v>", "exact values stay numeric");

        var reimported = await service.StageAsync(Tenant, Company, "operator-a", HoldingsSnapshotSchema.CanonicalProfileId, "h.xlsx", new MemoryStream(workbook));
        reimported.Status.Should().Be(HoldingsStageStatus.Ready);
        reimported.Rows.Single(r => r.Currency == "USD").Amount.Should().Be(1234567890123.456m);
    }

    [Fact]
    public void SparseWideWorksheets_AreBoundedByMaterializedCellsNotJustBytes()
    {
        // 1,024 header columns × 9,766 one-cell rows = 10,000,384 widened cells, just over the
        // 10,000,000 budget, from a worksheet of well under a megabyte.
        var header = Enumerable.Range(0, 1024).Select(i => S("c" + i)).ToArray();
        var rows = Enumerable.Range(2, 9_766).Select(n => Row(n, S("x"))).ToArray();

        Diagnose(Xlsx(header, rows)).Should().Be("WorkbookLimitExceeded");
    }

    [Fact]
    public void WorksheetsLargerThanTheBufferedPartLimit_AreStreamedAndRead()
    {
        // 65 MiB of whitespace inside sheetData: above the 64 MiB limit for buffered parts, below the
        // streamed worksheet limit, so a large but valid export (≈96 MB of XML for 200,000 rows) reimports.
        var header = Header(ActivityColumns);
        var sheet = SheetXml(header, [Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
            Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("1"))], out var strings);

        var stage = StageActivity(Padded("xl/worksheets/sheet1.xml", "</sheetData>", 65, PartsOf(sheet, strings)));

        stage.Status.Should().Be(ActivityStageStatus.Ready);
        stage.Rows.Single().NetCashAmount.Should().Be(10m);
    }

    [Fact]
    public void AVisibleChartSheetBeforeTheData_IsSkippedForTheFirstWorksheet()
    {
        var sheet = SheetXml(Header(ActivityColumns), [Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
            Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("1"))], out var strings);
        var parts = PartsOf(sheet, strings).Select(part => part.Name switch
        {
            "xl/workbook.xml" => (part.Name, part.Content.Replace("<sheets>", "<sheets><sheet name=\"Chart1\" sheetId=\"2\" r:id=\"rId2\"/>")),
            "xl/_rels/workbook.xml.rels" => (part.Name, part.Content.Replace("</Relationships>",
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/chartsheet\" Target=\"chartsheets/sheet1.xml\"/></Relationships>")),
            _ => part
        }).Append(("xl/chartsheets/sheet1.xml", $"<?xml version=\"1.0\"?><chartsheet xmlns=\"{Main}\"/>")).ToArray();

        var stage = StageActivity(Zip(parts));

        stage.Status.Should().Be(ActivityStageStatus.Ready);
        stage.Diagnostics.Single(d => d.Code == "WorkbookSource").Message.Should().Contain("'data'").And.Contain("Chart1");
    }

    [Fact]
    public void IdentifiersWithEmbeddedNewlines_ExportAsOneCellAndReimportUnchanged()
    {
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("TX\n123"), N("1"))));
        stage.Rows.Single().SourceTransactionId.Should().Be("TX\n123");

        var workbook = ExchangeWorkbookWriter.FromCanonicalCsv(AccountActivityCsvWriter.FromStage(stage), AccountActivitySchema.WorkbookLayout);
        var reimported = StageActivity(workbook);

        reimported.Rows.Should().ContainSingle().Which.SourceTransactionId.Should().Be("TX\n123");
    }

    [Fact]
    public void IdentifiersXmlCannotCarry_RefuseTheWorkbookExportInsteadOfChangingIdentity()
    {
        // U+0001 is legal in the canonical CSV but not in XML. Replacing it would export a different
        // transaction identity, so the workbook export is refused and the CSV export stays exact.
        var stage = AccountActivityStager.Stage(Csv(ActivityHeader, "1,deposit,ACCT-001,2026-12-02,,,,,,,,10,USD,TX\u0001123,1"), "a.csv",
            AccountActivityProfiles.CanonicalRecord, AccountActivityRegisterSnapshot.Empty, Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch);
        stage.Rows.Single().SourceTransactionId.Should().Be("TX\u0001123");
        var export = AccountActivityCsvWriter.FromStage(stage);

        FluentActions.Invoking(() => ExchangeWorkbookWriter.FromCanonicalCsv(export, AccountActivitySchema.WorkbookLayout))
            .Should().Throw<InvalidOperationException>().WithMessage("*source_transaction_id*Export this data as CSV*");
        export.Csv.Should().Contain("TX\u0001123");
    }

    [Fact]
    public void SpreadsheetMlEscapes_AreDecoded_AndLiteralEscapeTextRoundTrips()
    {
        // Excel writes an internal carriage return as _x000D_ and protects literal escape-looking text
        // with _x005F_. The staged identity is the cell's value, not its stored spelling.
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("TX_x000D_123"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("20"), S("USD"), S("A_x005F_x0041_"), N("1"))));

        stage.Rows.Select(r => r.SourceTransactionId).Should().Equal("TX\r123", "A_x0041_");
        ExchangeWorkbookReader.DecodeEscapes("_x005F_x005F_").Should().Be("_x005F_");

        var workbook = ExchangeWorkbookWriter.FromCanonicalCsv(AccountActivityCsvWriter.FromStage(stage), AccountActivitySchema.WorkbookLayout);
        Part(workbook, "xl/worksheets/sheet1.xml").Should().Contain("A_x005F_x0041_");
        StageActivity(workbook).Rows.Select(r => r.SourceTransactionId).Should().BeEquivalentTo("TX\r123", "A_x0041_");
    }

    [Fact]
    public void OversizedTextCells_AreRefusedWhileStreamingTheirText()
    {
        // 40,000 characters exceed the 32,767-character cell limit; the reader stops at the limit
        // instead of materializing the whole value first.
        var huge = new string('A', 40_000);
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), new CellSpec($"t=\"inlineStr\"><is><t>{huge}</t></is>"), N("1"))));

        stage.Status.Should().Be(ActivityStageStatus.Blocked);
        stage.Diagnostics.Should().Contain(d => d.Code == "WorkbookLimitExceeded");
    }

    [Fact]
    public void WholeNumbersStoredWithAFraction_ReadAsTheIntegerForVersionAndRevisionFields()
    {
        // Some writers store 1 as "1.0". schema_version and source_revision are integers.
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, N("1.0"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10.00"), S("USD"), N("123.00"), N("2.0"))));

        stage.Status.Should().Be(ActivityStageStatus.Ready);
        var row = stage.Rows.Single();
        (row.SourceRevision, row.NetCashAmount).Should().Be((2, 10m));
        row.SourceTransactionId.Should().Be("123.00");
    }

    [Fact]
    public void NonIntegralRevision_IsRejectedRatherThanTruncated()
    {
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, N("1.0"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("2.5"))));

        stage.Diagnostics.Should().Contain(d => d.Code == "InvalidRevision" && d.Field == "source_revision");
        stage.Rows.Should().OnlyContain(row => row.Disposition == ActivityRowDisposition.Rejected);
    }

    [Fact]
    public void CellValueWithNestedMarkup_IsRejectedRatherThanFlattened()
    {
        var cell = new CellSpec("><v>1<unexpected/>.0</v>");
        Diagnose(Xlsx(Header(ActivityColumns), Row(2, cell))).Should().Be("UnreadableWorkbook");
    }

    [Fact]
    public void IsoDateCellsKeepTheSourceCalendarDateWhateverTheOffset()
    {
        // 19:00 at -05:00 is a time of day in the source, even though it is midnight UTC the next day.
        // Midnight at +09:00 is the source's 2 December, even though it is 1 December in UTC.
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), new CellSpec("t=\"d\"><v>2026-12-01T19:00:00-05:00</v>"), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), new CellSpec("t=\"d\"><v>2026-12-02T00:00:00+09:00</v>"), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("20"), S("USD"), S("D-2"), N("1"))));

        stage.Diagnostics.Should().Contain(d => d.RowNumber == 2 && d.Code == "DateTimeCell");
        stage.Rows.Single(r => r.Disposition == ActivityRowDisposition.Accepted).TradeDate.Should().Be(new DateOnly(2026, 12, 2));
    }

    [Fact]
    public void ManyIndividuallyLegalLongCells_AreBoundedByRetainedText()
    {
        // 2,000 rows × one 32,700-character cell = 65,400,000 characters: every cell is legal and the
        // cell count is tiny, but the retained text exceeds the 64,000,000-character budget.
        var header = SheetXml(Header(ActivityColumns), [], out var strings);
        var split = header.IndexOf("</sheetData>", StringComparison.Ordinal);
        var cell = new string('A', 32_700);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in PartsOf(header, strings))
            {
                using var stream = archive.CreateEntry(name).Open();
                if (name != "xl/worksheets/sheet1.xml")
                {
                    stream.Write(Encoding.UTF8.GetBytes(content));
                    continue;
                }
                stream.Write(Encoding.UTF8.GetBytes(header[..split]));
                for (var r = 2; r <= 2_001; r++)
                    stream.Write(Encoding.UTF8.GetBytes($"<row r=\"{r}\"><c r=\"N{r}\" t=\"inlineStr\"><is><t>{cell}</t></is></c></row>"));
                stream.Write(Encoding.UTF8.GetBytes(header[split..]));
            }
        }

        Diagnose(buffer.ToArray()).Should().Be("WorkbookLimitExceeded");
    }

    [Fact]
    public void TypedDatesThatALossyProfileFormatWouldChange_AreRefused()
    {
        // 2070-01-01 is 1900-system serial 62,094 (2026-01-01 = 46,023, plus 16,071 days to 2070).
        // Under "dd/MM/yy" it would be written 01/01/70 and read back as 1970-01-01.
        var profile = AccountActivityProfiles.Canonical with { ProfileId = "two-digit-year", DateFormat = "dd/MM/yy" };
        var record = new AccountActivityProfileRecord(profile, 1, AccountActivityProfiles.Hash(profile), "t", DateTimeOffset.UnixEpoch);
        var workbook = Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D("62094"), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("D-1"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), Empty(), N("20"), S("USD"), S("D-2"), N("1")));

        var stage = AccountActivityStager.Stage(workbook, "a.xlsx", record, AccountActivityRegisterSnapshot.Empty, Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch);

        stage.Diagnostics.Should().Contain(d => d.RowNumber == 2 && d.Code == "InvalidDate" && d.Message.Contains("2070-01-01"));
        stage.Rows.Single(r => r.Disposition == ActivityRowDisposition.Accepted).TradeDate.Should().Be(new DateOnly(2026, 12, 2));
    }

    [Fact]
    public void DecodedNulCharacters_AreRefusedLikeCsv_AndCanonicalDataWithNulRefusesWorkbookExport()
    {
        // _x0000_ decodes to NUL; CSV import already refuses NUL, so the workbook path does too.
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("10"), S("USD"), S("TX_x0000_123"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("20"), S("USD"), S("D-2"), N("1"))));

        stage.Diagnostics.Should().Contain(d => d.RowNumber == 2 && d.Code == "UnreadableCell" && d.Field == "source_transaction_id");
        stage.Rows.Single(r => r.Disposition == ActivityRowDisposition.Accepted).SourceTransactionId.Should().Be("D-2");

        // A canonical export that holds a NUL is refused as a workbook (409 at the endpoint), not a server error.
        var export = new HoldingsExportResult(AccountActivitySchema.SchemaId, AccountActivitySchema.SchemaVersion,
            ActivityHeader + "\n1,deposit,ACCT-001,2026-12-02,,,,,,,,10,USD,TX\u0000123,1\n", "hash", 1, []);
        FluentActions.Invoking(() => ExchangeWorkbookWriter.FromCanonicalCsv(export, AccountActivitySchema.WorkbookLayout))
            .Should().Throw<InvalidOperationException>().WithMessage("*Export it as CSV*");
    }

    [Fact]
    public void CellsCoveredByAnArrayFormula_AreRefusedAsCachedResults()
    {
        // An array formula over L2:L3 is stored once, in L2; L3 holds only a cached result.
        // Both rows are refused; row 4, outside the range, is accepted.
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), new CellSpec("><f t=\"array\" ref=\"L2:L3\">ROUND(J2:J3,2)</f><v>10</v>"), S("USD"), S("D-1"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("20"), S("USD"), S("D-2"), N("1")),
            Row(4, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("30"), S("USD"), S("D-3"), N("1"))));

        stage.Diagnostics.Where(d => d.Code == "FormulaCell").Select(d => (d.RowNumber, d.Field))
            .Should().BeEquivalentTo(new (int?, string?)[] { (2, "net_cash_amount"), (3, "net_cash_amount") });
        stage.Rows.Single(r => r.Disposition == ActivityRowDisposition.Accepted).SourceTransactionId.Should().Be("D-3");
    }

    [Fact]
    public void ArrayFormulaRangesThatDoNotStartAtTheirCell_RefuseTheWorkbook()
    {
        // A range must begin at the cell storing the formula; one reaching back to earlier rows
        // would cover cells already accepted, so the workbook is refused as malformed.
        var stage = StageActivity(Xlsx(Header(ActivityColumns),
            Row(2, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), N("20"), S("USD"), S("D-1"), N("1")),
            Row(3, S("1"), S("deposit"), S("ACCT-001"), D(TradeSerial), Empty(), Empty(), Empty(),
                Empty(), Empty(), Empty(), Empty(), new CellSpec("><f t=\"array\" ref=\"L2:L3\">ROUND(J2:J3,2)</f><v>10</v>"), S("USD"), S("D-2"), N("1"))));

        stage.Status.Should().Be(ActivityStageStatus.Blocked);
        stage.Diagnostics.Should().Contain(d => d.Code == "UnreadableWorkbook");
    }

    // ---- workbook fixtures, assembled from raw sheet XML ----

    private static readonly string[] ActivityColumns = ActivityHeader.Split(',');

    private sealed record CellSpec(string? Xml);

    private static CellSpec S(string text) => new($"t=\"s\"><v>{{S:{text}}}</v>");
    private static CellSpec N(string literal) => new($"><v>{literal}</v>");
    private static CellSpec D(string serial) => Cell(serial, style: 1);
    private static CellSpec Cell(string literal, int style) => new($"s=\"{style}\"><v>{literal}</v>");
    private static CellSpec F(string formula, string cached) => new($"><f>{formula}</f><v>{cached}</v>");
    private static CellSpec Empty() => new(null);

    private static CellSpec[] Header(IEnumerable<string> names) => names.Select(S).ToArray();

    private static (int Number, CellSpec[] Cells) Row(int number, params CellSpec[] cells) => (number, cells);

    /// <summary>A workbook with shared strings, a built-in date style (1) and a custom dd.mm.yyyy style (2).</summary>
    private static byte[] Xlsx(CellSpec[] header, params (int Number, CellSpec[] Cells)[] rows) => Build(header, rows, date1904: false);

    private static byte[] Build(CellSpec[] header, (int Number, CellSpec[] Cells)[] rows, bool date1904)
        => Zip(PartsOf(SheetXml(header, rows, out var strings), strings, date1904));

    private static string SheetOnly(CellSpec[] header) => SheetXml(header, [], out _);

    private static string SheetXml(CellSpec[] header, (int Number, CellSpec[] Cells)[] rows, out List<string> strings)
    {
        var shared = new List<string>();
        string Render(int rowNumber, CellSpec[] cells)
        {
            var builder = new StringBuilder($"<row r=\"{rowNumber}\">");
            for (var i = 0; i < cells.Length; i++)
            {
                if (cells[i].Xml is not { } xml)
                    continue;
                xml = Regex.Replace(xml, "\\{S:(.*?)\\}", m =>
                {
                    var index = shared.IndexOf(m.Groups[1].Value);
                    if (index < 0)
                    {
                        shared.Add(m.Groups[1].Value);
                        index = shared.Count - 1;
                    }
                    return index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }, RegexOptions.Singleline);
                builder.Append($"<c r=\"{ExchangeWorkbookReader.ColumnName(i)}{rowNumber}\" ").Append(xml).Append("</c>");
            }
            return builder.Append("</row>").ToString();
        }
        var body = Render(1, header) + string.Concat(rows.Select(r => Render(r.Number, r.Cells)));
        strings = shared;
        return $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"{Main}\"><sheetData>{body}</sheetData></worksheet>";
    }

    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private static (string Name, string Content)[] PartsOf(string sheetXml, IReadOnlyList<string>? strings = null, bool date1904 = false)
    {
        var sst = string.Concat((strings ?? []).Select(s => $"<si><t>{System.Security.SecurityElement.Escape(s)}</t></si>"));
        return
        [
            ("[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>"),
            ("xl/workbook.xml", $"<?xml version=\"1.0\"?><workbook xmlns=\"{Main}\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">"
                + (date1904 ? "<workbookPr date1904=\"1\"/>" : string.Empty)
                + "<sheets><sheet name=\"data\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
                + "<Relationship Id=\"rId1\" Type=\"worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>"),
            ("xl/styles.xml", $"<?xml version=\"1.0\"?><styleSheet xmlns=\"{Main}\"><numFmts count=\"1\"><numFmt numFmtId=\"165\" formatCode=\"dd.mm.yyyy\"/></numFmts>"
                + "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\"/></cellStyleXfs>"
                + "<cellXfs count=\"3\"><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/><xf numFmtId=\"165\"/></cellXfs></styleSheet>"),
            ("xl/sharedStrings.xml", $"<?xml version=\"1.0\"?><sst xmlns=\"{Main}\">{sst}</sst>"),
            ("xl/worksheets/sheet1.xml", sheetXml)
        ];
    }

    private static byte[] Zip(params (string Name, string Content)[] parts)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// A valid workbook with <paramref name="mebibytes"/> MiB of whitespace inserted before
    /// <paramref name="marker"/> in one part: tiny compressed, large expanded.
    /// </summary>
    private static byte[] Padded(string partName, string marker, int mebibytes, (string Name, string Content)[]? parts = null)
    {
        parts ??= PartsOf(SheetOnly(Header(ActivityColumns)));
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                using var stream = archive.CreateEntry(name, CompressionLevel.SmallestSize).Open();
                if (name != partName)
                {
                    stream.Write(Encoding.UTF8.GetBytes(content));
                    continue;
                }
                var split = content.LastIndexOf(marker, StringComparison.Ordinal);
                stream.Write(Encoding.UTF8.GetBytes(content[..split]));
                var padding = new byte[1024 * 1024];
                Array.Fill(padding, (byte)' ');
                for (var i = 0; i < mebibytes; i++)
                    stream.Write(padding);
                stream.Write(Encoding.UTF8.GetBytes(content[split..]));
            }
        }
        return buffer.ToArray();
    }

    private static string Part(byte[] workbook, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(workbook), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private static byte[] EditRow(byte[] workbook, int rowNumber, Func<string, string> edit)
    {
        var buffer = new MemoryStream();
        buffer.Write(workbook);
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry("xl/worksheets/sheet1.xml")!;
            string xml;
            using (var reader = new StreamReader(entry.Open()))
                xml = reader.ReadToEnd();
            var updated = Regex.Replace(xml, $"<row r=\"{rowNumber}\">.*?</row>", m => edit(m.Value));
            updated.Should().NotBe(xml, "the fixture edit must change the row");
            entry.Delete();
            using var stream = archive.CreateEntry("xl/worksheets/sheet1.xml").Open();
            stream.Write(Encoding.UTF8.GetBytes(updated));
        }
        return buffer.ToArray();
    }

    private static string Diagnose(byte[] workbook)
    {
        var stage = StageActivity(workbook);
        stage.Status.Should().Be(ActivityStageStatus.Blocked);
        stage.Rows.Should().BeEmpty();
        return stage.Diagnostics.Single(d => d.Severity == HoldingsDiagnosticSeverity.Blocking && d.Code != "EmptyPopulation").Code;
    }

    private static AccountActivityStage StageActivity(byte[] content)
        => AccountActivityStager.Stage(content, "a.xlsx", AccountActivityProfiles.CanonicalRecord, AccountActivityRegisterSnapshot.Empty,
            Tenant, Company, "operator-a", DateTimeOffset.UnixEpoch);

    private static byte[] Csv(string header, params string[] rows) => Encoding.UTF8.GetBytes(string.Join('\n', new[] { header }.Concat(rows)) + "\n");

    private static MemoryStream Stream(byte[] bytes) => new(bytes);

    private AccountActivityExchangeService ActivityService(out HoldingsMigrationService holdings)
    {
        holdings = HoldingsService();
        return new AccountActivityExchangeService(Config(), holdings);
    }

    private HoldingsMigrationService HoldingsService()
    {
        var config = Config();
        var watchlists = new WatchlistService(config);
        using var offline = new HttpClient(new OfflineHandler());
        var runs = new PortfolioImportRunService(config, new PortfolioImportService(config, watchlists, offline), watchlists,
            new HoldingsMigrationTests.Queue { Id = Guid.NewGuid() });
        return new HoldingsMigrationService(config, runs);
    }

    private ConfigStore Config()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        if (!System.IO.File.Exists(path))
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(_root, "data"))));
        return new ConfigStore(path);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("A workbook exchange never reads a broker.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
