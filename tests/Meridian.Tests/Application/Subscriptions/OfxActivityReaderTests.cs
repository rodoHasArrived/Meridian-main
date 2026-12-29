using System.Text;
using FluentAssertions;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Tests.Reconciliation.Connectors;

namespace Meridian.Tests.Application.Subscriptions;

/// <summary>
/// OFX statements through the account-activity stager. Expected values are read off the OFX text by hand.
/// </summary>
public sealed class OfxActivityReaderTests
{
    private static AccountActivityStage Stage(string content, AccountActivityProfileRecord? profile = null)
        => AccountActivityStager.Stage(Encoding.UTF8.GetBytes(content), "statement.ofx", profile ?? AccountActivityProfiles.OfxRecord,
            AccountActivityRegisterSnapshot.Empty, "tenant-a", "company-a", "operator", DateTimeOffset.UnixEpoch);

    /// <summary>SGML style: leaf tags are not closed.</summary>
    private static string Investment(params string[] transactions) =>
        "OFXHEADER:100\nDATA:OFXSGML\nVERSION:102\n\n<OFX><INVSTMTMSGSRSV1><INVSTMTTRNRS><INVSTMTRS><DTASOF>20261231<CURDEF>USD"
        + "<INVACCTFROM><BROKERID>broker.example<ACCTID>ACCT-7</INVACCTFROM><INVTRANLIST><DTSTART>20261201<DTEND>20261231"
        + string.Concat(transactions) + "</INVTRANLIST></INVSTMTRS></INVSTMTTRNRS></INVSTMTMSGSRSV1></OFX>";

    private static string Header(string id, string settle = "<DTSETTLE>20261204") => $"<INVTRAN><FITID>{id}<DTTRADE>20261202120000.000[-5:EST]{settle}</INVTRAN>";
    private const string Security = "<SECID><UNIQUEID>037833100<UNIQUEIDTYPE>CUSIP</SECID>";

    [Fact]
    public void GoldenInvestmentStatement_ReadsTradesWithChargesSplitFromTheTotal_AndSkipsPositions()
    {
        var stage = Stage(Encoding.UTF8.GetString(StatementConnectorTestData.ReadFixture("ofx-211-investment.ofx")));

        stage.Diagnostics.Where(d => d.Severity == HoldingsDiagnosticSeverity.Blocking).Should().BeEmpty();
        stage.Status.Should().Be(ActivityStageStatus.Ready);
        (stage.AccountId, stage.SourceSystem).Should().Be(("FUND-A-INV", "ofx"));
        stage.Rows.Should().HaveCount(2, "two positions are not activity");
        stage.Diagnostics.Should().Contain(d => d.Code == "OfxHoldingsNotRead" && d.Message.StartsWith("2 "));
        var buy = stage.Rows[0];
        (buy.ActivityType, buy.InstrumentIdType, buy.InstrumentId, buy.Quantity, buy.Price).Should().Be((AccountActivityType.Buy, "CUSIP", "037833100", 100m, 187.25m));
        (buy.GrossAmount, buy.Fees, buy.NetCashAmount, buy.Currency, buy.SourceTransactionId).Should().Be((18725.00m, 1.05m, -18726.05m, "USD", "I1-20260605-1"));
        (buy.TradeDate, buy.SettlementDate).Should().Be((new DateOnly(2026, 6, 5), new DateOnly(2026, 6, 9)));
        var sell = stage.Rows[1];
        (sell.ActivityType, sell.Quantity, sell.GrossAmount, sell.Fees, sell.NetCashAmount).Should().Be((AccountActivityType.Sell, 50m, 20605.00m, 1.02m, 20603.98m));
    }

    [Fact]
    public void Reinvestment_IsIncomeAndAPurchaseThatTogetherMoveNoCash()
    {
        var stage = Stage(Investment($"<REINVEST>{Header("R-1")}{Security}<INCOMETYPE>DIV<TOTAL>-50.00<SUBACCTSEC>CASH<UNITS>2<UNITPRICE>25</REINVEST>"));

        stage.Status.Should().Be(ActivityStageStatus.Ready);
        stage.Rows.Select(row => (row.SourceTransactionId, row.ActivityType, row.NetCashAmount, row.Quantity)).Should().Equal(
            ("R-1:income", AccountActivityType.Dividend, 50.00m, null), ("R-1:buy", AccountActivityType.Buy, -50.00m, 2m));
    }

