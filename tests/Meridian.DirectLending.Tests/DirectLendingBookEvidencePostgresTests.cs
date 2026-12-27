using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Npgsql;

namespace Meridian.DirectLending.Tests;

/// <summary>Reading a group of loans together must give exactly what reading each loan gives.</summary>
[Trait("Category", "Integration")]
public sealed class DirectLendingBookEvidencePostgresTests
{
    private static readonly DateOnly Start = new(2026, 3, 22);
    private static readonly DateOnly AsOf = new(2026, 9, 30);

    [DirectLendingDatabaseFact]
    public async Task GroupRead_MatchesSingleReads_IncludingMissingProjectionsAndUnknownLoans()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var serviced = await CreateServicedLoanAsync(db, "serviced");
        var second = await CreateServicedLoanAsync(db, "second");
        var untouched = await CreateLoanAsync(db, "untouched");
        var unprojected = await CreateServicedLoanAsync(db, "unprojected");
        // This loan has neither projection, so both reads fall back to its retained aggregate.
        await ExecuteAsync(db, $"delete from {db.Schema}.loan_servicing_projection where loan_id = @loan_id; "
            + $"update {db.Schema}.loan_contract set current_terms_version = 99 where loan_id = @loan_id;", unprojected);
        var unknown = Guid.NewGuid();
        Guid[] ids = [serviced, second, untouched, unprojected, unknown, serviced];

        var operations = await db.Service.ReadOperationsEvidenceAsync(ids);
        var obligations = await db.Service.ReadObligationEvidenceAsync(ids);

        operations.Keys.Should().BeEquivalentTo(ids.Distinct());
        obligations.Keys.Should().BeEquivalentTo([serviced, second, untouched, unprojected]);
        foreach (var id in ids)
        {
            operations[id].Should().BeEquivalentTo(await LoanOperationsEvidence.ReadAsync(db.Service, id), options => options.WithStrictOrdering());
            var single = await LoanObligationFulfillmentReader.ReadAsync(db.Service, id, AsOf, 400, DateTimeOffset.UnixEpoch);
            var grouped = obligations.TryGetValue(id, out var evidence)
                ? LoanObligationFulfillmentReader.Compose(evidence, id, AsOf, 400, DateTimeOffset.UnixEpoch)
                : null;
            grouped.Should().BeEquivalentTo(single, options => options.WithStrictOrdering());
        }

        operations[serviced].Servicing!.AccrualEntries.Should().HaveCount(3);
        operations[serviced].Journals.Should().ContainSingle().Which.Lines.Select(static line => line.LineNumber).Should().Equal(1, 2);
        operations[serviced].ReconciliationResults.Should().NotBeEmpty().And.OnlyContain(result => result.LoanId == serviced);
        operations[unprojected].Contract.Should().NotBeNull();
        operations[unknown].Contract.Should().BeNull();
        obligations[serviced].FlowsByRun.Should().HaveCount(2, "the current and the prior-terms projection are both needed");
    }

    [DirectLendingDatabaseFact]
    public async Task Agenda_WhenOneLoanCannotBeRead_StillShowsEveryOtherLoan()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var readable = await CreateServicedLoanAsync(db, "readable");
        var unreadable = await CreateServicedLoanAsync(db, "unreadable");
        // Such a row can only predate the check on the column, so the check is dropped to store it.
        await ExecuteAsync(db, $"""
            alter table {db.Schema}.loan_contract drop constraint ck_loan_contract_status_code;
            update {db.Schema}.loan_contract set status = 'NotAStatus' where loan_id = @loan_id;
            """, unreadable);

        var agenda = await LoanObligationAgendaReader.ReadAsync(db.Service, AsOf, 400, 7, DateTimeOffset.UnixEpoch);

        agenda.Loans.Single(loan => loan.LoanId == unreadable).ViewStatus.Should().Be("ReadFailed");
        agenda.Loans.Single(loan => loan.LoanId == readable).ViewStatus.Should().Be("Current");
        agenda.Items.Should().NotBeEmpty().And.OnlyContain(item => item.LoanId == readable);
    }

    private static async Task<Guid> CreateServicedLoanAsync(DirectLendingPostgresTestDatabase db, string name)
    {
        var id = await CreateLoanAsync(db, name);
        await db.Service.ActivateLoanAsync(id, new ActivateLoanRequest(Start));
        await db.Service.BookDrawdownAsync(id, new BookDrawdownRequest(100_000m, Start, Start, $"{name}-draw"));
        await db.Service.AddCollateralAsync(id, new AddCollateralRequest(CollateralType.Equipment, name, 150_000m, CurrencyCode.USD, Start));
        for (var day = 0; day < 3; day++)
            await db.Service.PostDailyAccrualAsync(id, new PostDailyAccrualRequest(Start.AddDays(day)));
        await db.Service.RequestProjectionAsync(id, Start.AddDays(5));
        await db.Service.ApplyMixedPaymentAsync(id, new ApplyMixedPaymentRequest(100m, Start.AddDays(6), null, $"{name}-payment"));
        await db.Service.AmendTermsAsync(id, new AmendLoanTermsRequest(Terms() with { FixedAnnualRate = 0.09m }, "reprice"));
        await db.Service.RequestProjectionAsync(id, Start.AddDays(7));
        await db.Service.ReconcileAsync(id);
        var sourceEvent = (await db.Service.GetHistoryAsync(id))[0].EventId;
        await db.Store.SaveJournalEntryAsync(new JournalEntryDto(Guid.NewGuid(), id, Start, Start, sourceEvent, "Synthetic", "Primary", name,
            DateTimeOffset.UnixEpoch, null, JournalEntryStatus.Draft,
            [
                new JournalLineDto(Guid.NewGuid(), 2, "B", 0m, 5m, CurrencyCode.USD, null),
                new JournalLineDto(Guid.NewGuid(), 1, "A", 5m, 0m, CurrencyCode.USD, "{\"fund\": \"synthetic\"}")
            ]));
        return id;
    }

    private static async Task<Guid> CreateLoanAsync(DirectLendingPostgresTestDatabase db, string name) =>
        (await db.Service.CreateLoanAsync(new CreateLoanRequest(
            Guid.NewGuid(), name, new BorrowerInfoDto(Guid.NewGuid(), "Synthetic Borrower", null), Start, Terms()))).LoanId;

    private static DirectLendingTermsDto Terms() => new(
        OriginationDate: Start,
        MaturityDate: Start.AddYears(1),
        CommitmentAmount: 1_000_000m,
        BaseCurrency: CurrencyCode.USD,
        RateTypeKind: RateTypeKind.Fixed,
        FixedAnnualRate: 0.08m,
        InterestIndexName: null,
        SpreadBps: null,
        FloorRate: null,
        CapRate: null,
        DayCountBasis: DayCountBasis.Act360,
        PaymentFrequency: PaymentFrequency.Quarterly,
        AmortizationType: AmortizationType.InterestOnly,
        CommitmentFeeRate: 0.03m,
        DefaultRateSpreadBps: 200m,
        PrepaymentAllowed: true,
        CovenantsJson: null,
        SecurityMasterReference: new DirectLendingSecurityMasterReferenceDto(
            DirectLendingPostgresTestDatabase.TestSecurityId, DirectLendingPostgresTestDatabase.TestSecuritySymbol,
            "synthetic", "synthetic", "synthetic"));

    private static async Task ExecuteAsync(DirectLendingPostgresTestDatabase db, string sql, Guid loanId)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("loan_id", loanId);
        await command.ExecuteNonQueryAsync();
    }
}
