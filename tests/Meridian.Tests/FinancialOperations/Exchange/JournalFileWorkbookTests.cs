using System.Text;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FileExchange;
using Meridian.FinancialOperations.Ledger.Exchange;
using static Meridian.Tests.FinancialOperations.Exchange.LedgerWorkbookFixture;

namespace Meridian.Tests.FinancialOperations.Exchange;

/// <summary>General-ledger journal files stored as Excel workbooks, and reading a file's layout before it is mapped.</summary>
public sealed class JournalFileWorkbookTests
{
    private const string March31 = "46112";
    private static readonly string[] Header = ["je_id", "posting_date", "gl_account", "debit", "credit", "ccy", "running"];
    private static readonly string[] HeaderCells = Header.Select(Text).ToArray();

    private static JournalFileImportProfileDto Profile() => new(
        "synthetic-gl", 1, "synthetic-gl", "je_id", "posting_date", "gl_account", JournalFileAmountConventionDto.DebitCreditColumns,
        ["yyyy-MM-dd"], [new("1200", "Assets:Investments"), new("1000", "Assets:Cash"), new("5100", "Expenses:Commissions")],
        DebitColumn: "debit", CreditColumn: "credit", CurrencyColumn: "ccy");

    private static JournalFileStagingResult StageCsv(JournalFileImportProfileDto profile, params string[] rows)
        => JournalFileStaging.Stage(profile, Encoding.UTF8.GetBytes(string.Join("\r\n", rows)));

