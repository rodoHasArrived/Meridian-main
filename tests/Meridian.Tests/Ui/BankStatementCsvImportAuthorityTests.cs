using System.Text;
using FluentAssertions;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class BankStatementCsvImportAuthorityTests
{
    [Theory]
    [InlineData("0.1234567", "100", "amount")]
    [InlineData("10", "0.1234567", "closing_balance")]
    public void Parse_ReportsTheRowWhoseValueWouldBeRounded(string amount, string balance, string field)
    {
        var csv = $"""
            transaction_date,amount,currency,transaction_type,description,closing_balance
            2026-10-07,1.123456,USD,Deposit,Exact,90
            2026-10-07,{amount},USD,Deposit,Too fine,{balance}
            """;
        var result = BankStatementCsvImportMapper.Parse(Encoding.UTF8.GetBytes(csv), Guid.NewGuid(), Guid.NewGuid());

        var issue = result.Issues.Should().ContainSingle().Which;
        (issue.Severity, issue.Field, issue.RowNumber).Should().Be(("Error", field, 3));
    }

    [Fact]
    public void Parse_RetainsExplicitSequenceAndStatementRevision()
    {
        var csv = """
            transaction_date,amount,currency,transaction_type,description,closing_balance,line_sequence,statement_revision,statement_date
            2026-10-07,10,USD,Deposit,Final,100,20,2,2026-10-07
            2026-10-07,10,USD,Deposit,Earlier,90,10,2,2026-10-07
            """;
        var result = BankStatementCsvImportMapper.Parse(Encoding.UTF8.GetBytes(csv), Guid.NewGuid(), Guid.NewGuid());

        result.Issues.Should().BeEmpty();
        result.StatementRevision.Should().Be(2);
        result.Lines.Select(line => line.LineSequence).Should().Equal(20, 10);
    }

    [Theory]
    [InlineData("1,2", "1,2")]
    [InlineData("1,2", "2,1")]
    [InlineData("0,2", "2,2")]
    public void Parse_RejectsAmbiguousOrInvalidAuthority(string first, string second)
    {
        var csv = $"""
            transaction_date,amount,currency,transaction_type,description,line_sequence,statement_revision
            2026-10-07,10,USD,Deposit,First,{first}
            2026-10-07,10,USD,Deposit,Second,{second}
            """;
        var result = BankStatementCsvImportMapper.Parse(Encoding.UTF8.GetBytes(csv), Guid.NewGuid(), Guid.NewGuid());

        result.Issues.Should().Contain(issue => issue.Severity == "Error");
    }

    [Theory]
    [InlineData("GBp")]
    [InlineData("GBX")]
    public void Parse_PenceRow_IsRefusedInsteadOfReadAsPounds(string currency)
    {
        var csv = $"""
            transaction_date,amount,currency,transaction_type,description
            2026-10-07,250,{currency},Deposit,Dividend
            """;
        var result = BankStatementCsvImportMapper.Parse(Encoding.UTF8.GetBytes(csv), Guid.NewGuid(), Guid.NewGuid());

        result.Lines.Should().BeEmpty();
        result.Issues.Should().Contain(issue => issue.Severity == "Error" && issue.Field == "currency" && issue.Message.Contains(currency));
    }

    [Fact]
    public void Parse_RevisionedStatementWithoutStatementDate_IsRefused()
    {
        // A correction that re-dates its final row must not derive a new statement identity.
        var csv = """
            transaction_date,amount,currency,transaction_type,description,line_sequence,statement_revision
            2026-10-06,10,USD,Deposit,Corrected,1,2
            """;
        var result = BankStatementCsvImportMapper.Parse(Encoding.UTF8.GetBytes(csv), Guid.NewGuid(), Guid.NewGuid());

        result.Issues.Should().Contain(issue => issue.Severity == "Error" && issue.Field == "statement_date");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Parse_RevisionedStatement_KeepsDeclaredStatementDateIndependentOfValueDates(bool declaredByCaller)
    {
        var statementDate = new DateOnly(2026, 10, 7);
        var csv = declaredByCaller
            ? """
              transaction_date,amount,currency,transaction_type,description,line_sequence,statement_revision
              2026-10-06,10,USD,Deposit,Corrected,1,2
              """
            : """
              transaction_date,amount,currency,transaction_type,description,line_sequence,statement_revision,statement_date
              2026-10-06,10,USD,Deposit,Corrected,1,2,2026-10-07
              """;
        var result = BankStatementCsvImportMapper.Parse(Encoding.UTF8.GetBytes(csv), Guid.NewGuid(), Guid.NewGuid(),
            declaredByCaller ? statementDate : null);

        result.Issues.Should().BeEmpty();
        result.StatementDate.Should().Be(statementDate);
        result.StatementRevision.Should().Be(2);
    }

    // Ids produced by the code before minor units were refused.
    [Theory]
    [InlineData(null, "8ad239df-d982-0e89-390c-77a7ec4afc27", "22eb8c38-f892-5411-9f1e-33861e23847c")]
    [InlineData("2026-06-02", "8ad239df-d982-0e89-390c-77a7ec4afc27", "22eb8c38-f892-5411-9f1e-33861e23847c")]
    [InlineData("2026-06-30", "3c68da8d-8df9-9370-3c18-b2496f964092", "a7a39c20-f670-5210-4174-16e58f25dcb7")]
    public void RetainedPenceFile_KeepsItsBatchAndLineIdentity(string? declared, string batch, string line)
    {
        var bytes = Encoding.UTF8.GetBytes("transaction_date,amount,currency,transaction_type,description\n"
            + "2026-06-02,250,GBp,Interest,Deposit interest\n");
        var account = Guid.Parse("11111111-2222-3333-4444-555555555555");
        DateOnly? date = declared is null ? null : DateOnly.Parse(declared, System.Globalization.CultureInfo.InvariantCulture);

        var id = BankStatementCsvImportMapper.BuildBatchId(bytes, account, "JPMorgan", date);

        id.Should().Be(Guid.Parse(batch));
        BankStatementCsvImportMapper.Parse(bytes, account, id, date, retainedReplay: true).Lines
            .Should().ContainSingle().Which.LineId.Should().Be(Guid.Parse(line));
        BankStatementCsvImportMapper.Parse(bytes, account, id, date).Issues.Should().Contain(issue => issue.Severity == "Error");
    }

    [Fact]
    public void BuildBatchId_CorrectedDeclaredStatementDate_IsADistinctBatch()
    {
        var bytes = Encoding.UTF8.GetBytes("""
            transaction_date,amount,currency,transaction_type,description
            2026-10-06,10,USD,Deposit,Wire
            """);
        var account = Guid.NewGuid();
        var legacy = BankStatementCsvImportMapper.BuildBatchId(bytes, account, "Bank");

        BankStatementCsvImportMapper.BuildBatchId(bytes, account, "Bank", null).Should().Be(legacy);
        BankStatementCsvImportMapper.BuildBatchId(bytes, account, "Bank", new DateOnly(2026, 10, 6)).Should().Be(legacy,
            "a declared date matching the file keeps duplicate detection against earlier imports");
        var corrected = BankStatementCsvImportMapper.BuildBatchId(bytes, account, "Bank", new DateOnly(2026, 10, 7));
        corrected.Should().NotBe(legacy, "a corrected statement header must not reuse the original batch");
        BankStatementCsvImportMapper.BuildBatchId(bytes, account, "Bank", new DateOnly(2026, 10, 7)).Should().Be(corrected);
    }
}
