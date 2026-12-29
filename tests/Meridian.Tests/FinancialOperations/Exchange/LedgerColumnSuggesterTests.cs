using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;
using Xunit;

namespace Meridian.Tests.FinancialOperations.Exchange;

/// <summary>Suggestions rest on known heading names only. A wrong one would put amounts in the wrong place.</summary>
public sealed class LedgerColumnSuggesterTests
{
    private static string Journal(params string[] columns) => Text(LedgerColumnSuggester.ForJournal(columns));
    private static string TrialBalance(params string[] columns) => Text(LedgerColumnSuggester.ForTrialBalance(columns));
    private static string Text(IEnumerable<LedgerColumnSuggestionDto> suggestions) =>
        string.Join("; ", suggestions.Select(suggestion => $"{suggestion.Field}={string.Join('|', suggestion.Columns)}"));

    [Fact]
    public void DocumentedJournalHeadingsMatchWhateverTheirCaseAndPunctuation()
    {
        // QuickBooks Online's journal template, then NetSuite's documented journal CSV.
        Journal("Journal No.", "Journal Date", "Account Name", "Debits", "Credits", "Description", "Currency").Should().Be(
            "journalIdColumn=Journal No.; accountingDateColumn=Journal Date; accountColumn=Account Name; debitColumn=Debits; " +
            "creditColumn=Credits; currencyColumn=Currency; lineMemoColumn=Description");
        Journal("External ID", "Date", "Journal Entry-Line: Account", "Debit", "Credit", "Memo").Should().Be(
            "journalIdColumn=External ID; accountingDateColumn=Date; accountColumn=Journal Entry-Line: Account; debitColumn=Debit; " +
            "creditColumn=Credit; lineMemoColumn=Memo");
        Journal("je_id", "posting_date", "gl_account", "AMOUNT (DEBIT)", "Amount (Credit)", "CCY").Should().Be(
            "journalIdColumn=je_id; accountingDateColumn=posting_date; accountColumn=gl_account; debitColumn=AMOUNT (DEBIT); " +
            "creditColumn=Amount (Credit); currencyColumn=CCY");
    }

    [Fact]
    public void SeveralMatchesAreAllListedAndARepeatedHeadingIsNot()
    {
        Journal("Date", "Posting Date", "Account No.", "Account", "Debit", "debit ").Should().Be(
            "accountingDateColumn=Date|Posting Date; accountColumn=Account No.|Account");
        Journal("", " ").Should().BeEmpty();
    }

    [Fact]
    public void ASimilarSpellingOrAnAmountThatStatesItsScopeIsNotSuggested()
    {
        Journal("Rate", "Debot", "Accounts Receivable", "Num", "Created Date").Should().BeEmpty();
        TrialBalance("Account", "Closing Balance", "YTD Debit", "Period Credit", "Opening Balance").Should().BeEmpty();
        TrialBalance("Account #", "Account Description", "Type", "Currency Code", "Balance", "As of Date").Should().Be(
            "account_code=Account #; account_name=Account Description; account_type=Type; currency=Currency Code; balance=Balance; as_of_date=As of Date");
    }

    [Fact]
    public void EachHeadingSuggestsOneFieldAndEachFieldIsOneTheProfileHas()
    {
        var profile = typeof(JournalFileImportProfileDto).GetProperties().Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name));
        string[] headings = ["Journal", "Date", "Account", "Debit", "Credit", "Amount", "Currency", "Journal Memo", "Memo"];
        var suggestions = LedgerColumnSuggester.ForJournal(headings);
        suggestions.Select(suggestion => suggestion.Field).Should().OnlyHaveUniqueItems().And.BeSubsetOf(profile);
        suggestions.SelectMany(suggestion => suggestion.Columns).Should().Equal(headings);
    }

    [Fact]
    public void TheInspectorItselfStillProposesNoMeaning()
    {
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("Journal,Date,Debit\nJE-1,2026-03-31,5\n"));
        LedgerFileInspector.Inspect(new InspectLedgerFileRequestDto(content), 1024).Suggestions.Should().BeEmpty();
    }
}
