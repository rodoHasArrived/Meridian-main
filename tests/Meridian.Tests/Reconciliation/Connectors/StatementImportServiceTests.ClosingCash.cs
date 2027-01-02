using System.Text;
using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Xunit;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class StatementImportServiceTests
{
    [Theory]
    [InlineData("045,1500,,,015,-101,,")]
    [InlineData("015,-101,,,045,1500,,")]
    [InlineData("100,045,1,S,015,045,40,015,-101,,,045,1500,,")]
    public async Task ClosingCash_BaiOverdraftAndPositiveAvailabilityStaySeparate(string tuples)
    {
        var document = ClosingBai(tuples);
        var validation = await _service.ValidateAsync(document, "bai2");
        validation.IsValid.Should().BeTrue();
        validation.RecordCount.Should().Be(1);
        var cash = validation.ClosingCash!;
        cash.Currency.Should().Be("KWD");
        cash.AsOf.Should().Be(new DateOnly(2026, 5, 31));
        cash.Booked.Should().Be(-0.101m);
        cash.Available.Should().Be(1.5m);
        cash.BookedMinusAvailable.Should().Be(-1.601m);
        (await _service.ValidateAsync(document, null)).ClosingCash.Should().Be(cash);
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("015,0,,", true)]
    [InlineData("045,0,,", false)]
    public async Task ClosingCash_ReportedZeroNeverSuppliesOtherBasis(string tuples, bool booked)
    {
        var result = await _service.ValidateAsync(ClosingBai(tuples), "bai2");
        var cash = result.ClosingCash!;
        cash.Booked.Should().Be(booked ? 0m : null);
        cash.Available.Should().Be(booked ? null : 0m);
        cash.BookedMinusAvailable.Should().BeNull();
        cash.Limitation.Should().Be(booked ? "available-not-reported" : "booked-not-reported");
    }

    [Fact]
    public async Task ClosingCash_NoProjectionAfterAccountMismatchTruncationConflictOrCancellation()
    {
        var source = ClosingBai("015,100,,,045,90,,");
        foreach (var invalid in new[]
        {
            source with { ExternalAccountId = "other" },
            source with { Content = source.Content[..^16] },
            ClosingBai("015,100,,,045,90,,,045,91,,")
        })
        {
            var result = await _service.ValidateAsync(invalid, "bai2");
            result.IsValid.Should().BeFalse();
            result.ClosingCash.Should().BeNull();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.ValidateAsync(source, "bai2", new CancellationToken(true)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("2026-05-30", "USD", "7", "incompatible-date-or-currency")]
    [InlineData("2026-05-31", "EUR", "7", "incompatible-date-or-currency")]
    [InlineData("2026-05-31", "USD", "1.00000000000000000000000000001", "invalid-or-unsupported-closing-balance")]
    [InlineData("2026-05-31", "USD", "1,25", "invalid-or-unsupported-closing-balance")]
    [InlineData("2026-05-31", "USD", "7", "multiple-balances")]
    [InlineData("2026-05-31", "USD", "7", "ambiguous-account-or-metadata")]
    public async Task ClosingCash_UnusableAvailabilityNeverChangesBookedImport(string date, string currency, string amount, string reason)
    {
        var available = $"<Bal><Tp><CdOrPrtry><Cd>CLAV</Cd></CdOrPrtry></Tp><Amt Ccy=\"{currency}\">{amount}</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>{date}</Dt></Dt></Bal>";
        var xml = $"""
            <Document><BkToCstmrStmt><Stmt><Acct><Id><Othr><Id>FUND-A</Id></Othr></Id><Ccy>USD</Ccy></Acct>
            <Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt>10</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>2026-05-31</Dt></Dt></Bal>
            {available}{(reason == "multiple-balances" ? available : "")}
            </Stmt></BkToCstmrStmt></Document>
            """;
        if (reason == "ambiguous-account-or-metadata")
            xml = xml.Replace("</Acct>", "<Ccy>EUR</Ccy></Acct>", StringComparison.Ordinal);
        var document = new StatementSourceDocument("bank.053", Encoding.UTF8.GetBytes(xml));
        var result = await _service.ValidateAsync(document, "camt053");
        result.IsValid.Should().BeTrue();
        result.RecordCount.Should().Be(1);
        result.ClosingCash!.Limitation.Should().Be(reason);
        result.ClosingCash.BookedMinusAvailable.Should().BeNull();
        var preview = await _service.PreviewAsync(document, "camt053");
        preview.RecordCount.Should().Be(1);
    }

    private static StatementSourceDocument ClosingBai(string tuples) => new("bank.bai", Encoding.UTF8.GetBytes($"""
        01,BANK,MERIDIAN,260531,0800,1,,,2/
        02,MERIDIAN,BANK,1,260531,,KWD,2/
        03,FUND-A,KWD,{tuples}/
        49,0,2/
        98,0,1,4/
        99,0,1,6/
        """));
}