    [Fact]
    public void Workbook_CarriesTheSameJournalIdentityAndContentAsTheEquivalentCsv()
    {
        // Buy 100 at 10.00 with a 5.10 commission: 1,000 + 5.10 = 1,005.10 out of cash. Account numbers
        // are number cells, as a ledger stores them; the date is a serial.
        var workbook = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [Text("JE-100"), Date(March31), Number("1200"), Number("1000"), Blank, Text("USD"), Number("1000")],
            [Text("JE-100"), Date(March31), Number("5100"), Number("5.1"), Blank, Text("USD"), Number("1005.1")],
            [Text("JE-100"), Date(March31), Number("1000"), Blank, Number("1005.1"), Text("USD"), Number("0")]));
        var csv = StageCsv(Profile(), "je_id,posting_date,gl_account,debit,credit,ccy",
            "JE-100,2026-03-31,1200,1000.00,,USD", "JE-100,2026-03-31,5100,5.10,,USD", "JE-100,2026-03-31,1000,,1005.10,USD");

        workbook.FileIssues.Should().BeEmpty();
        var journal = workbook.Journals.Should().ContainSingle().Subject;
        journal.Issues.Should().BeEmpty();
        journal.AccountingDate.Should().Be(new DateOnly(2026, 3, 31));
        journal.Lines.Select(line => (line.AccountPath, line.Side, line.Amount)).Should().Equal(
            ("Assets:Investments", AccountingTemplateLineSideDto.Debit, 1000m),
            ("Expenses:Commissions", AccountingTemplateLineSideDto.Debit, 5.1m),
            ("Assets:Cash", AccountingTemplateLineSideDto.Credit, 1005.1m));
        journal.ContentSha256.Should().Be(csv.Journals.Single().ContentSha256,
            "switching a ledger's export from CSV to Excel must not make imported journals look new or revised");
        workbook.NotCarriedColumns.Should().Equal("running");
        workbook.SourceNotes.Should().ContainSingle().Which.Should().Contain("Journal export");
    }

    [Fact]
    public void FormulaAmount_RejectsItsJournalOnly_AndIsNeverReplacedByTheCachedResult()
    {
        var result = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [Text("JE-1"), Date(March31), Text("1200"), Formula("50+50", "100"), Blank, Text("USD")],
            [Text("JE-1"), Date(March31), Text("1000"), Blank, Number("100"), Text("USD")],
            [Text("JE-2"), Date(March31), Text("1200"), Number("7"), Blank, Text("USD")],
            [Text("JE-2"), Date(March31), Text("1000"), Blank, Number("7"), Text("USD")]));

        result.Journals.Single(journal => journal.ExternalJournalId == "JE-1").Issues.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Code = "workbook-formula-cell", RowNumber = 2, Column = "debit" });
        result.Journals.Single(journal => journal.ExternalJournalId == "JE-2").IsValid.Should().BeTrue();
        var csv = JournalFileStaging.BuildRejectedRowsCsv(result.Headers,
            result.Journals.Where(journal => !journal.IsValid).Select(journal => (journal.SourceRows, journal.Issues)), [], []);
        csv.Should().Contain("'=50+50").And.NotContain("JE-2");
    }

    [Fact]
    public void FormulaInAColumnTheProfileDoesNotRead_DoesNotRejectTheJournal()
    {
        var result = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [Text("JE-1"), Date(March31), Text("1200"), Number("100"), Blank, Text("USD"), Formula("D2", "100")],
            [Text("JE-1"), Date(March31), Text("1000"), Blank, Number("100"), Text("USD"), Formula("G2-E3", "0")]));

        result.Journals.Should().ContainSingle().Which.IsValid.Should().BeTrue("running balances are common in ledger exports and are not carried");
    }

    [Fact]
    public void FormulaInTheJournalNumber_LeavesTheRowUnattributed()
    {
        var result = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [Formula("A1&1", "JE-1"), Date(March31), Text("1200"), Number("100"), Blank, Text("USD")],
            [Text("JE-1"), Date(March31), Text("1000"), Blank, Number("100"), Text("USD")]));

        result.UnattributedRejectedRows.Should().ContainSingle().Which.RowNumber.Should().Be(2);
        result.FileIssues.Should().ContainSingle(issue => issue.Code == "workbook-formula-cell" && issue.ExternalJournalId == null);
    }

    [Fact]
    public void ZeroPaddedJournalNumber_IsRefused_BecauseTheStoredNumberIsAnotherIdentity()
    {
        // A CSV export says 000123. Reading 123 here would import the same journal a second time.
        var result = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [ZeroPadded("123"), Date(March31), Text("1200"), ZeroPadded("100"), Blank, Text("USD")],
            [Text("000124"), Date(March31), ZeroPadded("1200"), Number("100"), Blank, Text("USD")]));

        result.UnattributedRejectedRows.Should().ContainSingle().Which.RowNumber.Should().Be(2);
        result.FileIssues.Should().ContainSingle(issue => issue.Code == "workbook-reformatted-identifier" && issue.Column == "je_id",
            "the padded amount beside it is still the same amount");
        result.Journals.Single().Issues.Should().Contain(issue => issue.Code == "workbook-reformatted-identifier" && issue.Column == "gl_account");
    }

    [Theory]
    [InlineData("MM/dd/yyyy", "dd/MM/yyyy", true)]
    [InlineData("yyMMdd", "ddMMyy", true)]
    [InlineData("yyyy-MM-dd", "dd.MM.yyyy", false)]
    [InlineData("d/M/yyyy", "dd/MM/yyyy", false)]
    public void DateFormatsThatReadOneTextAsTwoDates_AreRefused(string first, string second, bool refused)
    {
        var validate = () => JournalFileStaging.ValidateProfile(Profile() with { DateFormats = [first, second] });

        if (refused)
            validate.Should().Throw<ArgumentException>().WithMessage("*different dates*");
        else
            validate.Should().NotThrow();
    }

    [Fact]
    public void AmountsAsExcelStoresThem_AreReadAsTheNumbersThatWereTyped()
    {
        // Excel writes the binary value to 17 digits: a typed 8.2, 1.1 and 9.3 are stored like this. 8.2 + 1.1 = 9.3.
        var result = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [Text("JE-1"), Date(March31), Text("1200"), Number("8.1999999999999993"), Blank, Text("USD")],
            [Text("JE-1"), Date(March31), Text("5100"), Number("1.1000000000000001"), Blank, Text("USD")],
            [Text("JE-1"), Date(March31), Text("1000"), Blank, Number("9.3000000000000007"), Text("USD")]));

        var journal = result.Journals.Should().ContainSingle().Subject;
        journal.Issues.Should().BeEmpty();
        journal.Lines.Select(line => line.Amount).Should().Equal(8.2m, 1.1m, 9.3m);
    }

    [Fact]
    public void EveryCentAmount_SurvivesSeventeenDigitStorage()
    {
        // The digits come from the runtime's own binary conversion, not from the reader.
        for (var cents = 1; cents <= 1_000_000; cents += 7)
        {
            var typed = cents / 100m;
            var stored = ((double)typed).ToString("G17", System.Globalization.CultureInfo.InvariantCulture);
            decimal.Parse(ExchangeWorkbookReader.TypedLiteral(stored), System.Globalization.CultureInfo.InvariantCulture).Should().Be(typed);
        }
    }

    [Fact]
    public void JournalNumbersShownAsDatesOrGrouped_AreRefused()
    {
        // Excel turns a typed 1-3 into a date and shows 1234 as 1,234; a CSV export says something else for both.
        var result = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [Date("46025"), Date(March31), Text("1200"), Number("100"), Blank, Text("USD")],
            [Grouped("1234"), Date(March31), Text("1000"), Blank, Grouped("100"), Text("USD")]));

        result.Journals.Should().BeEmpty();
        result.UnattributedRejectedRows.Should().HaveCount(2);
        result.FileIssues.Should().HaveCount(2).And.OnlyContain(issue => issue.Code == "workbook-reformatted-identifier" && issue.Column == "je_id");
    }

    [Fact]
    public void InexactStoredAmount_IsRefusedNotRounded()
    {
        // What a spreadsheet stores for 0.1 + 0.2.
        var result = JournalFileStaging.Stage(Profile(), Workbook(HeaderCells,
            [Text("JE-1"), Date(March31), Text("1200"), Number("0.30000000000000004"), Blank, Text("USD")],
            [Text("JE-1"), Date(March31), Text("1000"), Blank, Number("0.3"), Text("USD")]));

        result.Journals.Single().Issues.Should().ContainSingle(issue => issue.Code == "workbook-inexact-number");
    }

    [Fact]
    public void Workbook_FollowsTheProfilesOwnDateAndDecimalNotation()
    {
        var profile = Profile() with { Delimiter = ';', DecimalStyle = JournalFileDecimalStyleDto.CommaDecimal, DateFormats = ["dd.MM.yyyy"] };
        var result = JournalFileStaging.Stage(profile, Workbook(HeaderCells,
            [Text("JE-1"), Date(March31), Text("1200"), Number("1234.56"), Blank, Text("EUR")],
            [Text("JE-1"), Date(March31), Text("1000"), Blank, Text("1234,56"), Text("EUR")]));

        var journal = result.Journals.Should().ContainSingle().Subject;
        journal.Issues.Should().BeEmpty();
        (journal.AccountingDate, journal.TotalDebits, journal.TotalCredits).Should().Be((new DateOnly(2026, 3, 31), 1234.56m, 1234.56m));
    }

    [Fact]
    public void ArchiveThatIsNotAWorkbook_StagesNothing()
    {
        var result = JournalFileStaging.Stage(Profile(), [0x50, 0x4B, 0x03, 0x04, 1, 2, 3]);

        result.SchemaCompatible.Should().BeFalse();
        result.Journals.Should().BeEmpty();
        result.FileIssues.Should().ContainSingle().Which.Code.Should().StartWith("workbook-");
    }

    [Fact]
    public void Inspect_ProposesTheSeparatorAndShowsColumnsAndFirstRowsOnly()
    {
        var text = "Beleg;Datum;Betrag\r\n" + string.Concat(Enumerable.Range(1, 9).Select(i => $"B{i};31.03.2026;1,5{i}\r\n"));

        var layout = LedgerFileInspector.Inspect(new(Convert.ToBase64String(Encoding.UTF8.GetBytes(text))), 1024);

        (layout.Format, layout.Delimiter, layout.Problem).Should().Be(("DelimitedText", ";", null));
        layout.Columns.Should().Equal("Beleg", "Datum", "Betrag");
        layout.SampleRows.Should().HaveCount(5);
        layout.SampleRows[0].Should().Equal("B1", "31.03.2026", "1,51");
    }

    [Fact]
    public void Inspect_ReadsAWorkbook_AndExplainsAFileItCannotRead()
    {
        var workbook = LedgerFileInspector.Inspect(new(Convert.ToBase64String(Workbook(HeaderCells,
            [Text("JE-1"), Date(March31), Text("1200"), Number("100")]))), 100_000);
        var binary = LedgerFileInspector.Inspect(new(Convert.ToBase64String([0xFF, 0xFE, 0x00, 0x41])), 1024);

        (workbook.Format, workbook.Delimiter).Should().Be(("Workbook", null));
        workbook.Columns.Should().Equal(Header);
        workbook.SampleRows.Single().Take(4).Should().Equal("JE-1", "2026-03-31", "1200", "100");
        binary.Problem.Should().Contain("UTF-8");
        FluentActions.Invoking(() => LedgerFileInspector.Inspect(new(new string('A', 4000)), 1024)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => LedgerFileInspector.Inspect(new("QQ==", "x"), 1024)).Should().Throw<ArgumentException>();
    }
}
