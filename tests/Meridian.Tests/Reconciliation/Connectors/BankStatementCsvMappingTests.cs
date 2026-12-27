using System.Text;
using FluentAssertions;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using NSubstitute;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Xunit;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed class BankStatementCsvMappingTests : IDisposable
{
    private readonly string _root = StatementConnectorTestData.CreateTempRoot("bank_csv_review");
    private readonly StatementMappingProfileCatalog _catalog;
    private readonly CsvStatementConnector _connector;
    private const string Header = "transaction_date,amount,currency,transaction_type,description,transaction_id\n";

    public BankStatementCsvMappingTests()
    {
        _catalog = new(new FileStatementMappingProfileStore(_root));
        _connector = new(_catalog);
    }

    private Task<StatementParseResult> Parse(string csv, string profile = StatementBuiltInProfiles.BankCsvV1ProfileId) =>
        _connector.ParseAsync(new("bank.csv", Encoding.UTF8.GetBytes(csv), profile, "ACCT"));

    [Fact]
    public async Task BankProfile_UsesOnlyDeclaredAliasesRetainsSourceAndExactBalances()
    {
        const string text = """"
            booking_date,amount,currency,transaction_type,description,value_date,reference,closing_balance,counterparty,statement_date,statement_revision,line_sequence
            2026-02-02,-12.000004,usd,wire,"Fee, international",2026-02-03,REF,98765432101234.999996,Synthetic,2026-02-28,2,9
            2026-02-01,100.25,usd,ach,"ACME ""Inc""",2026-02-01,CR,98765432101247.000000,Bank,2026-02-28,2,4
            """";
        var result = await Parse(text);
        result.Issues.Should().BeEmpty();
        result.ColumnMappings[0].Confidence.Should().Be(StatementMappingConfidence.Alias);
        result.Records[0].Description.Should().Be("Fee, international");
        result.Records[0].SettlementDate.Should().Be(new DateOnly(2026, 2, 3));
        var row = result.Records[0].BankSource!;
        (row.RowNumber, row.Sequence, row.Reference, row.Counterparty).Should().Be((2, 9, "REF", "Synthetic"));
        var totals = result.BankStatement!;
        totals.ClosingBalance.Should().Be(98765432101234.999996m);
        totals.StatementDate.Should().Be(new DateOnly(2026, 2, 28));
        (totals.Revision, totals.Inflows, totals.Outflows, totals.Currency).Should().Be((2, 100.25m, 12.000004m, "USD"));
        (await Parse(text)).BankStatement.Should().Be(totals);
    }

    [Fact]
    public async Task BankProfile_PenceRow_IsRefusedInsteadOfReadAsPounds()
    {
        var result = await Parse(Header + "2026-02-02,250,GBp,wire,Transfer,A");

        result.Records.Should().BeEmpty();
        result.Issues.Should().ContainSingle(issue => issue.Code == "BANK_ROW_INVALID" && issue.Field == "Currency")
            .Which.Message.Should().Contain("GBp").And.Contain("pence sterling");
    }

    [Fact]
    public async Task BankPreview_NeverClosesBeforeTheLastBooking()
    {
        const string csv = "transaction_date,amount,currency,transaction_type,description,value_date";
        const string row = "2026-02-04,5.10,USD,ach,Transfer,2026-02-02";
        (await Parse(csv + "\n" + row)).BankStatement!.StatementDate.Should().Be(new DateOnly(2026, 2, 4));
        var conflict = await Parse(csv + ",statement_date\n" + row + ",2026-02-03");
        conflict.Issues.Should().Contain(i => i.Code == "BANK_DATE_CONFLICT");
        conflict.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task BankProfile_DeduplicatesOnlyIdenticalExplicitIdsAndPreservesPhysicalLineage()
    {
        const string row = "2026-02-02,10,USD,wire,Transfer,";
        var result = await Parse(Header + string.Join('\n', row + "A", row + "A", row + "B", row, row));
        result.HasErrors.Should().BeFalse();
        var totals = result.BankStatement!;
        (totals.Received, totals.Accepted, totals.Duplicates, totals.Inflows).Should().Be((5, 4, 1, 40m));
        result.BankDuplicates[3].Should().Be(2);
        result.CsvSourceLines.Should().Equal(2, 4, 5, 6);
        var conflict = await Parse(Header + row + "A\n2026-02-02,20,USD,wire,Transfer,A");
        conflict.Issues.Single().Code.Should().Be("BANK_ID_CONFLICT");
        conflict.Records.Should().BeEmpty();
    }

    [Theory]
    [InlineData("01/02/2026,20,USD,fee,Fee,A", "TradeDate")]
    [InlineData("2026-02-02,20.1234567,USD,fee,Fee,A", "CashAmount")]
    [InlineData("2026-02-02,1000000000000000000,USD,fee,Fee,A", "CashAmount")]
    [InlineData("2026-02-02,\"2,50\",USD,fee,Fee,A", "CashAmount")]
    [InlineData("2026-02-02,0.001,US,fee,Fee,A", "Currency")]
    public async Task BankProfile_BlocksAmbiguousOrLossyRowsAtField(string source, string field)
    {
        var result = await Parse(Header + "2026-02-02,1,USD,fee,Fee,B\n" + source);
        result.Issues.Should().ContainSingle(i => i.Severity == "Error" && i.Field == field && i.RowNumber == 3);
        var summary = result.BankStatement!;
        (summary.Received, summary.Accepted, summary.Rejected, summary.ClosingBalance).Should().Be((2, 1, 1, (decimal?)null));
    }

    [Theory]
    [InlineData("currency", "USD", "BANK_HEADER_INVALID")]
    [InlineData("booking_date", "2026-02-02", "BANK_AMBIGUOUS_MAPPING")]
    [InlineData("account", "OTHER", "ACCOUNT_SCOPE_MISMATCH")]
    [InlineData("statement_revision", "2", "BANK_DATE_REQUIRED")]
    public async Task BankProfile_RejectsUnsafeFileStructureAndAccountConflicts(string column, string value, string code)
    {
        var result = await Parse(Header.TrimEnd() + "," + column + "\n2026-02-02,1,USD,fee,Fee,A," + value);
        result.Records.Should().BeEmpty();
        result.Issues.Single().Code.Should().Be(code);
    }

    [Fact]
    public async Task OperatorProfile_LoadsCultureEncodingSplitAmountsVersionAndDriftFromDisk()
    {
        var document = new StatementMappingProfileDocument(1, "euro", "Euro", "csv",
            new StatementProfileCsvOptions(";") { Bank = new(4, "utf-16le") }, "de-DE", ["dd.MM.yyyy"],
            [new("TradeDate", "Datum"), new("Debit", "Soll"), new("Credit", "Haben"), new("Currency", "Währung"),
             new("Account", "Konto"), new("RunningBalance", "Saldo")], []);
        await _catalog.UpsertAsync(document);
        var restarted = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        var connector = new CsvStatementConnector(restarted);
        var source = new StatementSourceDocument("eur.csv", Encoding.Unicode.GetBytes("""
            Datum;Soll;Haben;Währung;Konto;Saldo
            03.02.2026;1.234,56;;eur;ACCT;800,50
            04.02.2026;;23,10;EUR;ACCT;823,60
            """), "euro", "ACCT");
        var result = await connector.ParseAsync(source);
        result.Records.Select(r => r.CashAmount).Should().Equal(-1234.56m, 23.10m);
        result.Records[0].TradeDate.Should().Be(new DateOnly(2026, 2, 3));
        result.BankStatement!.ProfileVersion.Should().Be(4);
        result.BankStatement.ClosingBalance.Should().Be(823.60m);
        await restarted.RecordAcceptedFingerprintAsync("euro", result.Fingerprint);
        var drift = await connector.ParseAsync(source with
        {
            Content = Encoding.Unicode.GetBytes("Datum;Soll;Haben;Währung;Konto;Zusatz\n04.02.2026;10;5;EUR;ACCT;x")
        });
        drift.BankStatement!.DriftDetected.Should().BeTrue();
        drift.Issues.Single().Field.Should().Be("CashAmount");
        drift.CsvRejectedAccounts[2].Should().Be("ACCT");
        await Assert.ThrowsAsync<InvalidDataException>(() => restarted.UpsertAsync(document with { Culture = "en-US" }));
        await restarted.UpsertAsync(document with { Culture = "en-US", Csv = document.Csv! with { Bank = new(5, "utf-16le") } });
        (await connector.ParseAsync(source)).ExecutedMappingFingerprint.Should().NotBe(result.ExecutedMappingFingerprint);
    }

    [Fact]
    public void BankProfile_RejectsRoundedAggregatesEvenWhenEachIndividualMovementFits()
    {
        var row = new StatementCanonicalRecord(StatementRecordKind.Transaction, "ACCT", "", 0, 0,
            999999999999999999.000001m, "transaction", new(2026, 2, 2));
        BankStatementCsv.TryTotal(Enumerable.Repeat(row, 100_001), true, out _).Should().BeFalse();
        BankStatementCsv.TryTotal(Enumerable.Repeat(row, 100_000), true, out var exact).Should().BeTrue();
        exact.Should().Be(99999999999999999900000.1m);
    }

    [Fact]
    public async Task RetainedReview_BindsSourceAccountMappingVersionAndBankRowEvidenceWithoutPublishing()
    {
        var template = await _catalog.FindAsync(StatementBuiltInProfiles.BankCsvV1ProfileId);
        var profile = await _catalog.UpsertAsync(template! with { ProfileId = "checking", IsBuiltIn = false });
        var workflow = Substitute.For<IStatementRunWorkflowService>();
        var service = new StatementImportService(new StatementConnectorRegistry([_connector]), _catalog, workflow, _root);
        var source = new StatementSourceDocument("bank.csv", Encoding.UTF8.GetBytes(
            Header + "2026-02-02,-20,USD,fee,Charge,F"), profile.ProfileId, "ACCT");
        var request = new StatementImportCommitRequest(source, CsvStatementConnector.ConnectorId, "custodian",
            "Synthetic", Guid.NewGuid().ToString(), "ACCT", new(2026, 2, 1), new(2026, 2, 28), null, "tester")
        {
            TenantId = "tenant",
            CompanyId = "company",
            AccountingScope = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 2, 28))
        };
        var preview = await service.PreviewReviewAsync(request);
        preview.Rows.Single().SourceRowNumber.Should().Be(2);
        preview.BankStatement!.Outflows.Should().Be(20m);
        var reviewed = request with { ReviewId = preview.ReviewId };
        await service.ValidateReviewedCommitAsync(reviewed);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CommitAsync(request));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PreviewReviewAsync(request with { PeriodStart = new(2026, 2, 10) }));
        var wrongCurrency = await service.PreviewReviewAsync(request with { Document = source with { ExpectedBankCurrency = "EUR" } });
        wrongCurrency.ReviewId.Should().BeNull();
        wrongCurrency.Issues.Single().Code.Should().Be("BANK_CURRENCY_MISMATCH");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ValidateReviewedCommitAsync(reviewed with { FundAccountId = Guid.NewGuid().ToString() }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ValidateReviewedCommitAsync(reviewed with { Document = source with { BankStatementDate = new(2026, 2, 28) } }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ValidateReviewedCommitAsync(reviewed with
            {
                Document = source with
                {
                    Content = Encoding.UTF8.GetBytes(Header + "2026-02-02,-21,USD,fee,Charge,F")
                }
            }));
        await _catalog.UpsertAsync(profile with { Csv = profile.Csv! with { Bank = new(2, SignConvention: "DebitPositive") } });
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateReviewedCommitAsync(reviewed));
        var corrected = await service.PreviewReviewAsync(request);
        corrected.BankStatement!.Inflows.Should().Be(20m);
        corrected.ReviewId.Should().NotBe(preview.ReviewId);
        workflow.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task BankProfile_RejectsEncodingMismatchMixedCurrenciesAndTruncation()
    {
        var invalid = new StatementSourceDocument("bank.csv", new byte[] { 0xFF, 0xFE, 0x61 }, StatementBuiltInProfiles.BankCsvV1ProfileId, "ACCT");
        (await _connector.ParseAsync(invalid)).Issues.Single().Code.Should().Be("BANK_ENCODING");
        const string text = Header + "2026-02-02,1,USD,fee,Fee,A\n2026-02-03,1,CAD,fee,Fee,B";
        (await Parse(text)).Issues.Single().Code.Should().Be("BANK_SCOPE_CONFLICT");
        var limited = new CsvStatementConnector(_catalog, StatementIngressLimits.Default with { MaxRecords = 1 });
        var result = await limited.ParseAsync(invalid with { Content = Encoding.UTF8.GetBytes(text) });
        result.Issues.Single().Code.Should().Be(StatementIngressLimits.TooManyRecordsCode);
        result.Records.Should().BeEmpty();
    }

    public void Dispose() => Directory.Delete(_root, true);
}
