using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Npgsql;
using NSubstitute;

namespace Meridian.Tests.Storage.FundAccounts;

[Trait("Category", "Integration")]
public sealed class PostgresStatementPublicationTests(FundAccountDatabaseFixture fixture) : IClassFixture<FundAccountDatabaseFixture>
{
    private sealed class Caller(string tenant) : IFundScopeTenantAccessor
    {
        public string ResolveCallerTenant() => tenant;
    }

    private PostgresFundAccountStore Store(string tenant = "tenant") =>
        new(fixture.Options, new Caller(tenant), TenantScopeEnforcementOptions.FailClosed);

    private static readonly DateOnly Close = new(2026, 1, 31);
    private static readonly byte[] Source = Encoding.UTF8.GetBytes("synthetic retained bank file");

    private async Task<StatementPublicationPlan> PlanAsync(string currency = "USD", byte[]? source = null)
    {
        var account = new AccountSummaryDto(Guid.NewGuid(), AccountTypeDto.Bank, Guid.NewGuid(), null, null, null,
            Guid.NewGuid().ToString("N"), "Synthetic", currency, "Bank", true, DateTimeOffset.UnixEpoch, null, null, null, null, null);
        (await Store().TryCreateAccountAsync(account)).Should().BeTrue();
        var scope = StatementAccountScope.From(account, "tenant", "company");
        var batch = Guid.NewGuid();
        var digest = Sha256Digest.Compute(source ?? Source);
        var line = new BankStatementLineDto(Guid.NewGuid(), batch, account.AccountId, Close.AddDays(-1), Close,
            11.123456m, currency, "wire", "Synthetic", "REF", 111.123456m, 1, 1, Close, false);
        return new(scope, "Bank", batch, Close, 1, "csv", "bank-csv-v1", 1, digest, digest, digest, null, null,
            new(2, 1, 1), [new(2, StatementSourceOutcome.Movement, digest, line, "id"),
                new(3, StatementSourceOutcome.Duplicate, digest, ExternalId: "id", DuplicateOf: 2)],
            line.Amount, 0, line.ClosingBalance);
    }

    private Task<StatementPublicationRun> Stage(StatementPublicationPlan plan) =>
        Store().StageStatementAsync(plan, Source, "Upload", "operator", default);

