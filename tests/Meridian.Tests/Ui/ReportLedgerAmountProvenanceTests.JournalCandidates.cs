using FluentAssertions;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    [Fact]
    public async Task FinancialCorrection_CandidatesRequireOriginalPeriodBookCompletePostingAndAccess()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var income = Activity(fixture, 3, 80m, LedgerAccounts.DividendIncome);
        var original = ControlManifest(fixture, "original", [fixture.Opening, income]);
        var scope = ReportingLedgerPopulationSnapshot.ReadCertified(original).Scope;
        var book = scope.LedgerBookId;
        var period = scope.PeriodId;
        var journal = income.Entry.JournalEntryId;
        var reader = MovementReader(original, ControlManifest(fixture, "earlier", [fixture.Opening]));
        (await reader.ListJournalCandidatesAsync(book, period, journal, fixture.Access))
            .Should().ContainSingle(row => row.RunId == original.RunId);
        (await reader.ListJournalCandidatesAsync(book, Guid.NewGuid(), journal, fixture.Access)).Should().BeEmpty();
        (await reader.ListJournalCandidatesAsync(Guid.NewGuid(), period, journal, fixture.Access)).Should().BeEmpty();
        (await reader.ListJournalCandidatesAsync(book, period, Guid.NewGuid(), fixture.Access)).Should().BeEmpty();
        (await reader.ListJournalCandidatesAsync(book, period, journal, fixture.Access with { CompanyId = "foreign" }))
            .Should().BeEmpty();
    }
}
