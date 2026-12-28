using System.Text;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;

namespace Meridian.Tests.FinancialOperations.Exchange;

/// <summary>
/// File interpretation under an explicit profile. Expected amounts are written out by hand from
/// the synthetic fixtures, never computed by the code under test.
/// </summary>
public sealed class JournalFileStagingTests
{
    private static JournalFileImportProfileDto DebitCreditProfile(params (string External, string Path)[] map) => new(
        ProfileId: "synthetic-gl",
        Revision: 1,
        SourceNamespace: "synthetic-gl",
        JournalIdColumn: "je_id",
        AccountingDateColumn: "posting_date",
        AccountColumn: "gl_account",
        AmountConvention: JournalFileAmountConventionDto.DebitCreditColumns,
        DateFormats: ["yyyy-MM-dd"],
        AccountMappings: (map.Length == 0
            ? new[] { ("1200", "Assets:Investments"), ("1000", "Assets:Cash"), ("5100", "Expenses:Commissions") }
            : map).Select(pair => new JournalFileAccountMappingDto(pair.Item1, pair.Item2)).ToArray(),
        DebitColumn: "debit",
        CreditColumn: "credit",
        CurrencyColumn: "ccy",
        LineMemoColumn: "memo");

    private static byte[] Csv(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");

    private const string Header = "je_id,posting_date,gl_account,debit,credit,ccy,memo";

    [Fact]
    public void Stage_PurchaseWithCommission_KeepsGrossCommissionAndCashAsSeparateLines()
    {
        // Fixture A: 100 shares at 10 = 1,000 gross; 5 commission; 1,005 cash out.
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-1,2026-03-31,1200,1000.00,,USD,Buy 100 EXAMPLE-EQUITY @ 10",
            "JE-1,2026-03-31,5100,5.00,,USD,Commission",
            "JE-1,2026-03-31,1000,,1005.00,USD,Cash settlement"));

