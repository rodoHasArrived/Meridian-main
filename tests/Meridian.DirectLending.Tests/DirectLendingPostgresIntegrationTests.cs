using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;
using Npgsql;

namespace Meridian.DirectLending.Tests;

[Trait("Category", "Integration")]
public sealed class DirectLendingPostgresIntegrationTests
{
    [DirectLendingDatabaseFact]
    public async Task PortfolioSummary_ShouldReadCollateralChangesAfterReloadAndKeepCurrenciesSeparate()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var usd = await db.Service.CreateLoanAsync(BuildCreateRequest());
        var eurRequest = BuildCreateRequest();
        await db.Service.CreateLoanAsync(eurRequest with
        {
            Terms = eurRequest.Terms with { BaseCurrency = CurrencyCode.EUR, CommitmentAmount = 2_000_000m }
        });

        // Construct a new reader each time to prove retained servicing state, not
        // the command result or an in-process cached summary, supply collateral values.
        async Task<LoanPortfolioSummaryDto> ReloadSummaryAsync()
        {
            var store = new PostgresDirectLendingStateStore(db.Options);
            var reader = new Meridian.Application.DirectLending.PostgresDirectLendingQueryService(
                store, store, new Meridian.Application.DirectLending.DirectLendingEventRebuilder());
            return await reader.GetPortfolioSummaryAsync();
        }

        var before = await ReloadSummaryAsync();
        before.CurrencyTotals!.Should().OnlyContain(item => item.TotalCollateralValue == 0m);
        var state = await db.Service.AddCollateralAsync(usd.LoanId,
            new AddCollateralRequest(CollateralType.Equipment, "EUR appraisal", 300_000m,
                CurrencyCode.EUR, new DateOnly(2026, 3, 22)));
        var collateralId = state!.Collateral!.Single().CollateralId;
        var added = await ReloadSummaryAsync();
        added.TotalCurrency.Should().BeNull();
        added.TotalCommitment.Should().BeNull();
        added.TotalCollateralValue.Should().BeNull();
        added.CurrencyTotals!.Single(item => item.Currency == CurrencyCode.USD)
            .Should().Be(new LoanPortfolioCurrencyTotalsDto(CurrencyCode.USD, 1_000_000m, 0m, 0m, 0m, 1_000_000m, 0m));
        added.CurrencyTotals!.Single(item => item.Currency == CurrencyCode.EUR)
            .Should().Be(new LoanPortfolioCurrencyTotalsDto(CurrencyCode.EUR, 2_000_000m, 0m, 0m, 0m, 2_000_000m, 300_000m));

