using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Tenancy;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.DirectLending.Tests;

/// <summary>Once-only servicing controls on PostgreSQL: activation, journal posting and exception resolution.</summary>
[Trait("Category", "Integration")]
public sealed class LoanServicingControlsPostgresTests
{
    private static readonly DateOnly Start = new(2026, 3, 22);

    [DirectLendingDatabaseFact]
    public async Task ActivationPaymentPostingAndResolution_KeepTheFirstRecordedOutcome()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loan = await db.Service.CreateLoanAsync(BuildLoan());
        var loanId = loan.LoanId;
        await db.Service.ActivateLoanAsync(loanId, new ActivateLoanRequest(Start));
        var again = await db.CommandService.ActivateLoanAsync(loanId, new ActivateLoanRequest(Start.AddDays(30)));
        again.Error!.Code.Should().Be(DirectLendingErrorCode.Conflict);
        (await db.Service.GetLoanAsync(loanId))!.ActivationDate.Should().Be(Start);

        await db.Service.BookDrawdownAsync(loanId, new BookDrawdownRequest(200_000m, Start, Start, "draw-1"));
        await db.Service.PostDailyAccrualAsync(loanId, new PostDailyAccrualRequest(Start.AddDays(1)));
        var payment = new ApplyMixedPaymentRequest(5_000m, Start.AddDays(2), null, "wire-1");
        var preview = LoanPaymentPreviewCalculator.Calculate((await db.Service.GetLoanAsync(loanId))!,
            (await db.Service.GetServicingStateAsync(loanId))!, await db.Service.GetCashTransactionsAsync(loanId), payment, Start.AddDays(2));
        var recorded = await db.Service.ApplyMixedPaymentAsync(loanId, payment);
        recorded!.Balances.Should().Be(preview.BalancesAfter, "the durable command records what was previewed");

        // Each servicing event must ask for its own journal; a loan-wide key kept only loan.created's.
        var requested = (await db.Store.GetPendingOutboxMessagesAsync(100))
            .Where(message => message.Topic == "direct-lending.journal.requested").ToArray();
        var history = await db.Service.GetHistoryAsync(loanId);
        requested.Select(message => message.MessageKey).Should().BeEquivalentTo(history.Select(item => $"{loanId:D}/{item.EventId:D}"));

        var journalId = Guid.NewGuid();
        await db.Store.SaveJournalEntryAsync(new JournalEntryDto(journalId, loanId, Start, Start,
            history[^1].EventId, "loan.mixed-payment-applied", "Primary", "Mixed payment",
            DateTimeOffset.UtcNow, null, JournalEntryStatus.Draft,
            [new(Guid.NewGuid(), 1, "Cash", 5_000m, 0m, CurrencyCode.USD, null), new(Guid.NewGuid(), 2, "Loan", 0m, 5_000m, CurrencyCode.USD, null)]));
        var posted = await db.Service.PostJournalAsync(journalId);
        posted!.Status.Should().Be(JournalEntryStatus.Posted);
        await Task.Delay(20);
        (await db.Service.PostJournalAsync(journalId))!.PostedAt.Should().Be(posted.PostedAt, "a posted journal keeps its posting time");

        // A second dispatcher that read "no journal yet" before the first one drafted it saves late.
        var late = await db.Store.SaveJournalEntryAsync(posted with
        {
            PostedAt = null,
            Status = JournalEntryStatus.Draft,
            Description = "Late draft",
            Lines = [new(Guid.NewGuid(), 1, "Cash", 1m, 0m, CurrencyCode.USD, null), new(Guid.NewGuid(), 2, "Loan", 0m, 1m, CurrencyCode.USD, null)]
        });
        late.Should().BeEquivalentTo(posted, "a posted journal is returned, not rewritten");
        (await db.Service.GetJournalsAsync(loanId)).Single(journal => journal.JournalEntryId == journalId).Should().BeEquivalentTo(posted);

        var run = await db.Service.ReconcileAsync(loanId);
        var results = await db.Service.GetReconciliationResultsAsync(run!.ReconciliationRunId);
        var exception = (await db.Service.GetReconciliationExceptionsAsync())
            .First(item => results.Any(result => result.ReconciliationResultId == item.ReconciliationResultId));
        var resolution = new ResolveReconciliationExceptionRequest("Early voluntary payment", "operator-a");
        var resolved = await db.Service.ResolveReconciliationExceptionAsync(exception.ExceptionId, resolution);
        resolved!.Status.Should().Be("Resolved");
        (await db.Service.ResolveReconciliationExceptionAsync(exception.ExceptionId, resolution)).Should().Be(resolved);
        var overwrite = () => db.Service.ResolveReconciliationExceptionAsync(exception.ExceptionId, resolution with { AssignedTo = "operator-b" });
        (await overwrite.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        (await db.Service.GetReconciliationExceptionsAsync()).Single(item => item.ExceptionId == exception.ExceptionId).AssignedTo.Should().Be("operator-a");
    }