        result.SchemaCompatible.Should().BeTrue();
        var journal = result.Journals.Should().ContainSingle().Subject;
        journal.IsValid.Should().BeTrue();
        journal.Currency.Should().Be("USD");
        journal.AccountingDate.Should().Be(new DateOnly(2026, 3, 31));
        journal.TotalDebits.Should().Be(1005m);
        journal.TotalCredits.Should().Be(1005m);
        journal.Lines.Select(line => (line.AccountPath, line.Side, line.Amount)).Should().Equal(
            ("Assets:Investments", AccountingTemplateLineSideDto.Debit, 1000m),
            ("Expenses:Commissions", AccountingTemplateLineSideDto.Debit, 5m),
            ("Assets:Cash", AccountingTemplateLineSideDto.Credit, 1005m));
    }

    [Fact]
    public void Stage_PenceCurrencyColumn_IsRefusedInsteadOfPostedAsPounds()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-1,2026-03-31,1200,250,,GBp,Buy",
            "JE-1,2026-03-31,1000,,250,GBp,Cash"));

        var journal = result.Journals.Should().ContainSingle().Subject;
        journal.IsValid.Should().BeFalse();
        journal.Currency.Should().NotBe("GBP");
        journal.Issues.Where(issue => issue.Code == "currency-minor-unit").Should().HaveCount(2)
            .And.OnlyContain(issue => issue.Message.Contains("GBp"));
    }

    [Fact]
    public void Stage_JournalMixingPenceAndPounds_ReportsNoPoundTotal()
    {
        var journal = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-1,2026-03-31,1200,250,,GBp,Buy",
            "JE-1,2026-03-31,1000,,250,GBP,Cash")).Journals.Should().ContainSingle().Subject;

        journal.IsValid.Should().BeFalse();
        (journal.Currency, journal.TotalDebits, journal.TotalCredits).Should().Be((null, null, null));
    }

    [Theory]
    [InlineData("GBp")]
    [InlineData("GBX")]
    [InlineData("ZAr")]
    public void Stage_ProfileFixedToAMinorUnit_IsRefused(string currency)
    {
        var profile = DebitCreditProfile() with { CurrencyColumn = null, FixedCurrency = currency };
        var stage = () => JournalFileStaging.Stage(profile, Csv("je_id,posting_date,gl_account,debit,credit,memo",
            "JE-1,2026-03-31,1200,250,,Buy", "JE-1,2026-03-31,1000,,250,Cash"));

        stage.Should().Throw<ArgumentException>().WithMessage($"*{currency}*");
        JournalFileStaging.ProfileFingerprint(JournalFileStaging.Normalize(profile with { FixedCurrency = "gbp" }))
            .Should().Be(JournalFileStaging.ProfileFingerprint(JournalFileStaging.Normalize(profile with { FixedCurrency = "GBP" })),
                "an ordinary fixed currency keeps the fingerprint its retained previews used");
    }

    [Fact]
    public void Stage_UnbalancedJournal_IsRejectedWithTheDifferenceAndNeverPlugged()
    {
        // Fixture E: debit 10,000 against credit 9,500.
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-2,2026-03-31,1200,10000,,USD,Buy",
            "JE-2,2026-03-31,1000,,9500,USD,Cash"));

        var journal = result.Journals.Single();
        journal.IsValid.Should().BeFalse();
        journal.Issues.Should().ContainSingle(issue => issue.Code == "journal-unbalanced")
            .Which.Message.Should().Contain("500");
        journal.Lines.Should().HaveCount(2, "the source lines stay inspectable; nothing is added to force balance");
    }

    [Theory]
    [InlineData(JournalFileAmountConventionDto.SignedAmountDebitPositive, "1000", "-1000", AccountingTemplateLineSideDto.Debit)]
    [InlineData(JournalFileAmountConventionDto.SignedAmountCreditPositive, "-1000", "1000", AccountingTemplateLineSideDto.Debit)]
    public void Stage_SignedAmounts_FollowTheDeclaredConventionOnly(JournalFileAmountConventionDto convention,
        string investmentAmount, string cashAmount, AccountingTemplateLineSideDto investmentSide)
    {
        var profile = DebitCreditProfile() with
        {
            AmountConvention = convention,
            DebitColumn = null,
            CreditColumn = null,
            AmountColumn = "amount"
        };
        var result = JournalFileStaging.Stage(profile, Csv("je_id,posting_date,gl_account,amount,ccy,memo",
            $"JE-3,2026-03-31,1200,{investmentAmount},USD,",
            $"JE-3,2026-03-31,1000,{cashAmount},USD,"));

        var journal = result.Journals.Single();
        journal.IsValid.Should().BeTrue();
        journal.Lines.Single(line => line.ExternalAccount == "1200").Side.Should().Be(investmentSide);
        journal.Lines.Should().OnlyContain(line => line.Amount == 1000m);
    }

    [Fact]
    public void Stage_SameEconomicsUnderOppositeConventions_HashToTheSameSourceContent()
    {
        var debitPositive = DebitCreditProfile() with { AmountConvention = JournalFileAmountConventionDto.SignedAmountDebitPositive, DebitColumn = null, CreditColumn = null, AmountColumn = "amount" };
        var creditPositive = debitPositive with { AmountConvention = JournalFileAmountConventionDto.SignedAmountCreditPositive };
        var a = JournalFileStaging.Stage(debitPositive, Csv("je_id,posting_date,gl_account,amount,ccy,memo", "J,2026-01-02,1200,50,USD,", "J,2026-01-02,1000,-50,USD,"));
        var b = JournalFileStaging.Stage(creditPositive, Csv("je_id,posting_date,gl_account,amount,ccy,memo", "J,2026-01-02,1000,50,USD,", "J,2026-01-02,1200,-50.00,USD,"));

        a.Journals.Single().ContentSha256.Should().Be(b.Journals.Single().ContentSha256,
            "row order, trailing zeros and the file's sign convention are presentation, not economics");
    }

    [Fact]
    public void Stage_MixedCurrencyJournal_IsRejectedAndCurrenciesAreNeverSummedTogether()
    {
        // Fixture C: USD 100 and EUR 50 must never become 150 of anything.
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-4,2026-03-31,1200,100,,USD,",
            "JE-4,2026-03-31,1000,,100,USD,",
            "JE-4,2026-03-31,1200,50,,EUR,",
            "JE-4,2026-03-31,1000,,50,EUR,"));

        var journal = result.Journals.Single();
        journal.Issues.Should().Contain(issue => issue.Code == "journal-mixed-currency");
        journal.Currency.Should().BeNull();
        journal.TotalDebits.Should().BeNull("there is no single currency to total in");
    }

    [Theory]
    [InlineData("1,000.00", "amount-format")]
    [InlineData("(1000)", "amount-format")]
    [InlineData("$1000", "amount-format")]
    [InlineData("1E3", "amount-format")]
    [InlineData("=1000+0", "amount-format")]
    public void Stage_AmbiguousAmountNotation_IsRejectedNotGuessed(string debit, string expectedCode)
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            $"JE-5,2026-03-31,1200,\"{debit}\",,USD,",
            "JE-5,2026-03-31,1000,,1000,USD,"));

        result.Journals.Single().Issues.Should().Contain(issue => issue.Code == expectedCode && issue.RowNumber == 2);
    }

    [Fact]
    public void Stage_BlankAmountsAndMissingCurrencyOrDate_AreReportedAsMissingNotZero()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-6,,1200,,,,",
            "JE-6,2026-03-31,1000,,0,USD,"));

        var codes = result.Journals.Single().Issues.Select(issue => issue.Code).ToArray();
        codes.Should().Contain(["accounting-date-missing", "currency-missing", "amount-missing", "amount-zero"]);
    }

    [Fact]
    public void Stage_UnmappedAccount_IsListedAndNotMatchedBySimilarity()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(("1000", "Assets:Cash")), Csv(Header,
            "JE-7,2026-03-31,1000 ,100,,USD,",
            "JE-7,2026-03-31,10000,,100,USD,"));

        result.UnmappedAccounts.Should().Equal("10000");
        result.Journals.Single().Issues.Should().ContainSingle(issue => issue.Code == "account-unmapped");
    }

    [Fact]
    public void Stage_ProfileNoLongerMatchingTheSourceSchema_StagesNothing()
    {
        // Fixture F, file side: the source renamed "debit" to "dr".
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(
            "je_id,posting_date,gl_account,dr,credit,ccy,memo",
            "JE-8,2026-03-31,1200,100,,USD,"));

        result.SchemaCompatible.Should().BeFalse();
        result.Journals.Should().BeEmpty();
        result.FileIssues.Should().ContainSingle(issue => issue.Code == "column-missing" && issue.Column == "debit");
        result.NotCarriedColumns.Should().Contain("dr");
    }

    [Fact]
    public void ProfileFingerprint_ChangesWithAnyMappingRevision()
    {
        var original = DebitCreditProfile();
        var remapped = original with
        {
            AccountMappings = original.AccountMappings.Select(mapping => mapping.ExternalAccount == "5100"
                ? mapping with { AccountPath = "Assets:Investments" } : mapping).ToArray()
        };

        JournalFileStaging.ProfileFingerprint(remapped).Should().NotBe(JournalFileStaging.ProfileFingerprint(original));
        JournalFileStaging.ProfileFingerprint(original with { }).Should().Be(JournalFileStaging.ProfileFingerprint(original));
    }

    [Fact]
    public void ValidateProfile_RefusesProfilesThatLeaveSemanticsUnstated()
    {
        var profile = DebitCreditProfile();
        var noCurrency = () => JournalFileStaging.ValidateProfile(profile with { CurrencyColumn = null });
        var twoCurrencies = () => JournalFileStaging.ValidateProfile(profile with { FixedCurrency = "USD" });
        var commaClash = () => JournalFileStaging.ValidateProfile(profile with { DecimalStyle = JournalFileDecimalStyleDto.CommaDecimal });
        var conflictingMap = () => JournalFileStaging.ValidateProfile(profile with
        {
            AccountMappings = [new("1000", "Assets:Cash"), new("1000", "Assets:Broker")]
        });

        noCurrency.Should().Throw<ArgumentException>();
        twoCurrencies.Should().Throw<ArgumentException>();
        commaClash.Should().Throw<ArgumentException>();
        conflictingMap.Should().Throw<ArgumentException>().WithMessage("*1000*");
    }

    [Fact]
    public void Stage_SemicolonFileWithCommaDecimals_ReadsExactAmounts()
    {
        var profile = DebitCreditProfile() with { Delimiter = ';', DecimalStyle = JournalFileDecimalStyleDto.CommaDecimal, DateFormats = ["dd.MM.yyyy"] };
        var result = JournalFileStaging.Stage(profile, Csv(
            "je_id;posting_date;gl_account;debit;credit;ccy;memo",
            "JE-9;31.03.2026;1200;1234,56;;EUR;\"Kauf; Teil 1\"",
            "JE-9;31.03.2026;1000;;1234,56;EUR;"));

        var journal = result.Journals.Single();
        journal.IsValid.Should().BeTrue();
        journal.TotalDebits.Should().Be(1234.56m);
        journal.Lines[0].Memo.Should().Be("Kauf; Teil 1");
    }

    [Fact]
    public void Stage_MalformedOrHostileFiles_FailClosed()
    {
        JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header, "JE,2026-03-31,1200,\"unterminated,,USD,"))
            .FileIssues.Should().ContainSingle(issue => issue.Code == "file-malformed");
        JournalFileStaging.Stage(DebitCreditProfile(), [0xFF, 0xFE, 0x00, 0x41])
            .FileIssues.Should().ContainSingle(issue => issue.Code == "file-encoding");
        JournalFileStaging.Stage(DebitCreditProfile(), new byte[JournalFileStaging.MaxFileBytes + 1])
            .FileIssues.Should().ContainSingle(issue => issue.Code == "file-too-large");
    }

    [Fact]
    public void RejectedRowsCsv_HandsBackOnlyRejectedRows_WithFormulaTextNeutralised()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-OK,2026-03-31,1200,100,,USD,fine",
            "JE-OK,2026-03-31,1000,,100,USD,fine",
            "JE-BAD,2026-03-31,1200,100,,USD,=HYPERLINK(\"http://x\")",
            "JE-BAD,2026-03-31,1000,,90,USD,short"));

        var bad = result.Journals.Single(journal => journal.ExternalJournalId == "JE-BAD");
        var csv = JournalFileStaging.BuildRejectedRowsCsv(result.Headers, [(bad.SourceRows, bad.Issues)], result.FileIssues, result.UnattributedRejectedRows);

        var rows = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        rows.Should().HaveCount(3, "a header and the two rows of the one rejected journal; accepted rows are not resubmitted");
        rows[0].Should().EndWith($"{JournalFileStaging.IssueColumnCodes},{JournalFileStaging.IssueColumnMessages}");
        csv.Should().NotContain("JE-OK");
        csv.Should().Contain("'=HYPERLINK").And.Contain("journal-unbalanced");
    }

    [Fact]
    public void Stage_TextAfterAClosingQuote_IsRejectedNotConcatenated()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header, "JE-10,2026-03-31,1200,\"1\"00,,USD,"));

        result.FileIssues.Should().ContainSingle(issue => issue.Code == "file-malformed");
        result.Journals.Should().BeEmpty();
    }

    [Fact]
    public void Stage_ShortRowWithAReadableJournalId_RejectsItsWholeJournal()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-11,2026-03-31,1200,100,,USD,",
            "JE-11,2026-03-31,1200,50,,USD,a,b",
            "JE-11,2026-03-31,1000,,100,USD,"));

        var journal = result.Journals.Single();
        journal.IsValid.Should().BeFalse("the remaining rows balance, but the journal would be missing a line");
        journal.Issues.Should().Contain(issue => issue.Code == "row-width" && issue.RowNumber == 3);
        result.UnattributedRejectedRows.Should().BeEmpty();
    }

    [Fact]
    public void Stage_JournalIdsDifferingOnlyByCase_AreBothRejected()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "je-1a,2026-03-31,1200,10,,USD,", "je-1a,2026-03-31,1000,,10,USD,",
            "JE-1A,2026-03-31,1200,20,,USD,", "JE-1A,2026-03-31,1000,,20,USD,"));

        result.Journals.Should().HaveCount(2).And.OnlyContain(journal => journal.Issues.Any(issue => issue.Code == "journal-id-case-collision"));
    }

    [Fact]
    public void Stage_AmountBeyondExactDecimalPrecision_IsRejectedNotRounded()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile(), Csv(Header,
            "JE-12,2026-03-31,1200,1234567890.12345678901234567890,,USD,",
            "JE-12,2026-03-31,1000,,1234567890.12345678901234567890,USD,"));

        result.Journals.Single().Issues.Should().Contain(issue => issue.Code == "amount-precision");
    }

    [Fact]
    public void Stage_ProfileColumnNamesWithSurroundingSpaces_AreTrimmedNotCrashed()
    {
        var result = JournalFileStaging.Stage(DebitCreditProfile() with { JournalIdColumn = " je_id ", LineMemoColumn = "memo " },
            Csv(Header, "JE-13,2026-03-31,1200,1,,USD,x", "JE-13,2026-03-31,1000,,1,USD,y"));

        result.Journals.Single().IsValid.Should().BeTrue();
    }

    [Fact]
    public void CorrectionIdentity_IsNotItselfAnImportIdentity()
    {
        var key = JournalFileStaging.CorrectionIdentity(Guid.NewGuid(), Guid.NewGuid());

        JournalFileStaging.IsImportIdentity(key).Should().BeFalse("a reversal must not answer for, or collide with, the imported original");
        JournalFileStaging.IsImportIdentity(JournalFileStaging.SourceIdentity("gl", "JE-1")).Should().BeTrue();
    }

    [Fact]
    public void ProposedJournalEntryId_IsStablePerScopeAndDistinctAcrossNamespaces()
    {
        var book = Guid.Parse("0f6a3c2e-1111-4b2b-9c3d-000000000001");
        var a = JournalFileStaging.ProposedJournalEntryId("t", "c", "fund-a", book, JournalFileStaging.SourceIdentity("gl-one", "JE-1"));
        a.Should().Be(JournalFileStaging.ProposedJournalEntryId("t", "c", "FUND-A", book, JournalFileStaging.SourceIdentity("gl-one", "JE-1")));
        a.Should().NotBe(JournalFileStaging.ProposedJournalEntryId("t", "c", "fund-a", book, JournalFileStaging.SourceIdentity("gl-two", "JE-1")),
            "the same external number in two source systems is two different journals");
    }
}