        await db.Service.UpdateCollateralValueAsync(usd.LoanId,
            new UpdateCollateralValueRequest(collateralId, 350_000m, new DateOnly(2026, 3, 23)));
        (await ReloadSummaryAsync()).CurrencyTotals!
            .Single(item => item.Currency == CurrencyCode.EUR).TotalCollateralValue.Should().Be(350_000m);
        await db.Service.RemoveCollateralAsync(usd.LoanId, new RemoveCollateralRequest(collateralId, "Released"));
        (await ReloadSummaryAsync()).CurrencyTotals!.Should().OnlyContain(item => item.TotalCollateralValue == 0m);
    }

    [DirectLendingDatabaseFact]
    public async Task Reconciliation_AppliedHeldCash_RetainsOriginalSourcesAndApplicationEvidenceAfterRestart()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var request = BuildCreateRequest();
        var maturity = new DateOnly(2026, 3, 25);
        var loan = await db.Service.CreateLoanAsync(request with
        { Terms = request.Terms with { MaturityDate = maturity, FixedAnnualRate = 0m, CommitmentFeeRate = 0m } });
        await db.Service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 23)));
        await db.Service.ApplyMixedPaymentAsync(loan.LoanId,
            new ApplyMixedPaymentRequest(150m, new DateOnly(2026, 3, 23), new(0m, 0m, 0m, 0m, 0m), "held-funding"));
        await db.Service.BookDrawdownAsync(loan.LoanId,
            new BookDrawdownRequest(100m, new DateOnly(2026, 3, 24), new DateOnly(2026, 3, 24), "draw-after-funding"));
        var projection = await db.Service.RequestProjectionAsync(loan.LoanId, maturity);
        var principal = (await db.Store.GetProjectedCashFlowsAsync(projection.ProjectionRunId)).Single(flow => flow.FlowType == "Principal");
        var cash = (await db.Store.GetCashTransactionsAsync(loan.LoanId)).Single();
        var allocation = (await db.Store.GetPaymentAllocationsAsync(loan.LoanId)).Single();
        var before = await db.Service.ReconcileAsync(loan.LoanId);
        (await db.Store.GetReconciliationResultsAsync(before!.ReconciliationRunId))
            .Single(row => row.ProjectedCashFlowId == principal.ProjectedCashFlowId).MatchStatus.Should().Be("MissingCash");
        foreach (var amount in new[] { 40m, 60m })
        {
            var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "synthetic-held-cash", false);
            var application = new ApplyUnappliedCashRequest(amount, maturity, new(0m, 0m, 0m, 0m, amount), "apply-held");
            await db.Service.ApplyUnappliedCashAsync(loan.LoanId, application, metadata);
            await db.Service.ApplyUnappliedCashAsync(loan.LoanId, application, metadata);
        }
        var applicationEvents = (await db.QueryService.GetHistoryAsync(loan.LoanId)).Where(item => item.EventType == "loan.unapplied-cash-applied").ToArray();
        applicationEvents.Should().HaveCount(2);
        var reconciliation = await db.Service.ReconcileAsync(loan.LoanId);

        var restarted = new PostgresDirectLendingStateStore(db.Options);
        var results = await restarted.GetReconciliationResultsAsync(reconciliation!.ReconciliationRunId);
        var matched = results.Single(row => row.ProjectedCashFlowId == principal.ProjectedCashFlowId);
        matched.MatchStatus.Should().Be("Matched");
        matched.ActualAmount.Should().Be(100m);
        matched.ActualDate.Should().Be(maturity);
        matched.CashTransactionId.Should().Be(cash.CashTransactionId);
        matched.PaymentAllocationId.Should().Be(allocation.AllocationId);
        foreach (var applicationEvent in applicationEvents)
            matched.Notes.Should().Contain(note => note.Contains(applicationEvent.EventId.ToString("D")));
        results.Should().ContainSingle(row => row.MeasurementKind == "cash-disposition" && row.ActualAmount == 50m);
        (await restarted.GetCashTransactionsAsync(loan.LoanId)).Should().ContainSingle().Which.Should().Be(cash);
        (await restarted.GetPaymentAllocationsAsync(loan.LoanId)).Should().ContainSingle().Which.Should().Be(allocation);
        (await db.QueryService.GetServicingStateAsync(loan.LoanId))!.Balances.UnappliedCash.Should().Be(50m);
    }

    private const string WorkflowIdPrefix = "wf-";

    private static async Task AssertPendingPublicationAsync(DirectLendingPostgresTestDatabase db,
        Guid loanId, string kind, Guid runId)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"select count(*) from {db.Schema}.outbox_message where topic = 'direct-lending.asset-operations.requested' and message_key = @key and processed_at is null;";
        command.Parameters.AddWithValue("key", $"{loanId:N}/{kind}/{runId:N}");
        (await command.ExecuteScalarAsync()).Should().Be(1L, "the committed run owns one durable publication despite retries");
    }

    [DirectLendingDatabaseFact]
    public async Task ProjectionCommit_WhenPublicationEnqueueFails_RollsBackRunAndDetails()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loan = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(250_000m,
            new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "enqueue-rollback"));
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            create function {db.Schema}.reject_derived_publication() returns trigger language plpgsql as $test$
            begin
                if NEW.topic = 'direct-lending.asset-operations.requested' then
                    raise exception 'Injected publication enqueue failure';
                end if;
                return NEW;
            end $test$;
            create trigger reject_derived_publication before insert on {db.Schema}.outbox_message
                for each row execute function {db.Schema}.reject_derived_publication();
            """;
        await command.ExecuteNonQueryAsync();
        var request = () => db.Service.RequestProjectionAsync(loan.LoanId, new DateOnly(2026, 6, 30));
        await request.Should().ThrowAsync<PostgresException>().Where(error => error.SqlState == "P0001");
        (await db.Store.GetProjectionRunsAsync(loan.LoanId)).Should().BeEmpty();
        command.CommandText = $"select count(*) from {db.Schema}.projected_cash_flow where loan_id = @loan_id;";
        command.Parameters.AddWithValue("loan_id", loan.LoanId);
        (await command.ExecuteScalarAsync()).Should().Be(0L);
    }

    [DirectLendingDatabaseFact]
    public async Task CashFlowIdentityMigration_PreservesRetainedFlowsAndReconciliationReferences()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loan = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(250_000m,
            new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "migration-retention"));
        var projection = await db.Service.RequestProjectionAsync(loan.LoanId, new DateOnly(2026, 6, 30));
        var reconciliation = await db.Service.ReconcileAsync(loan.LoanId);
        var flows = await db.Store.GetProjectedCashFlowsAsync(projection.ProjectionRunId);
        var results = await db.Store.GetReconciliationResultsAsync(reconciliation!.ReconciliationRunId);
        flows.Should().NotBeEmpty();
        results.Should().Contain(result => result.ProjectedCashFlowId != null);
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"drop trigger synchronize_cash_flow_identity on {db.Schema}.projected_cash_flow; drop trigger synchronize_cash_flow_identity on {db.Schema}.reconciliation_result; alter table {db.Schema}.projected_cash_flow drop column projected_cash_flow_id; alter table {db.Schema}.reconciliation_result drop column projected_cash_flow_id;";
        await command.ExecuteNonQueryAsync();
        var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "DirectLending", "Migrations", "009_direct_lending_cash_flow_identity.sql"));
        command.CommandText = migration.Replace("__SCHEMA__", db.Schema, StringComparison.Ordinal);
        await command.ExecuteNonQueryAsync();
        await command.ExecuteNonQueryAsync();
        (await db.Store.GetProjectedCashFlowsAsync(projection.ProjectionRunId)).Should().BeEquivalentTo(flows);
        (await db.Store.GetReconciliationResultsAsync(reconciliation.ReconciliationRunId)).Should().BeEquivalentTo(results);

        var retained = results.First(result => result.ProjectedCashFlowId is not null);
        command.Parameters.AddWithValue("result_id", retained.ReconciliationResultId);
        command.CommandText = $"update {db.Schema}.reconciliation_result set projected_flow_id = null where reconciliation_result_id = @result_id;";
        await command.ExecuteNonQueryAsync();
        (await db.Store.GetReconciliationResultsAsync(reconciliation.ReconciliationRunId))
            .Single(result => result.ReconciliationResultId == retained.ReconciliationResultId)
            .ProjectedCashFlowId.Should().BeNull("legacy writes must update the current alias");
        command.Parameters.AddWithValue("flow_id", retained.ProjectedCashFlowId!.Value);
        command.CommandText = $"update {db.Schema}.reconciliation_result set projected_cash_flow_id = @flow_id where reconciliation_result_id = @result_id;";
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"select projected_flow_id from {db.Schema}.reconciliation_result where reconciliation_result_id = @result_id;";
        (await command.ExecuteScalarAsync()).Should().Be(retained.ProjectedCashFlowId.Value);
        command.CommandText = $"update {db.Schema}.reconciliation_result set projected_flow_id = @flow_id, projected_cash_flow_id = @conflicting_id where reconciliation_result_id = @result_id;";
        command.Parameters.AddWithValue("conflicting_id", Guid.NewGuid());
        // Change both aliases to distinct values so the trigger must reject ambiguity,
        // rather than interpret a single-alias update from either application version.
        command.Parameters["flow_id"].Value = Guid.NewGuid();
        var conflictingWrite = () => command.ExecuteNonQueryAsync();
        await conflictingWrite.Should().ThrowAsync<PostgresException>()
            .Where(error => error.SqlState == "P0001");
        (await db.Store.GetReconciliationResultsAsync(reconciliation.ReconciliationRunId)).Should().BeEquivalentTo(results);
    }

    [DirectLendingDatabaseFact]
    public async Task ProjectionRetry_ConcurrentCommandsRetainOneRunAndOriginalFlowIdentities()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loan = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(250_000m,
            new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "retry-flow"));
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "integration-test", true);
        var asOf = new DateOnly(2026, 6, 30);
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => db.CommandService.RequestProjectionAsync(loan.LoanId, asOf, metadata)));
        results.Should().OnlyContain(result => result.IsSuccess);
        results.Select(result => result.Value!.ProjectionRunId).Distinct().Should().ContainSingle();
        var retained = (await db.Store.GetProjectionRunsAsync(loan.LoanId)).Should().ContainSingle().Subject;
        var flows = await db.Store.GetProjectedCashFlowsAsync(retained.ProjectionRunId);
        flows.Should().NotBeEmpty();
        var replay = await db.CommandService.RequestProjectionAsync(loan.LoanId, asOf, metadata);
        replay.Value!.Should().Be(retained);
        (await db.Store.GetProjectedCashFlowsAsync(retained.ProjectionRunId))
            .Select(flow => flow.ProjectedCashFlowId).Should().Equal(flows.Select(flow => flow.ProjectedCashFlowId));
        var conflict = await db.CommandService.RequestProjectionAsync(loan.LoanId, asOf.AddDays(1), metadata);
        conflict.Error!.Code.Should().Be(DirectLendingErrorCode.Conflict);
        (await db.Store.GetProjectionRunsAsync(loan.LoanId)).Should().ContainSingle();
        await AssertPendingPublicationAsync(db, loan.LoanId, "projection", retained.ProjectionRunId);
    }

    [DirectLendingDatabaseFact]
    public async Task ReconciliationRetry_RetainsCommittedResultsUnderConcurrentDelivery()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var loan = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(250_000m,
            new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "retry-reconciliation"));
        await db.CommandService.RequestProjectionAsync(loan.LoanId, new DateOnly(2026, 6, 30));
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "integration-test", true);
        var deliveries = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => db.CommandService.ReconcileAsync(loan.LoanId, metadata)));
        deliveries.Should().OnlyContain(result => result.IsSuccess);
        deliveries.Select(result => result.Value!.ReconciliationRunId).Distinct().Should().ContainSingle();
        var retained = (await db.Store.GetReconciliationRunsAsync(loan.LoanId)).Should().ContainSingle().Subject;
        var details = await db.Store.GetReconciliationResultsAsync(retained.ReconciliationRunId);
        details.Should().NotBeEmpty();
        var replay = await db.CommandService.ReconcileAsync(loan.LoanId, metadata);
        replay.Value!.Should().Be(retained);
        (await db.Store.GetReconciliationResultsAsync(retained.ReconciliationRunId))
            .Select(result => result.ReconciliationResultId).Should().Equal(details.Select(result => result.ReconciliationResultId));
        await AssertPendingPublicationAsync(db, loan.LoanId, "reconciliation", retained.ReconciliationRunId);
    }

    [DirectLendingDatabaseFact]
    public async Task Amounts_WithMorePrecisionThanTheProjectionColumns_AreRefusedSoBothReadPathsAgree()
    {
        // The aggregate is retained as JSON with every digit; the servicing projection is
        // numeric(24,2), which PostgreSQL rounds on insert. A 1,000.005 drawdown would read
        // 1,000.005 from the aggregate and 1,000.01 from the projection. It is refused instead.
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));

        var overPrecise = async () => await db.Service.BookDrawdownAsync(created.LoanId,
            new BookDrawdownRequest(1_000.005m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-precise"));
        (await overPrecise.Should().ThrowAsync<DirectLendingCommandException>())
            .Which.Error.Code.Should().Be(DirectLendingErrorCode.Validation);

        await db.Service.BookDrawdownAsync(created.LoanId,
            new BookDrawdownRequest(1_000.01m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-cents"));
        var reader = new PostgresDirectLendingStateStore(db.Options);
        var aggregate = (await reader.LoadAsync(created.LoanId))!.Servicing.Balances.PrincipalOutstanding;
        var projection = (await reader.LoadServicingProjectionAsync(created.LoanId))!.Balances.PrincipalOutstanding;
        aggregate.Should().Be(1_000.01m);
        projection.Should().Be(aggregate, "the aggregate and the projection describe one principal");
        (await db.Service.GetHistoryAsync(created.LoanId)).Should().HaveCount(3, "the refused drawdown left no event");

        // A JPY loan books whole yen: a fractional yen is not a payable amount.
        var yenRequest = BuildCreateRequest();
        var fractionalYen = async () => await db.Service.CreateLoanAsync(yenRequest with
        {
            Terms = yenRequest.Terms with { BaseCurrency = CurrencyCode.JPY, CommitmentAmount = 150_000_000.5m }
        });
        await fractionalYen.Should().ThrowAsync<DirectLendingCommandException>();
        var yen = await db.Service.CreateLoanAsync(yenRequest with
        {
            Terms = yenRequest.Terms with { BaseCurrency = CurrencyCode.JPY, CommitmentAmount = 150_000_000m }
        });
        await db.Service.ActivateLoanAsync(yen.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        var fractionalYenDrawdown = async () => await db.Service.BookDrawdownAsync(yen.LoanId,
            new BookDrawdownRequest(1_000.5m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-yen"));
        await fractionalYenDrawdown.Should().ThrowAsync<DirectLendingCommandException>();
    }

    [DirectLendingDatabaseFact]
    public async Task PostgresService_ShouldPersistSchemaVersionedHistoryAndSnapshots()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(created.LoanId, new BookDrawdownRequest(250_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), "wire-1"));

        var history = await db.Service.GetHistoryAsync(created.LoanId);
        var snapshotCount = await db.CountSnapshotsAsync(created.LoanId);
        var servicing = await db.Service.GetServicingProjectionAsync(created.LoanId);

        history.Should().HaveCount(3);
        history.Should().OnlyContain(static item => item.EventSchemaVersion == 1);
        snapshotCount.Should().BeGreaterThanOrEqualTo(2);
        servicing.Should().NotBeNull();
        servicing!.Balances.PrincipalOutstanding.Should().Be(250_000m);
    }

    [DirectLendingDatabaseFact]
    public async Task QueryService_ShouldRebuildFromHistory_WhenLiveStateRowIsMissing()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(created.LoanId, new BookDrawdownRequest(150_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-2"));
        await db.DeleteLiveStateAsync(created.LoanId);

        var rebuilt = await db.QueryService.LoadAggregateAsync(created.LoanId);

        rebuilt.Should().NotBeNull();
        rebuilt!.AggregateVersion.Should().Be(3);
        rebuilt.Servicing.Balances.PrincipalOutstanding.Should().Be(150_000m);
        rebuilt.Servicing.DrawdownLots.Should().ContainSingle();
    }

    [DirectLendingDatabaseFact]
    public async Task Rebuild_WhenACommandCommitsAfterTheHistoryRead_KeepsTheNewerBalance()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var start = new DateOnly(2026, 3, 22);
        var loanId = (await db.Service.CreateLoanAsync(BuildCreateRequest())).LoanId;
        await db.Service.ActivateLoanAsync(loanId, new ActivateLoanRequest(start));
        await db.Service.BookDrawdownAsync(loanId, new BookDrawdownRequest(150_000m, start, start, "wire-race-1"));
        var earlier = await db.Store.GetHistoryAsync(loanId);
        await db.Service.BookDrawdownAsync(loanId, new BookDrawdownRequest(50_000m, start, start, "wire-race-2"));

        // The state store itself refuses the older state.
        var stale = db.Rebuilder.Rebuild(loanId, earlier)!;
        var save = () => db.Store.SaveStateAsync(loanId, stale.AggregateVersion, stale.Contract, stale.Servicing);
        (await save.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.ConcurrencyConflict);

        // A rebuild that read the history just before that second drawdown starts over.
        var store = FirstHistoryReadStore.Create(db.Store, earlier);
        var query = new PostgresDirectLendingQueryService(store, db.Store, db.Rebuilder);
        var rebuilt = await query.RebuildStateFromHistoryAsync(loanId);

        rebuilt!.AggregateVersion.Should().Be(4);
        rebuilt.Servicing.Balances.PrincipalOutstanding.Should().Be(200_000m);
        var served = (await db.Store.LoadAsync(loanId))!;
        served.AggregateVersion.Should().Be(4);
        served.Servicing.Balances.PrincipalOutstanding.Should().Be(200_000m);
        (await db.Store.LoadServicingProjectionAsync(loanId))!.Balances.PrincipalOutstanding.Should().Be(200_000m);
    }

    /// <summary>Forwards to the real store, except that the first history read is an earlier one.</summary>
    public class FirstHistoryReadStore : System.Reflection.DispatchProxy
    {
        private IDirectLendingStateStore _inner = null!;
        private IReadOnlyList<LoanEventLineageDto>? _first;

        internal static IDirectLendingStateStore Create(IDirectLendingStateStore inner, IReadOnlyList<LoanEventLineageDto> first)
        {
            var proxy = Create<IDirectLendingStateStore, FirstHistoryReadStore>();
            ((FirstHistoryReadStore)(object)proxy)._inner = inner;
            ((FirstHistoryReadStore)(object)proxy)._first = first;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IDirectLendingStateStore.GetHistoryAsync)
                && Interlocked.Exchange(ref _first, null) is { } first)
                return Task.FromResult(first);
            return targetMethod.Invoke(_inner, args);
        }
    }

    [DirectLendingDatabaseFact]
    public async Task StateStore_ShouldPersistExcessBalancesInStateJsonAndServicingProjection()
    {
        // PRD-115 increment 2: migration 010 adds prepaid_interest and unapplied_cash. No command
        // sets them yet, so seed them through the store, then prove both read paths return them
        // and that a later command (F# aggregate + persistence) carries them through.
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(created.LoanId, new BookDrawdownRequest(150_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-excess"));
        var untouched = await db.Service.CreateLoanAsync(BuildCreateRequest());

        var live = (await db.Store.LoadAsync(created.LoanId))!;
        var seeded = live.Servicing with
        {
            Balances = live.Servicing.Balances with { PrepaidInterest = 123.45m, UnappliedCash = 678.90m }
        };
        await db.Store.SaveStateAsync(created.LoanId, live.AggregateVersion, live.Contract, seeded);

        var reader = new PostgresDirectLendingStateStore(db.Options);
        var state = (await reader.LoadAsync(created.LoanId))!.Servicing.Balances;
        var projection = (await reader.LoadServicingProjectionAsync(created.LoanId))!.Balances;
        (state.PrepaidInterest, state.UnappliedCash).Should().Be((123.45m, 678.90m));
        (projection.PrepaidInterest, projection.UnappliedCash).Should().Be((123.45m, 678.90m));

        await db.Service.BookDrawdownAsync(created.LoanId, new BookDrawdownRequest(10_000m, new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 23), "wire-excess-2"));
        var afterCommand = (await reader.LoadServicingProjectionAsync(created.LoanId))!.Balances;
        afterCommand.PrincipalOutstanding.Should().Be(160_000m);
        (afterCommand.PrepaidInterest, afterCommand.UnappliedCash).Should().Be((123.45m, 678.90m));

        var defaults = (await reader.LoadServicingProjectionAsync(untouched.LoanId))!.Balances;
        (defaults.PrepaidInterest, defaults.UnappliedCash).Should().Be((0m, 0m));
    }

    [DirectLendingDatabaseFact]
    public async Task MixedPayment_RoutesExcessByLoanRule_PersistsAllocationsAndRebuildsIdentically()
    {
        // PRD-115 increment 3 on the Postgres path (F# aggregate): during the interest-only period
        // the waterfall leaves principal alone, so the excess follows the PrincipalPrepayment rule
        // and charges the 2% penalty in the same command.
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var request = BuildCreateRequest();
        var created = await db.Service.CreateLoanAsync(request with
        {
            Terms = request.Terms with
            {
                InterestOnlyMonths = 12,
                PrepaymentPenaltyRate = 0.02m,
                ExcessPaymentApplication = ExcessPaymentApplication.PrincipalPrepayment
            }
        });
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(created.LoanId, new BookDrawdownRequest(150_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-routing"));

        var live = await db.Service.ApplyMixedPaymentAsync(created.LoanId, new ApplyMixedPaymentRequest(50_000m, new DateOnly(2026, 4, 1), null, "pay-routing"));

        live!.Balances.PrincipalOutstanding.Should().Be(100_000m);
        live.Balances.PenaltyAccruedUnpaid.Should().Be(1_000m);
        (live.Balances.PrepaidInterest, live.Balances.UnappliedCash).Should().Be((0m, 0m));
        var allocations = await db.Service.GetPaymentAllocationsAsync(created.LoanId);
        allocations.Select(allocation => (allocation.TargetType, allocation.AllocatedAmount, allocation.AllocationRule))
            .Should().Equal(("PrincipalPrepayment", 50_000m, "ExcessPrincipalPrepayment"));

        await db.DeleteLiveStateAsync(created.LoanId);
        var rebuilt = (await db.QueryService.LoadAggregateAsync(created.LoanId))!.Servicing;

        rebuilt.Balances.Should().Be(live.Balances);
        rebuilt.TotalDrawn.Should().Be(live.TotalDrawn);
        rebuilt.DrawdownLots.Select(lot => lot.RemainingPrincipal).Should().Equal(live.DrawdownLots.Select(lot => lot.RemainingPrincipal));
    }

    [DirectLendingDatabaseFact]
    public async Task PortfolioSummary_ShouldReportExcessBalancesPerLoan_WithoutAddingThemToExposure()
    {
        // PRD-115 increment 6: the shared read model behind both workstations' loan books carries
        // prepaid interest and unapplied cash per loan, and keeps them out of the receivable totals.
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(created.LoanId, new BookDrawdownRequest(150_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-summary"));
        var live = (await db.Store.LoadAsync(created.LoanId))!;
        await db.Store.SaveStateAsync(created.LoanId, live.AggregateVersion, live.Contract, live.Servicing with
        {
            Balances = live.Servicing.Balances with { PrepaidInterest = 600m, UnappliedCash = 99_000m }
        });

        var summary = await db.QueryService.GetPortfolioSummaryAsync();

        var row = summary.Loans.Single(loan => loan.LoanId == created.LoanId);
        (row.PrepaidInterest, row.UnappliedCash).Should().Be((600m, 99_000m));
        summary.TotalPrincipalOutstanding.Should().Be(150_000m, "balances owed to the borrower are not exposure");
        summary.TotalInterestAccruedUnpaid.Should().Be(0m);
    }

    [DirectLendingDatabaseFact]
    public async Task QueryService_RebuildFromHistory_ShouldMatchLiveExcessBalances()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(created.LoanId, new BookDrawdownRequest(150_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 22), "wire-replay"));
        var live = (await db.Store.LoadAsync(created.LoanId))!.Servicing.Balances;
        await db.DeleteLiveStateAsync(created.LoanId);

        var rebuilt = (await db.QueryService.LoadAggregateAsync(created.LoanId))!.Servicing.Balances;

        rebuilt.Should().Be(live);
        (rebuilt.PrepaidInterest, rebuilt.UnappliedCash).Should().Be((0m, 0m));
    }

    [DirectLendingDatabaseFact]
    public async Task CommandService_ShouldTreatDuplicateCommandIdAsIdempotent()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(
            created.LoanId,
            new BookDrawdownRequest(100_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), "wire-idempotency-seed"));

        var commandId = Guid.NewGuid();
        var metadata = new DirectLendingCommandMetadataDto(
            CausationId: Guid.NewGuid(),
            CorrelationId: Guid.NewGuid(),
            CommandId: commandId,
            SourceSystem: "integration-tests",
            ReplayFlag: false);
        var request = new ApplyPrincipalPaymentRequest(50_000m, new DateOnly(2026, 4, 1), "wire-dup-1");

        var first = await db.CommandService.ApplyPrincipalPaymentAsync(created.LoanId, request, metadata);
        var second = await db.CommandService.ApplyPrincipalPaymentAsync(created.LoanId, request, metadata);

        first.Error.Should().BeNull();
        second.Error.Should().BeNull();

        var history = await db.Service.GetHistoryAsync(created.LoanId);
        history.Count(item => item.EventType == "loan.principal-payment-applied").Should().Be(1);
    }


    [DirectLendingDatabaseFact]
    public async Task CommandService_ShouldRejectDuplicateCommandId_WhenMutationDiffers()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var created = await db.Service.CreateLoanAsync(BuildCreateRequest());
        await db.Service.ActivateLoanAsync(created.LoanId, new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        await db.Service.BookDrawdownAsync(
            created.LoanId,
            new BookDrawdownRequest(100_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), "wire-conflict-seed"));

        var commandId = Guid.NewGuid();
        var metadata = new DirectLendingCommandMetadataDto(
            CausationId: Guid.NewGuid(),
            CorrelationId: Guid.NewGuid(),
            CommandId: commandId,
            SourceSystem: "integration-tests",
            ReplayFlag: false);

        var first = await db.CommandService.ApplyPrincipalPaymentAsync(
            created.LoanId,
            new ApplyPrincipalPaymentRequest(50_000m, new DateOnly(2026, 4, 1), "wire-dup-2"),
            metadata);
        var changed = new ApplyPrincipalPaymentRequest(10_000m, new DateOnly(2026, 4, 2), "wire-dup-3");
        var conflict = await db.CommandService.ApplyPrincipalPaymentAsync(created.LoanId, changed, metadata);

        first.Error.Should().BeNull();
        conflict.Error!.Code.Should().Be(DirectLendingErrorCode.Conflict);
        var facade = () => db.Service.ApplyPrincipalPaymentAsync(created.LoanId, changed, metadata);
        (await facade.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Conflict);

        var history = await db.Service.GetHistoryAsync(created.LoanId);
        history.Count(item => item.EventType == "loan.principal-payment-applied").Should().Be(1);
    }

    [DirectLendingDatabaseFact]
    public async Task AppendOperationsWorkflowAuditAsync_ShouldReturnLinearHashChainedStream()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var workflowId = $"{WorkflowIdPrefix}{Guid.NewGuid():N}";
        var fundAccountId = Guid.NewGuid();
        var periodId = "2026-Q2";

        await db.Store.AppendOperationsWorkflowAuditAsync(
            BuildAuditAppendRequest(
                workflowId,
                fundAccountId,
                periodId,
                eventType: "state_transition",
                fromState: "draft",
                toState: "ready"));

        await db.Store.AppendOperationsWorkflowAuditAsync(
            BuildAuditAppendRequest(
                workflowId,
                fundAccountId,
                periodId,
                eventType: "gate_change",
                gate: "readiness",
                fromGateStatus: "pending",
                toGateStatus: "blocked"));

        await db.Store.AppendOperationsWorkflowAuditAsync(
            BuildAuditAppendRequest(
                workflowId,
                fundAccountId,
                periodId,
                eventType: "approval_action",
                fromState: "ready",
                toState: "approved"));

        var stream = await db.Store.GetOperationsWorkflowAuditAsync(workflowId);

        stream.Should().HaveCount(3);
        stream[0].PreviousHash.Should().BeNull();
        stream[0].Hash.Should().NotBeNullOrWhiteSpace();
        stream[1].PreviousHash.Should().Be(stream[0].Hash);
        stream[2].PreviousHash.Should().Be(stream[1].Hash);
        stream.Select(static entry => entry.Hash).Should().OnlyHaveUniqueItems();
        stream.Should().OnlyContain(static entry => IsValidSha256HexHash(entry.Hash));
    }

    [DirectLendingDatabaseFact]
    public async Task AppendOperationsWorkflowAuditAsync_ShouldSerializeConcurrentAppendsPerWorkflow()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var workflowId = $"{WorkflowIdPrefix}{Guid.NewGuid():N}";
        var fundAccountId = Guid.NewGuid();
        var periodId = "2026-Q2";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new[]
        {
            BuildAuditAppendRequest(workflowId, fundAccountId, periodId, eventType: "state_transition", fromState: "draft", toState: "ready"),
            BuildAuditAppendRequest(workflowId, fundAccountId, periodId, eventType: "gate_change", gate: "readiness", fromGateStatus: "pending", toGateStatus: "blocked"),
            BuildAuditAppendRequest(workflowId, fundAccountId, periodId, eventType: "approval_action", fromState: "ready", toState: "approved"),
            BuildAuditAppendRequest(workflowId, fundAccountId, periodId, eventType: "break_opened", gate: "reconciliation", fromGateStatus: "ready", toGateStatus: "review")
        };

        var appendTasks = requests
            .Select(request => Task.Run(async () =>
            {
                await start.Task.ConfigureAwait(false);
                return await db.Store.AppendOperationsWorkflowAuditAsync(request).ConfigureAwait(false);
            }))
            .ToArray();

        start.SetResult();
        await Task.WhenAll(appendTasks);

        var stream = await db.Store.GetOperationsWorkflowAuditAsync(workflowId);

        stream.Should().HaveCount(requests.Length);
        stream.Count(static entry => entry.PreviousHash is null).Should().Be(1);
        stream.Select(static entry => entry.Hash).Should().OnlyHaveUniqueItems();
        stream.Should().OnlyContain(static entry => IsValidSha256HexHash(entry.Hash));

        for (var index = 1; index < stream.Count; index++)
        {
            stream[index].PreviousHash.Should().Be(stream[index - 1].Hash);
        }
    }

    [DirectLendingDatabaseFact]
    public async Task AppendOperationsWorkflowAuditAsync_ShouldFollowHashChainWhenStorageTimestampsAreOutOfOrder()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var workflowId = $"{WorkflowIdPrefix}{Guid.NewGuid():N}";
        var fundAccountId = Guid.NewGuid();
        const string periodId = "2026-Q2";

        var first = await db.Store.AppendOperationsWorkflowAuditAsync(
            BuildAuditAppendRequest(
                workflowId,
                fundAccountId,
                periodId,
                eventType: "state_transition",
                fromState: "draft",
                toState: "ready"));
        var second = await db.Store.AppendOperationsWorkflowAuditAsync(
            BuildAuditAppendRequest(
                workflowId,
                fundAccountId,
                periodId,
                eventType: "gate_change",
                gate: "readiness",
                fromGateStatus: "pending",
                toGateStatus: "ready"));

        await SetWorkflowAuditCreatedAtAsync(db, first.AuditId, new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await SetWorkflowAuditCreatedAtAsync(db, second.AuditId, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var third = await db.Store.AppendOperationsWorkflowAuditAsync(
            BuildAuditAppendRequest(
                workflowId,
                fundAccountId,
                periodId,
                eventType: "approval_action",
                fromState: "ready",
                toState: "approved"));
        var stream = await db.Store.GetOperationsWorkflowAuditAsync(workflowId);

        third.PreviousHash.Should().Be(second.Hash);
        stream.Select(static entry => entry.AuditId).Should().Equal(first.AuditId, second.AuditId, third.AuditId);
        stream[1].PreviousHash.Should().Be(stream[0].Hash);
        stream[2].PreviousHash.Should().Be(stream[1].Hash);
    }

    [DirectLendingDatabaseFact]
    public async Task AppendOperationsWorkflowAuditAsync_ShouldRejectUnsupportedEventType()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
        {
            return;
        }

        var act = async () =>
            await db.Store.AppendOperationsWorkflowAuditAsync(
                BuildAuditAppendRequest(
                    workflowId: $"{WorkflowIdPrefix}{Guid.NewGuid():N}",
                    fundAccountId: Guid.NewGuid(),
                    periodId: "2026-Q2",
                    eventType: "unknown_event"));

        var exception = await act.Should().ThrowAsync<PostgresException>();
        exception.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    private static async Task SetWorkflowAuditCreatedAtAsync(
        DirectLendingPostgresTestDatabase db,
        Guid auditId,
        DateTimeOffset createdAt)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"update {db.Schema}.operations_workflow_audit set created_at = @created_at where audit_id = @audit_id;";
        command.Parameters.AddWithValue("created_at", createdAt.UtcDateTime);
        command.Parameters.AddWithValue("audit_id", auditId);

        var affected = await command.ExecuteNonQueryAsync();
        affected.Should().Be(1);
    }

    [DirectLendingDatabaseFact]
    public async Task AccrualProjection_RewritesOnlyChangedRowsAndStillRejectsAnotherLoansEntry()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        if (db is null)
            return;
        var contract = await db.Service.CreateLoanAsync(BuildCreateRequest());
        var loanId = contract.LoanId;
        var servicing = (await db.Service.GetServicingStateAsync(loanId))!;
        var recordedAt = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);
        // More decimal places than the column keeps, so "unchanged" is judged after storage rounding.
        var entries = Enumerable.Range(0, 5).Select(day => new DailyAccrualEntryDto(Guid.NewGuid(),
            new DateOnly(2026, 4, 1).AddDays(day), 10.123456789m + day, 1.5m, 0m, 0.0812345678m, recordedAt.AddDays(day))).ToArray();
        await SaveAsync(loanId, contract, servicing, entries);
        var original = await RowsAsync();
        original.Should().HaveCount(5);

        var added = entries[0] with { AccrualEntryId = Guid.NewGuid(), AccrualDate = new DateOnly(2026, 4, 6) };
        var changed = entries[1] with { InterestAmount = 99m };
        await SaveAsync(loanId, contract, servicing, [entries[0], changed, entries[3], entries[4], added]);

        var rewritten = await RowsAsync();
        rewritten.Keys.Should().BeEquivalentTo(new[]
        {
            entries[0].AccrualEntryId, changed.AccrualEntryId, entries[3].AccrualEntryId, entries[4].AccrualEntryId, added.AccrualEntryId
        });
        foreach (var unchanged in new[] { entries[0], entries[3], entries[4] })
            rewritten[unchanged.AccrualEntryId].Should().Be(original[unchanged.AccrualEntryId], "an unchanged accrual must not be rewritten");
        rewritten[changed.AccrualEntryId].Interest.Should().Be(99m);

        var otherContract = await db.Service.CreateLoanAsync(BuildCreateRequest());
        var otherServicing = (await db.Service.GetServicingStateAsync(otherContract.LoanId))!;
        var reuse = () => SaveAsync(otherContract.LoanId, otherContract, otherServicing, [entries[0]]);
        (await reuse.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);

        // The retained row alone must not hide a history that lists the same accrual twice.
        foreach (var repeated in new[] { entries[0], entries[0] with { InterestAmount = 7m } })
        {
            var repeat = () => SaveAsync(loanId, contract, servicing, [entries[0], repeated]);
            (await repeat.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }
        (await RowsAsync()).Should().BeEquivalentTo(rewritten, "a rejected save must leave the projection as it was");

        await SaveAsync(loanId, contract, servicing, []);
        (await RowsAsync()).Should().BeEmpty();

        Task SaveAsync(Guid id, LoanContractDetailDto detail, LoanServicingStateDto state, IReadOnlyList<DailyAccrualEntryDto> accruals)
            => db.Store.SaveStateAsync(id, 1, detail, state with { AccrualEntries = accruals });

        async Task<Dictionary<Guid, (string RowVersion, decimal Interest)>> RowsAsync()
        {
            await using var connection = new NpgsqlConnection(db.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"select accrual_entry_id, xmin::text, interest_amount from {db.Schema}.accrual_entry_projection where loan_id = @loan_id;", connection);
            command.Parameters.AddWithValue("loan_id", loanId);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new Dictionary<Guid, (string, decimal)>();
            while (await reader.ReadAsync())
                rows.Add(reader.GetGuid(0), (reader.GetString(1), reader.GetDecimal(2)));
            return rows;
        }
    }

    private static CreateLoanRequest BuildCreateRequest() =>
        new(
            LoanId: Guid.NewGuid(),
            FacilityName: "Fabrikam Senior Secured Loan",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Fabrikam Borrower", Guid.NewGuid()),
            EffectiveDate: new DateOnly(2026, 3, 22),
            Terms: new DirectLendingTermsDto(
                OriginationDate: new DateOnly(2026, 3, 22),
                MaturityDate: new DateOnly(2029, 3, 22),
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
                CovenantsJson: "{\"leverage\": \"<= 4.5x\"}",
                SecurityMasterReference: new DirectLendingSecurityMasterReferenceDto(
                    DirectLendingPostgresTestDatabase.TestSecurityId,
                    DirectLendingPostgresTestDatabase.TestSecuritySymbol,
                    "integration-test-security-master",
                    "integration-test-approval",
                    "integration-test-ledger-map")));

    private static OperationsWorkflowAuditAppendRequest BuildAuditAppendRequest(
        string workflowId,
        Guid fundAccountId,
        string periodId,
        string eventType,
        string? fromState = null,
        string? toState = null,
        string? gate = null,
        string? fromGateStatus = null,
        string? toGateStatus = null) =>
        new(
            AuditId: Guid.NewGuid(),
            OccurredAtUtc: DateTimeOffset.UtcNow,
            WorkflowId: workflowId,
            FundAccountId: fundAccountId,
            PeriodId: periodId,
            EventType: eventType,
            FromState: fromState,
            ToState: toState,
            Gate: gate,
            FromGateStatus: fromGateStatus,
            ToGateStatus: toGateStatus,
            Actor: "integration-test",
            Rationale: "workflow audit verification",
            TraceId: null,
            RequestId: null,
            SessionId: null,
            RunId: null,
            BrokerReferenceId: null,
            SecurityReferenceId: null,
            LedgerReferenceId: null,
            ReconciliationReferenceId: null,
            EvidenceReferenceId: null,
            AuditReferenceId: null,
            Severity: "info",
            Tags: ["integration", "audit"]);

    private static bool IsValidSha256HexHash(string hash) =>
        hash.Length == 64 &&
        hash.All(static character =>
            (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'));
}
