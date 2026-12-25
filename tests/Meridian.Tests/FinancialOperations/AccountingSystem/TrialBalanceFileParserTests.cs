using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange;
using Xunit;
using static Meridian.Tests.FinancialOperations.Exchange.LedgerWorkbookFixture;

namespace Meridian.Tests.FinancialOperations.AccountingSystem;

/// <summary>
/// meridian.trial-balance v1 reading rules. Every expected amount below is written out by hand from
/// the synthetic file, never computed by the parser under test.
/// </summary>
public sealed class TrialBalanceFileParserTests
{
    private const string Header = "account_code,account_name,account_type,currency,debit,credit,as_of_date";
    private static readonly DateOnly PeriodEnd = new(2026, 1, 31);

    private static TrialBalanceFileRequestDto Request(string content) => new(
        "tb.csv", content, "default-fund", null, new DateOnly(2026, 1, 1), PeriodEnd,
        TrialBalanceFileBalanceScopeDto.PeriodActivity);

    private static string File(params string[] rows) => string.Join('\n', new[] { Header }.Concat(rows)) + "\n";

    [Fact]
    public void BalancedJournalPair_KeepsBothLinesAndBalancesPerCurrency()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File(
            "1200,Investments - EXAMPLE-EQUITY,Asset,USD,10000.00,,2026-01-31",
            "1000,Operating cash,Asset,USD,,10000.00,2026-01-31")));

        parsed.HasErrors.Should().BeFalse();
        parsed.Rows.Should().HaveCount(2);
        parsed.Rows[0].Should().BeEquivalentTo(new { AccountCode = "1200", Debit = 10000.00m, Credit = 0m, Currency = "USD", RowNumber = 2 });
        parsed.Rows[1].Should().BeEquivalentTo(new { AccountCode = "1000", Debit = 0m, Credit = 10000.00m, RowNumber = 3 });
        parsed.CurrencyTotals.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new TrialBalanceFileCurrencyTotalDto("USD", 2, 10000.00m, 10000.00m, 0m, true));
    }

    [Fact]
    public void UnbalancedTrialBalance_IsBlockedWithTheDifference()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File(
            "1200,Investments,Asset,USD,10000.00,,2026-01-31",
            "1000,Operating cash,Asset,USD,,9500.00,2026-01-31")));

        parsed.HasErrors.Should().BeTrue();
        parsed.Issues.Should().ContainSingle(issue => issue.Code == "UNBALANCED_CURRENCY")
            .Which.Message.Should().Contain("500.00");
        parsed.CurrencyTotals.Single().Difference.Should().Be(500.00m);
    }

    [Fact]
    public void NativeCurrencies_AreTotalledSeparatelyAndNeverCombined()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File(
            "1000,Cash USD,Asset,USD,100,,2026-01-31",
            "3000,Capital USD,Equity,USD,,100,2026-01-31",
            "1010,Cash EUR,Asset,eur,50,,2026-01-31",
            "3010,Capital EUR,Equity,EUR,,50,2026-01-31")));

        parsed.HasErrors.Should().BeFalse();
        parsed.CurrencyTotals.Should().BeEquivalentTo(new[]
        {
            new TrialBalanceFileCurrencyTotalDto("EUR", 2, 50m, 50m, 0m, true),
            new TrialBalanceFileCurrencyTotalDto("USD", 2, 100m, 100m, 0m, true)
        }, options => options.WithStrictOrdering());
        parsed.CurrencyTotals.Should().NotContain(total => total.Debit == 150m);
    }

    [Theory]
    [InlineData("GBp")]
    [InlineData("GBX")]
    public void PenceTrialBalance_IsRefusedInsteadOfTotalledAsPounds(string currency)
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File(
            $"1000,Cash,Asset,{currency},250,,2026-01-31",
            $"3000,Capital,Equity,{currency},,250,2026-01-31")));

        parsed.HasErrors.Should().BeTrue();
        parsed.Issues.Where(issue => issue.Code == "INVALID_CURRENCY").Should().HaveCount(2)
            .And.OnlyContain(issue => issue.Message.Contains("pence sterling"));
        parsed.CurrencyTotals.Should().NotContain(total => total.Currency == "GBP");
    }

    [Fact]
    public void BlankAmount_IsMissingNotZero_WhileExplicitZeroIsAccepted()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File(
            "1000,Cash,Asset,USD,,,2026-01-31",
            "2000,Payables,Liability,USD,0,,2026-01-31")));

        parsed.Issues.Should().Contain(issue => issue.Code == "MISSING_AMOUNT" && issue.RowNumber == 2);
        parsed.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new { AccountCode = "2000", Debit = 0m, Credit = 0m });
        parsed.RejectedRowCount.Should().Be(1);
        parsed.Issues.Should().Contain(issue => issue.Code == "ROWS_REJECTED");
    }

    [Theory]
    [InlineData("\"1,000.00\"")]
    [InlineData("(500)")]
    [InlineData("$500")]
    [InlineData("1e3")]
    [InlineData("\"1.000,00\"")]
    public void NonInvariantAmounts_AreRejectedRatherThanGuessed(string amount)
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File($"1000,Cash,Asset,USD,{amount},,2026-01-31")));

        parsed.Issues.Should().Contain(issue => issue.Code == "INVALID_AMOUNT" && issue.Field == "debit");
        parsed.Rows.Should().BeEmpty();
    }

    [Fact]
    public void SignedCreditPositiveConvention_MapsSignsToSides()
    {
        var content = "account_code,account_name,account_type,currency,balance,as_of_date\n"
            + "1000,Cash,Asset,USD,-250.50,2026-01-31\n"
            + "4000,Fee income,Revenue,USD,250.50,2026-01-31\n";
        var parsed = TrialBalanceFileParser.Parse(Request(content) with
        {
            SignConvention = TrialBalanceFileSignConventionDto.SignedBalanceCreditPositive
        });

        parsed.HasErrors.Should().BeFalse();
        parsed.Rows.Single(row => row.AccountCode == "1000").Should().BeEquivalentTo(new { Debit = 250.50m, Credit = 0m });
        parsed.Rows.Single(row => row.AccountCode == "4000").Should().BeEquivalentTo(new { Debit = 0m, Credit = 250.50m });
    }

    [Fact]
    public void DebitAndCreditOnOneRow_IsRejectedAsAmbiguous()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File("1000,Cash,Asset,USD,10,5,2026-01-31")));

        parsed.Issues.Should().Contain(issue => issue.Code == "BOTH_SIDES");
    }

    [Fact]
    public void RepeatedAccount_IsNeverAggregated()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File(
            "1000,Cash,Asset,USD,60,,2026-01-31",
            "1000,Cash,Asset,USD,40,,2026-01-31",
            "3000,Capital,Equity,USD,,100,2026-01-31")));

        parsed.Issues.Should().Contain(issue => issue.Code == "DUPLICATE_ACCOUNT" && issue.RowNumber == 3);
        parsed.Rows.Should().NotContain(row => row.AccountCode == "1000" && row.Debit == 100m);
        parsed.HasErrors.Should().BeTrue();
    }

    [Fact]
    public void ColumnMap_ReadsAVendorLayout_AndDetectsWhenThatLayoutChanges()
    {
        var map = new Dictionary<string, string>
        {
            ["account_code"] = "Acct No",
            ["account_name"] = "Description",
            ["account_type"] = "Class",
            ["currency"] = "CCY",
            ["debit"] = "Dr",
            ["credit"] = "Cr",
            ["as_of_date"] = "Report Date"
        };
        var vendor = "Acct No,Description,Class,CCY,Dr,Cr,Report Date,Department\n"
            + "1000,Cash,Asset,USD,100,,2026-01-31,Ops\n"
            + "3000,Capital,Equity,USD,,100,2026-01-31,Ops\n";
        var parsed = TrialBalanceFileParser.Parse(Request(vendor) with { ColumnMap = map });

        parsed.HasErrors.Should().BeFalse();
        parsed.Rows.Should().HaveCount(2);
        parsed.Issues.Should().Contain(issue => issue.Code == "UNMAPPED_COLUMNS" && issue.Message.Contains("Department"));

        var renamed = vendor.Replace("Dr,Cr", "Debit Amount,Credit Amount", StringComparison.Ordinal);
        var drifted = TrialBalanceFileParser.Parse(Request(renamed) with { ColumnMap = map });
        drifted.Issues.Should().Contain(issue => issue.Code == "MAPPED_COLUMN_MISSING" && issue.Field == "debit");
        drifted.Rows.Should().BeEmpty();
    }

    [Fact]
    public void InterpretationHash_ChangesWithTheReading_NotOnlyTheBytes()
    {
        var content = File("1000,Cash,Asset,USD,100,,2026-01-31", "3000,Capital,Equity,USD,,100,2026-01-31");
        var baseline = TrialBalanceFileParser.Parse(Request(content));
        var otherScope = TrialBalanceFileParser.Parse(Request(content) with { FundProfileId = "other-fund" });
        var otherSource = TrialBalanceFileParser.Parse(Request(content) with { SourceSystem = "vendor-gl" });

        otherScope.ContentSha256.Should().Be(baseline.ContentSha256);
        otherScope.InterpretationSha256.Should().NotBe(baseline.InterpretationSha256);
        otherSource.InterpretationSha256.Should().NotBe(baseline.InterpretationSha256);
    }

    [Fact]
    public void BalancesFromAnotherDate_AreNotCompared()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File("1000,Cash,Asset,USD,100,,2025-12-31")));

        parsed.Issues.Should().Contain(issue => issue.Code == "AS_OF_DATE_MISMATCH");
    }

    [Fact]
    public void FormulaLikeText_IsKeptLiteralWithAWarning()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File(
            "1000,\"=HYPERLINK(\"\"http://example.invalid\"\",\"\"x\"\")\",Asset,USD,100,,2026-01-31",
            "3000,Capital,Equity,USD,,100,2026-01-31")));

        parsed.HasErrors.Should().BeFalse();
        parsed.Rows[0].AccountName.Should().Be("=HYPERLINK(\"http://example.invalid\",\"x\")");
        parsed.Issues.Should().Contain(issue => issue.Code == "FORMULA_LIKE_TEXT"
            && issue.Severity == TrialBalanceFileIssueSeverityDto.Warning);
    }

    [Fact]
    public void AccountTypeIsStatedNotInferred()
    {
        var parsed = TrialBalanceFileParser.Parse(Request(File("1000,Cash at bank,Bank,USD,100,,2026-01-31")));

        parsed.Issues.Should().Contain(issue => issue.Code == "INVALID_ACCOUNT_TYPE");
    }

    [Fact]
    public void UnsupportedSchemaVersion_IsRejected()
    {
        var content = "schema_version," + Header + "\n2,1000,Cash,Asset,USD,100,,2026-01-31\n";
        var parsed = TrialBalanceFileParser.Parse(Request(content));

        parsed.Issues.Should().Contain(issue => issue.Code == "UNSUPPORTED_SCHEMA_VERSION");
    }

    [Fact]
    public void CumulativeBalances_RequireAStatedBasis()
    {
        var content = File(
            "1000,Cash,Asset,USD,150,,2026-01-31",
            "4000,Fee income,Revenue,USD,,50,2026-01-31",
            "3000,Capital,Equity,USD,,100,2026-01-31");
        var noFiscalYear = TrialBalanceFileParser.Parse(Request(content) with
        {
            BalanceScope = TrialBalanceFileBalanceScopeDto.CumulativeBalances
        });
        var noRetainedEarnings = TrialBalanceFileParser.Parse(Request(content) with
        {
            BalanceScope = TrialBalanceFileBalanceScopeDto.CumulativeBalances,
            FiscalYearStart = new DateOnly(2026, 1, 1)
        });
        var revenueAsRetainedEarnings = TrialBalanceFileParser.Parse(Request(content) with
        {
            BalanceScope = TrialBalanceFileBalanceScopeDto.CumulativeBalances,
            FiscalYearStart = new DateOnly(2026, 1, 1),
            RetainedEarningsAccountCode = "4000"
        });

        noFiscalYear.Issues.Should().Contain(issue => issue.Code == "MISSING_FISCAL_YEAR_START");
        noRetainedEarnings.Issues.Should().Contain(issue => issue.Code == "MISSING_RETAINED_EARNINGS");
        revenueAsRetainedEarnings.Issues.Should().Contain(issue => issue.Code == "RETAINED_EARNINGS_NOT_EQUITY");
    }

    [Fact]
    public void OversizedFile_IsRefusedBeforeParsing()
    {
        var content = Header + "\n" + new string('x', TrialBalanceFileParser.MaxContentBytes);
        var parsed = TrialBalanceFileParser.Parse(Request(content));

        parsed.Issues.Should().ContainSingle(issue => issue.Code == "FILE_TOO_LARGE");
        parsed.SourceRowCount.Should().Be(0);
    }

    private static readonly string[] WorkbookHeader = Header.Split(',').Append("movement").Select(Text).ToArray();

    // 2026-01-31 is serial 46053: 2026-01-01 is 46023, and the 31st is 30 days later.
    private static readonly string AsOf = Date("46053");

    [Fact]
    public void Workbook_ReadsLikeTheEquivalentCsv_AndHasItsOwnContentIdentity()
    {
        // 1,000.10 of cash against 1,000.10 of capital, with account codes stored as numbers.
        var workbook = Workbook(WorkbookHeader,
            [Number("1000"), Text("Cash"), Text("Asset"), Text("USD"), Number("1000.1"), Blank, AsOf, Formula("E2-F2", "1000.1")],
            [Number("3000"), Text("Capital"), Text("Equity"), Text("USD"), Blank, Number("1000.1"), AsOf, Formula("E3-F3", "-1000.1")]);
        var request = Request(string.Empty) with { WorkbookBase64 = Convert.ToBase64String(workbook) };

        var parsed = TrialBalanceFileParser.Parse(request);
        var csv = TrialBalanceFileParser.Parse(Request(File("1000,Cash,Asset,USD,1000.10,,2026-01-31", "3000,Capital,Equity,USD,,1000.10,2026-01-31")));

        parsed.HasErrors.Should().BeFalse("the formulas are in a column the contract does not read");
        parsed.Rows.Should().BeEquivalentTo(csv.Rows, options => options.WithStrictOrdering());
        parsed.CurrencyTotals.Should().Equal(new TrialBalanceFileCurrencyTotalDto("USD", 2, 1000.1m, 1000.1m, 0m, true));
        parsed.Issues.Select(issue => issue.Code).Should().BeEquivalentTo("WORKBOOK_SOURCE", "UNMAPPED_COLUMNS");
        parsed.ContentSha256.Should().NotBe(csv.ContentSha256);
        parsed.InterpretationSha256.Should().NotBe(csv.InterpretationSha256, "a preview of one file never authorizes another");
    }

    [Fact]
    public void WorkbookFormulaBalance_BlocksTheWholeTrialBalance()
    {
        var workbook = Workbook(WorkbookHeader,
            [Text("1000"), Text("Cash"), Text("Asset"), Text("USD"), Formula("SUM(1,99)", "100"), Blank, AsOf],
            [Text("3000"), Text("Capital"), Text("Equity"), Text("USD"), Blank, Number("100"), AsOf]);

        var parsed = TrialBalanceFileParser.Parse(Request(string.Empty) with { WorkbookBase64 = Convert.ToBase64String(workbook) });

        parsed.Issues.Should().ContainSingle(issue => issue.Code == "FORMULA_CELL" && issue.RowNumber == 2 && issue.Field == "debit");
        parsed.Issues.Should().Contain(issue => issue.Code == "ROWS_REJECTED");
    }

    [Fact]
    public void WorkbookFormulaInTheUnusedBalanceColumn_IsIgnored()
    {
        var header = Header.Split(',').Append("balance").Select(Text).ToArray();
        var workbook = Workbook(header,
            [Text("1000"), Text("Cash"), Text("Asset"), Text("USD"), Number("100"), Blank, AsOf, Formula("E2-F2", "100")],
            [Text("3000"), Text("Capital"), Text("Equity"), Text("USD"), Blank, Number("100"), AsOf, Formula("E3-F3", "-100")]);

        var parsed = TrialBalanceFileParser.Parse(Request(string.Empty) with { WorkbookBase64 = Convert.ToBase64String(workbook) });

        parsed.HasErrors.Should().BeFalse();
        parsed.Issues.Should().Contain(issue => issue.Code == "AMOUNT_COLUMNS_IGNORED");
    }

    [Fact]
    public void AmountsBeyondAnExactTotal_AreBlockedNotCrashed()
    {
        const string Largest = "79228162514264337593543950335";
        var parsed = TrialBalanceFileParser.Parse(Request(File($"1000,A,Asset,USD,{Largest},,2026-01-31", $"1001,B,Asset,USD,{Largest},,2026-01-31")));

        parsed.Issues.Should().ContainSingle(issue => issue.Code == "AMOUNTS_TOO_LARGE");
    }

    [Theory]
    [InlineData("not base64!", "", "UNREADABLE_WORKBOOK")]
    [InlineData("QUJDRA==", "", "UNREADABLE_WORKBOOK")]
    [InlineData("UEsDBAEC", "", "UNREADABLE_WORKBOOK")]
    [InlineData("QUJDRA==", "account_code", "AMBIGUOUS_CONTENT")]
    public void WorkbookThatCannotBeRead_IsBlocked(string workbookBase64, string content, string code)
    {
        var parsed = TrialBalanceFileParser.Parse(Request(content) with { WorkbookBase64 = workbookBase64 });

        parsed.Issues.Should().Contain(issue => issue.Code == code && issue.Severity == TrialBalanceFileIssueSeverityDto.Error);
        parsed.Rows.Should().BeEmpty();
    }
}