    [FundAccountDatabaseFact]
    public async Task PenceDeliveryLeftHalfFinished_IsNeverPublishedAsPounds()
    {
        var file = Encoding.UTF8.GetBytes("transaction_date,amount,currency\n2026-01-31,250,GBp\n");
        var plan = await PlanAsync("GBP", file);
        var staged = await Store().StageStatementAsync(plan, file, "Upload", "operator", default);
        var retryable = await Store().FailStatementAsync(plan.Scope, staged.RunId, staged.Version, "operator", null, default);
        retryable.Status.Should().Be(StatementPublicationStatus.Retryable);

        var refused = await Store().PublishStatementAsync(plan.Scope, staged.RunId, retryable.Version, "manager", "resume", default);

        refused.Status.Should().Be(StatementPublicationStatus.Conflict);
        refused.FailureCode.Should().Be(StatementSourceCurrency.MinorUnitFailure);
        refused.ReceiptId.Should().BeNull();
        var account = plan.Scope.AccountId;
        (await Count("bank_statement_batch", "account_id", account)).Should().Be(0);
        (await Count("bank_statement_line", "account_id", account)).Should().Be(0);
        (await Count("financial_activity_impact", "account_id", account)).Should().Be(0);
        (await Count("bank_statement_import_event", "run_id", staged.RunId)).Should().Be(3);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store().PublishStatementAsync(
            plan.Scope, staged.RunId, refused.Version, "manager", "again", default));
    }

    [FundAccountDatabaseFact]
    public async Task PenceDeliveryPublishedBeforeTheRule_KeepsItsReceipt()
    {
        var file = Encoding.UTF8.GetBytes("transaction_date,amount,currency\n2026-01-31,250,GBP\n");
        var plan = await PlanAsync("GBP", file);
        var staged = await Store().StageStatementAsync(plan, file, "Upload", "operator", default);
        var published = await Store().PublishStatementAsync(plan.Scope, staged.RunId, staged.Version, "operator", null, default);
        published.Status.Should().Be(StatementPublicationStatus.Published);
        // The earlier version retained the same receipt for a file that states pence.
        var pence = Encoding.UTF8.GetBytes("transaction_date,amount,currency\n2026-01-31,250,GBp\n");
        await using (var db = new NpgsqlConnection(fixture.Options.ConnectionString))
        {
            await db.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                $"UPDATE {fixture.Options.Schema}.bank_statement_import SET source_bytes=@file,source_digest=@digest WHERE run_id=@id", db);
            cmd.Parameters.AddWithValue("file", pence);
            cmd.Parameters.AddWithValue("digest", Sha256Digest.Compute(pence));
            cmd.Parameters.AddWithValue("id", staged.RunId);
            await cmd.ExecuteNonQueryAsync();
        }

        var replay = await Store().PublishStatementAsync(plan.Scope, staged.RunId, 1, "operator", null, default);

        replay.Status.Should().Be(StatementPublicationStatus.Published);
        replay.ReceiptId.Should().Be(published.ReceiptId);
        replay.ClosingBalance.Should().Be(published.ClosingBalance);
        (await Store().FindStatementAsync(plan.Scope, plan.CommandKey, default))!.ReceiptId.Should().Be(published.ReceiptId);
        (await Store().FindStatementAsync(plan.Scope, new string('0', 64), default)).Should().BeNull();
    }

    [FundAccountDatabaseFact]
    public async Task PenceFileRetainedBeforeReceipts_IsReturnedWithoutANewDelivery()
    {
        var file = Encoding.UTF8.GetBytes(
            "transaction_date,amount,currency,transaction_type,description\n2026-01-31,250,GBp,Interest,Deposit interest\n");
        var account = (await Store().GetAccountAsync((await PlanAsync("GBP")).Scope.AccountId))!;
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(
            Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())));
        var document = new StatementSourceDocument("statement.csv", file, StatementBuiltInProfiles.BankCsvV1ProfileId, account.AccountCode)
        { BankStatementDate = Close, RetainedReplay = true };
        var parse = await new CsvStatementConnector(catalog).ParseAsync(document);
        var request = new StatementImportCommitRequest(document, "csv", "custodian", "Bank", account.AccountId.ToString("D"),
            account.AccountCode, Close, Close, null, "operator")
        { TenantId = "tenant", CompanyId = "company" };
        var plan = StatementPublicationPlanBuilder.Create(StatementAccountScope.From(account, "tenant", "company"), request,
            parse, new Dictionary<int, string>(), []);
        var line = plan.Rows.Single().Line!;
        await Store().InsertBankStatementBatchAsync(new(plan.BatchId, account.AccountId, Close, "Bank", 1,
            DateTimeOffset.UnixEpoch, "earlier", 1), [line]);
        var coordinator = new StatementPublicationCoordinator(Store(), Substitute.For<IFundAccountService>(), Store());

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (batch, run) = await coordinator.ImportFileAsync(account, request, parse, "Upload", default);
            batch.BatchId.Should().Be(plan.BatchId);
            batch.LoadedBy.Should().Be("earlier");
            run.Should().BeNull();
        }

        (await Count("bank_statement_import", "account_id", account.AccountId)).Should().Be(0,
            "a refused delivery would compete with the retained statement for its date");
        (await Count("bank_statement_publication", "account_id", account.AccountId)).Should().Be(0);
        (await Store().GetBankStatementLinesAsync(account.AccountId, null, null)).Single().Amount.Should().Be(250m);
    }

    private async Task<long> Count(string table, string column, Guid id)
    {
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT count(*) FROM {fixture.Options.Schema}.{table} WHERE {column}=@id", db);
        cmd.Parameters.AddWithValue("id", id);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [FundAccountDatabaseFact]
    public async Task ConcurrentSubmissions_KeepOneBatchReceiptAndImpactPerDate()
    {
        var plan = await PlanAsync();
        var pair = await Task.WhenAll(Stage(plan), Stage(plan));
        pair[1].RunId.Should().Be(pair[0].RunId);
        var results = await Task.WhenAll(pair.Select(run =>
            Store().PublishStatementAsync(plan.Scope, run.RunId, run.Version, "operator", null, default)));
        results[0].Status.Should().Be(StatementPublicationStatus.Published);
        results[0].ClosingBalance.Should().Be(111.123456m);
        results[1].ReceiptId.Should().Be(results[0].ReceiptId);
        (await Stage(plan)).Should().Be(results[0]);
        var account = plan.Scope.AccountId;
        (await Count("bank_statement_line", "account_id", account)).Should().Be(1);
        (await Count("bank_statement_publication", "account_id", account)).Should().Be(1);
        (await Count("financial_activity_impact", "account_id", account)).Should().Be(2);
        (await Count("bank_statement_import_event", "run_id", results[0].RunId)).Should().Be(2);
        (await Store().GetBankStatementLinesAsync(account, null, null)).Single().IsTransactionFeed.Should().BeNull();
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var batch = new NpgsqlCommand(
            $"SELECT transaction_feed FROM {fixture.Options.Schema}.bank_statement_batch WHERE batch_id=@batch", db);
        batch.Parameters.AddWithValue("batch", plan.BatchId);
        (await batch.ExecuteScalarAsync()).Should().Be(false);
    }

    [FundAccountDatabaseFact]
    public async Task FailedAttempt_RequiresCurrentScopeVersionAndReasonForRecovery()
    {
        var plan = await PlanAsync();
        var staged = await Stage(plan);
        var failed = await Store().FailStatementAsync(plan.Scope, staged.RunId, staged.Version, "worker", null, default);
        failed.Status.Should().Be(StatementPublicationStatus.Retryable);
        failed.Version.Should().Be(2);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Store("foreign").ListStatementImportsAsync(plan.Scope, 0, 10, default));
        (await Store().ListStatementImportsAsync(plan.Scope with { CompanyId = "other" }, 0, 10, default)).Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Store().ListStatementImportsAsync(plan.Scope with { EntityId = Guid.NewGuid() }, 0, 10, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Store().PublishStatementAsync(
            plan.Scope with { CompanyId = "other" }, staged.RunId, 2, "manager", "retry", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().PublishStatementAsync(plan.Scope, staged.RunId, 1, "manager", "retry", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().PublishStatementAsync(plan.Scope, staged.RunId, 2, "manager", null, default));
        (await Count("bank_statement_batch", "account_id", plan.Scope.AccountId)).Should().Be(0);
        var done = await Store().PublishStatementAsync(plan.Scope, staged.RunId, 2, "manager", "storage restored", default);
        done.Status.Should().Be(StatementPublicationStatus.Published);
        done.Version.Should().Be(3);
        (await Store().ListStatementImportsAsync(plan.Scope, 0, 10, default)).Single().Should().Be(done);
        (await Count("bank_statement_import_event", "run_id", staged.RunId)).Should().Be(3);
    }

    [FundAccountDatabaseFact]
    public async Task ImpactFailure_RollsBackBatchAndReceiptBeforeReplayFromRetainedBytes()
    {
        var plan = await PlanAsync();
        var run = await Stage(plan);
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        var table = $"{fixture.Options.Schema}.financial_activity_impact";
        await new NpgsqlCommand(
            $"ALTER TABLE {table} ADD CONSTRAINT simulate_rejection CHECK (account_id <> '{plan.Scope.AccountId:D}') NOT VALID", db)
            .ExecuteNonQueryAsync();
        try
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                Store().PublishStatementAsync(plan.Scope, run.RunId, run.Version, "operator", null, default));
            failure.ConstraintName.Should().Be("simulate_rejection");
            foreach (var name in new[] { "bank_statement_batch", "bank_statement_line", "bank_statement_publication" })
                (await Count(name, "account_id", plan.Scope.AccountId)).Should().Be(0);
        }
        finally
        {
            await new NpgsqlCommand($"ALTER TABLE {table} DROP CONSTRAINT simulate_rejection", db).ExecuteNonQueryAsync();
        }
        var pending = (await Store().ListStatementImportsAsync(plan.Scope, 0, 10, default)).Single();
        pending.Status.Should().Be(StatementPublicationStatus.Staged);
        var done = await Store().PublishStatementAsync(plan.Scope, run.RunId, pending.Version, "manager", "resume", default);
        done.BatchId.Should().Be(plan.BatchId);
    }

    [FundAccountDatabaseFact]
    public async Task ChangedSameRevision_IsRetainedAsConflict_LaterCorrectionRetainsOriginal()
    {
        var original = await PlanAsync();
        async Task<StatementPublicationRun> Submit(StatementPublicationPlan plan)
        {
            var run = await Stage(plan);
            return await Store().PublishStatementAsync(plan.Scope, run.RunId, run.Version, "operator", null, default);
        }
        var first = await Submit(original);
        var replacement = Guid.NewGuid();
        var movement = original.Rows[0].Line! with
        {
            BatchId = replacement,
            LineId = Guid.NewGuid(),
            Amount = 20,
            ClosingBalance = 120,
            TransactionDate = Close.AddDays(-4)
        };
        var changed = original with
        {
            BatchId = replacement,
            NormalizedDigest = Sha256Digest.ComputeUtf8("changed"),
            Inflows = 20,
            ClosingBalance = 120,
            Rows = [original.Rows[0] with { Line = movement }, original.Rows[1]]
        };
        (await Submit(changed)).Status.Should().Be(StatementPublicationStatus.Conflict);
        (await Count("bank_statement_batch", "account_id", original.Scope.AccountId)).Should().Be(1);
        var corrected = await Submit(changed with
        {
            Revision = 2,
            Rows = [changed.Rows[0] with { Line = movement with { StatementRevision = 2 } }, changed.Rows[1]]
        });
        corrected.ReplacesBatchId.Should().Be(first.BatchId);
        corrected.ReceiptId!.Value.Should().NotBe(first.ReceiptId!.Value);
        (await Count("financial_activity_impact", "receipt_id", corrected.ReceiptId!.Value)).Should().Be(3);
        (await Count("bank_statement_line", "account_id", original.Scope.AccountId)).Should().Be(2);
        (await Stage(original)).Should().Be(first);
    }

    [FundAccountDatabaseFact]
    public async Task RecoveryAndReplay_RecheckInstitutionAndFullRetainedRowIdentity()
    {
        var plan = await PlanAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Stage(plan with { BankName = "Other bank" }));
        var run = await Stage(plan);
        var changed = await Stage(plan with
        {
            Rows = [plan.Rows[0] with { Counterparty = "Different counterparty" }, plan.Rows[1]]
        });
        changed.RunId.Should().NotBe(run.RunId);
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"UPDATE {fixture.Options.Schema}.account_definition SET institution='Other bank' WHERE account_id=@id", db);
        cmd.Parameters.AddWithValue("id", plan.Scope.AccountId);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Store().PublishStatementAsync(plan.Scope, run.RunId, run.Version, "manager", "resume", default));
        (await Count("bank_statement_batch", "account_id", plan.Scope.AccountId)).Should().Be(0);
    }

    [FundAccountDatabaseFact]
    public async Task Recovery_RejectsRetargetedAccountAtSameInstitution()
    {
        var plan = await PlanAsync();
        var run = await Stage(plan);
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"UPDATE {fixture.Options.Schema}.account_definition SET bank_details=jsonb_build_object('accountNumber','changed') WHERE account_id=@id", db);
        cmd.Parameters.AddWithValue("id", plan.Scope.AccountId);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Store().PublishStatementAsync(plan.Scope, run.RunId, run.Version, "manager", "resume", default));
        (await Count("bank_statement_batch", "account_id", plan.Scope.AccountId)).Should().Be(0);
    }

    [FundAccountDatabaseFact]
    public async Task BalanceOnlyStatement_RetainsBookedCloseWithoutInventingMovement()
    {
        var seed = await PlanAsync();
        foreach (var available in new[] { false, true })
        {
            var date = available ? Close.AddDays(1) : Close;
            var plan = seed with
            {
                BatchId = Guid.NewGuid(),
                StatementDate = date,
                Counts = new(1, 1),
                Inflows = 0,
                Rows = [new(1, StatementSourceOutcome.Balance, seed.SourceDigest, Balance: 530.000001m,
                    IsAvailableBalance: available)],
                ClosingBalance = available ? null : 530.000001m
            };
            var run = await Stage(plan);
            var receipt = await Store().PublishStatementAsync(plan.Scope, run.RunId, 1, "operator", null, default);
            receipt.Status.Should().Be(StatementPublicationStatus.Published);
            receipt.ClosingBalance.Should().Be(plan.ClosingBalance);
            (await Store().GetBankStatementBatchAsync(plan.Scope.AccountId, plan.BatchId))!.LineCount.Should().Be(0);
        }
        (await Count("bank_statement_line", "account_id", seed.Scope.AccountId)).Should().Be(0);
        (await Count("bank_statement_publication", "account_id", seed.Scope.AccountId)).Should().Be(2);
    }

    [FundAccountDatabaseFact]
    public async Task IncompleteReview_AndAlteredControls_CannotPublish()
    {
        var plan = await PlanAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(plan with { Outflows = 1 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(plan with { Inflows = 11.12m }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(plan with { ClosingBalance = 1 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(plan with { Counts = new(2, 2) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Stage(plan with { SourceDigest = Sha256Digest.ComputeUtf8("foreign") }));
        var partial = plan with
        {
            Rows = [.. plan.Rows, new(4, StatementSourceOutcome.Quarantined, plan.SourceDigest, Reason: "invalid date"),
                new(5, StatementSourceOutcome.Excluded, plan.SourceDigest, Reason: "not in period")],
            Counts = new(4, 1, 1, 1, 1),
            ClosingBalance = null
        };
        var run = await Stage(partial);
        run.Status.Should().Be(StatementPublicationStatus.ReviewOnly);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().PublishStatementAsync(partial.Scope, run.RunId, run.Version, "operator", "retry", default));
        (await Count("bank_statement_batch", "account_id", plan.Scope.AccountId)).Should().Be(0);
    }
}