    [Fact]
    public void SplitTransferExpenseAndCash_AreAllRead()
    {
        var stage = Stage(Investment(
            $"<SPLIT>{Header("S-1")}{Security}<SUBACCTSEC>CASH<OLDUNITS>100<NEWUNITS>400<NUMERATOR>4<DENOMINATOR>1<FRACCASH>1.25</SPLIT>",
            // A transfer also names the other account; it must not displace the statement's own.
            $"<TRANSFER>{Header("X-1")}{Security}<SUBACCTSEC>CASH<UNITS>-30<TFERACTION>OUT<POSTYPE>LONG<INVACCTFROM><BROKERID>other<ACCTID>OTHER</INVACCTFROM></TRANSFER>",
            $"<INVEXPENSE>{Header("E-1")}{Security}<TOTAL>-9.99</INVEXPENSE>",
            "<INVBANKTRAN><STMTTRN><TRNTYPE>XFER<DTPOSTED>20261205<TRNAMT>-250.00<FITID>B-1<NAME>Wire &amp; out</STMTTRN><SUBACCTFUND>CASH</INVBANKTRAN>"));

        stage.Diagnostics.Where(d => d.Severity == HoldingsDiagnosticSeverity.Blocking).Should().BeEmpty();
        stage.AccountId.Should().Be("ACCT-7");
        var split = stage.Rows[0];
        (split.ActivityType, split.Quantity, split.SplitFrom, split.SplitTo).Should().Be((AccountActivityType.CorporateAction, 300m, 1m, 4m));
        (stage.Rows[1].SourceTransactionId, stage.Rows[1].NetCashAmount).Should().Be(("S-1:fraction", 1.25m));
        (stage.Rows[2].ActivityType, stage.Rows[2].Quantity).Should().Be((AccountActivityType.TransferOut, 30m));
        (stage.Rows[3].ActivityType, stage.Rows[3].NetCashAmount).Should().Be((AccountActivityType.Fee, -9.99m));
        (stage.Rows[4].ActivityType, stage.Rows[4].NetCashAmount, stage.Rows[4].TradeDate, stage.Rows[4].SettlementDate)
            .Should().Be((AccountActivityType.Withdrawal, -250.00m, new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5)));
        stage.Rows[4].SourceValues.Should().Contain("Wire & out");
    }

    [Fact]
    public void WhatTheContractCannotCarry_IsRejectedWithItsReason_NotImportedWithoutIt()
    {
        var stage = Stage(Investment(
            $"<BUYSTOCK><INVBUY>{Header("OK-1")}{Security}<UNITS>1<UNITPRICE>10<TOTAL>-10.00</INVBUY><BUYTYPE>BUY</BUYSTOCK>",
            $"<BUYDEBT><INVBUY>{Header("A-1")}{Security}<UNITS>1<UNITPRICE>10<TOTAL>-10.50</INVBUY><ACCRDINT>0.50</BUYDEBT>",
            $"<SELLSTOCK><INVSELL>{Header("A-2")}{Security}<UNITS>-1<UNITPRICE>10<TOTAL>10.00</INVSELL><SELLTYPE>SELLSHORT</SELLSTOCK>",
            $"<INCOME>{Header("A-3")}{Security}<INCOMETYPE>DIV<TOTAL>8.50<CURRENCY><CURRATE>1.1<CURSYM>EUR</CURRENCY></INCOME>",
            $"<JRNLFUND>{Header("A-4")}<SUBACCTTO>MARGIN<SUBACCTFROM>CASH<TOTAL>5.00</JRNLFUND>",
            "<INVBANKTRAN><STMTTRN><TRNTYPE>CREDIT<DTPOSTED>20261205<TRNAMT>5.00<FITID>A-5<CORRECTFITID>OLD<CORRECTACTION>REPLACE</STMTTRN></INVBANKTRAN>"));

        stage.Status.Should().Be(ActivityStageStatus.ReadyWithExclusions);
        stage.Rows.Should().HaveCount(6, "no transaction is skipped silently");
        stage.Rows.Where(row => row.Disposition == ActivityRowDisposition.Accepted).Select(row => row.SourceTransactionId).Should().Equal("OK-1");
        stage.Diagnostics.Where(d => d.Severity == HoldingsDiagnosticSeverity.Blocking).Select(d => (d.RowNumber, d.Code)).Should().BeEquivalentTo(new (int?, string)[]
        {
            (2, "OfxComponentNotSplit"), (3, "UnsupportedActivityType"), (4, "OfxCurrencyConversion"), (5, "UnsupportedActivityType"), (6, "OfxCorrection")
        });
    }

    [Fact]
    public void CanonicalProfile_RefusesAnOfxFile_AndTheOfxProfileCannotBeRedefined()
    {
        Stage(Investment(), AccountActivityProfiles.CanonicalRecord).Diagnostics.Should().Contain(d => d.Code == "ProfileNotForOfx");
        AccountActivityProfiles.Validate(AccountActivityProfiles.Ofx).Should().ContainSingle().Which.Should().Contain("built in");
    }

    [Fact]
    public void CustomProfile_ReadsOfxUnderItsOwnConventionsAndCodes()
    {
        var profile = AccountActivityProfiles.Ofx with
        {
            ProfileId = "my-broker",
            DateFormat = "dd.MM.yyyy",
            DecimalConvention = HoldingsDecimalConvention.Comma,
            Delimiter = ';',
            ActivityTypeValues = new Dictionary<string, string> { ["BANK.CREDIT.IN"] = "deposit" }
        };
        var record = new AccountActivityProfileRecord(profile, 1, AccountActivityProfiles.Hash(profile), "operator", DateTimeOffset.UnixEpoch);

        var row = Stage(Investment("<INVBANKTRAN><STMTTRN><TRNTYPE>CREDIT<DTPOSTED>20261205<TRNAMT>1234.50<FITID>B-1</STMTTRN></INVBANKTRAN>"), record).Rows.Single();

        (row.Disposition, row.ActivityType, row.NetCashAmount, row.TradeDate).Should()
            .Be((ActivityRowDisposition.Accepted, AccountActivityType.Deposit, 1234.50m, new DateOnly(2026, 12, 5)));
    }
}