    [DirectLendingDatabaseFact]
    public async Task StrictOutboxWorker_DraftsJournalsForRetainedTenants_AndLeavesUnattributedWorkUntouched()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;

        // Committed without a tenant, as every message was before tenants were retained.
        var unattributed = await db.Service.CreateLoanAsync(BuildLoan());
        await db.Service.ActivateLoanAsync(unattributed.LoanId, new ActivateLoanRequest(Start));
        await db.Service.BookDrawdownAsync(unattributed.LoanId, new BookDrawdownRequest(1_000m, Start, Start, "old"));

        Guid loanId;
        using (FundScopeTenantAuthority.Enter("tenant-a", "test"))
        {
            loanId = (await db.Service.CreateLoanAsync(BuildLoan())).LoanId;
            await db.Service.ActivateLoanAsync(loanId, new ActivateLoanRequest(Start));
            await db.Service.BookDrawdownAsync(loanId, new BookDrawdownRequest(200_000m, Start, Start, "draw-1"));
            await db.Service.ApplyMixedPaymentAsync(loanId, new ApplyMixedPaymentRequest(5_000m, Start.AddDays(2), null, "wire-1"));
        }

        var held = await db.Store.CountPendingOutboxMessagesWithoutTenantAsync();
        held.Should().BePositive();
        using var worker = new DirectLendingOutboxDispatcher(db.Store, db.CommandService, db.QueryService, db.Options,
            NullLogger<DirectLendingOutboxDispatcher>.Instance, tenantScope: TenantScopeEnforcementOptions.FailClosed);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var attempt = 0; attempt < 100 && (await db.Service.GetJournalsAsync(loanId)).Count < 2; attempt++)
                await Task.Delay(100);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var journals = await db.Service.GetJournalsAsync(loanId);
        journals.Select(journal => journal.EntryType).Should().BeEquivalentTo("loan.drawdown-booked", "loan.mixed-payment-applied");
        journals.Should().OnlyContain(journal => journal.Status == JournalEntryStatus.Draft
            && journal.Lines.Sum(line => line.DebitAmount) == journal.Lines.Sum(line => line.CreditAmount));
        (await db.Service.GetJournalsAsync(unattributed.LoanId)).Should().BeEmpty("the worker has no authority for that loan's work");
        (await db.Store.CountPendingOutboxMessagesWithoutTenantAsync()).Should().Be(held);
    }

    /// <summary>A loan-wide request left without a tenant must not swallow the same request made later with one.</summary>
    [Fact]
    public async Task LaterTenantCommand_ReleasesTheLoanWideWorkAnUnattributedMessageHeld()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;

        var loan = await db.Service.CreateLoanAsync(BuildLoan());
        await db.Service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(Start));
        (await db.Store.GetPendingTenantOutboxMessagesAsync(100)).Should().BeEmpty();

        using (FundScopeTenantAuthority.Enter("tenant-a", "test"))
            await db.Service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(1_000m, Start, Start, "draw-1"));

        var claimed = await db.Store.GetPendingTenantOutboxMessagesAsync(100);
        claimed.Should().OnlyContain(message => message.RetainedTenantId == "tenant-a");
        claimed.Should().Contain(message => message.Topic == "direct-lending.projection.requested");
        claimed.Where(message => message.Topic == "direct-lending.journal.requested").Should().ContainSingle("earlier events keep their own unattributed journal requests");
    }

    private static CreateLoanRequest BuildLoan() => new(
        Guid.NewGuid(), "Synthetic Senior Facility", new BorrowerInfoDto(Guid.NewGuid(), "Synthetic Borrower", null), Start,
        new DirectLendingTermsDto(Start, Start.AddYears(3), 1_000_000m, CurrencyCode.USD, RateTypeKind.Fixed, 0.08m, null, null, null, null,
            DayCountBasis.Act360, PaymentFrequency.Quarterly, AmortizationType.Bullet, null, null, true, null,
            SecurityMasterReference: new DirectLendingSecurityMasterReferenceDto(DirectLendingPostgresTestDatabase.TestSecurityId,
                DirectLendingPostgresTestDatabase.TestSecuritySymbol, "test", "approval-1", "mapping-1")));
}
