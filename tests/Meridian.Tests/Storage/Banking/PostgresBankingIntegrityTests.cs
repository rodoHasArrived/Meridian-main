using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;
using Meridian.Storage.Banking;
using Meridian.Tests.FinancialOperations.Banking;
using Meridian.TestSupport;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage.Banking;

[Trait("Category", "Integration")]
public sealed class PostgresBankingIntegrityTests : IAsyncLifetime
{
    private const string ConnectionStringVariable = "MERIDIAN_BANKING_CONNECTION_STRING";
    private PostgresTestServer? _server;

    public async Task InitializeAsync()
    {
        _server = await PostgresTestServer.CreateAsync(ConnectionStringVariable).ConfigureAwait(false);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
        }
    }

    [BankingDatabaseFact]
    public async Task PaymentLifecycle_MatchesSharedServiceContract()
    {
        var (_, service) = await CreateServiceAsync("banking_contract", CancellationToken.None);
        await BankingServiceContractTests.AssertPaymentContractAsync(service);
    }

    [BankingDatabaseFact]
    public async Task CompanyListing_MatchesSharedServiceContract()
    {
        var (_, service) = await CreateServiceAsync("banking_company", CancellationToken.None);
        await BankingServiceContractTests.AssertCompanyScopeAsync(service);
    }

    [BankingDatabaseFact]
    public async Task Migration007_ReplacesTheBookConstraint_AndKeepsEarlierRows()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (options, service) = await CreateServiceAsync("banking_scope_upgrade", cts.Token);
        var entityId = Guid.NewGuid();
        var unowned = Guid.NewGuid();
        var bound = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cts.Token);
        async Task ExecuteAsync(string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cts.Token);
        }

        string Insert(Guid id, string tenant, string company, string book) => $"""
            INSERT INTO {options.Schema}.pending_payments
                (pending_payment_id, entity_id, amount, effective_date, status, initiated_at, currency, tenant_id, company_id, ledger_book_id)
            VALUES ('{id}', '{entityId}', 10, DATE '2026-02-01', 0, now(), 'USD', {tenant}, {company}, {book});
            """;

        // The state migration 004 left behind, holding rows it admitted.
        await ExecuteAsync($"""
            ALTER TABLE {options.Schema}.pending_payments DROP CONSTRAINT ck_pending_payments_company_scope;
            DROP INDEX {options.Schema}.ix_pending_payments_company_pending;
            ALTER TABLE {options.Schema}.pending_payments ADD CONSTRAINT ck_pending_payments_book_binding CHECK (
                (tenant_id IS NULL AND company_id IS NULL AND ledger_book_id IS NULL)
                OR (tenant_id IS NOT NULL AND company_id IS NOT NULL AND ledger_book_id IS NOT NULL)) NOT VALID;
            DELETE FROM {options.Schema}.schema_migrations WHERE filename = '007_payment_company_scope.sql';
            """);
        await ExecuteAsync(Insert(unowned, "NULL", "NULL", "NULL"));
        await ExecuteAsync(Insert(bound, "'tenant-a'", "'company-a'", $"'{Guid.NewGuid()}'"));
        var beforeUpgrade = () => ExecuteAsync(Insert(Guid.NewGuid(), "'tenant-a'", "'company-a'", "NULL"));
        await Assert.ThrowsAsync<PostgresException>(beforeUpgrade);

        await new BankingMigrationRunner(options).EnsureMigratedAsync(cts.Token);
        // The script itself is safe to apply again, not only skipped by the ledger.
        await ExecuteAsync($"DELETE FROM {options.Schema}.schema_migrations WHERE filename = '007_payment_company_scope.sql';");
        await new BankingMigrationRunner(options).EnsureMigratedAsync(cts.Token);

        (await service.GetPaymentAsync(unowned, cts.Token))!.TenantId.Should().BeNull("no owner is inferred for an earlier payment");
        await ExecuteAsync(Insert(Guid.NewGuid(), "'tenant-a'", "'company-a'", "NULL"));
        var listed = await service.GetPendingPaymentsForCompanyAsync("tenant-a", "company-a", cts.Token);
        listed.Payments.Should().HaveCount(2).And.Contain(payment => payment.PendingPaymentId == bound);
        listed.HasUnattributed.Should().BeTrue();
        foreach (var (tenant, company, book) in new[]
                 { ("NULL", "NULL", $"'{Guid.NewGuid()}'"), ("'tenant-a'", "NULL", "NULL"), ("NULL", "'company-a'", "NULL"), ("'tenant-a'", "' '", "NULL") })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Insert(Guid.NewGuid(), tenant, company, book)));
            refused.ConstraintName.Should().Be("ck_pending_payments_company_scope");
        }
    }

    [BankingDatabaseFact]
    public async Task TransferTerms_MatchSharedServiceContract_AndCannotChangeOnceRetained()
    {
        var (options, service) = await CreateServiceAsync("banking_terms", CancellationToken.None);
        var store = new PostgresBankingStore(options);
        await BankingServiceContractTests.AssertTransferTermsAsync(service);

        var pending = await service.InitiatePaymentAsync(Guid.NewGuid(), new InitiatePaymentRequest(
            10m, new DateOnly(2026, 2, 1), null, null, "USD",
            Direction: PaymentDirection.Debit, ExternalBankAccountId: "account-1"));
        await store.UpsertPendingPaymentAsync(pending);
        foreach (var changed in new[] { pending with { Direction = PaymentDirection.Credit }, pending with { ExternalBankAccountId = "account-2" } })
        {
            var rewrite = () => store.UpsertPendingPaymentAsync(changed);
            await rewrite.Should().ThrowAsync<InvalidOperationException>();
        }

        (await store.GetPendingPaymentAsync(pending.PendingPaymentId))!
            .Should().BeEquivalentTo(pending, comparison => comparison.Excluding(payment => payment.InitiatedAt));
    }

    [BankingDatabaseFact]
    public async Task BankTransaction_CanOnlyBeVoided()
    {
        var (options, _) = await CreateServiceAsync("banking_guard", CancellationToken.None);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        async Task<int> RunAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteNonQueryAsync();
        }
        var table = $"{options.Schema}.bank_transactions";
        await RunAsync($"""
            INSERT INTO {table} (bank_transaction_id, entity_id, transaction_type, effective_date, transaction_date,
                settlement_date, amount, recorded_at)
            VALUES (gen_random_uuid(), gen_random_uuid(), 'Deposit', '2026-02-01', '2026-02-01', '2026-02-01', 10, now());
            """);
        async Task RefusedAsync(string sql)
        {
            var rewrite = () => RunAsync(sql);
            await rewrite.Should().ThrowAsync<PostgresException>(sql).WithMessage("*append-only*");
        }

        await RefusedAsync($"UPDATE {table} SET amount = 11");
        await RefusedAsync($"UPDATE {table} SET amount = 11, is_voided = TRUE");
        await RefusedAsync($"DELETE FROM {table}");
        await RefusedAsync($"TRUNCATE {table} CASCADE");
        (await RunAsync($"UPDATE {table} SET is_voided = TRUE")).Should().Be(1);
        await RefusedAsync($"UPDATE {table} SET is_voided = FALSE");
    }

    [BankingDatabaseFact]
    public async Task PaymentAmounts_MatchSharedServiceContract()
    {
        var (_, service) = await CreateServiceAsync("banking_amounts", CancellationToken.None);
        await BankingServiceContractTests.AssertPaymentAmountsAsync(service);
    }

    [BankingDatabaseFact]
    public async Task UpgradeWithAZeroAmountPayment_KeepsItButOnlyLetsItBeClosed()
    {
        var (options, service) = await CreateServiceAsync("banking_zero", CancellationToken.None);
        var request = new InitiatePaymentRequest(10m, new DateOnly(2026, 2, 1), null, null, "USD") { BoundInitiatedBy = "maker" };
        var payment = await service.InitiatePaymentAsync(Guid.NewGuid(), request);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        // The state an earlier version could leave: a tiny amount that the column rounded to zero.
        await using (var legacy = new NpgsqlCommand($"""
            ALTER TABLE {options.Schema}.pending_payments DROP CONSTRAINT ck_pending_payments_amount_positive;
            UPDATE {options.Schema}.pending_payments SET amount = 0;
            """, connection))
            await legacy.ExecuteNonQueryAsync();
        var script = await File.ReadAllTextAsync(Path.Combine(
            AppContext.BaseDirectory, "Banking", "Migrations", "008_payment_amount_positive.sql"));
        await using (var upgrade = new NpgsqlCommand(script.Replace("__SCHEMA__", options.Schema, StringComparison.Ordinal), connection))
            await upgrade.ExecuteNonQueryAsync();

        (await service.GetPaymentAsync(payment.PendingPaymentId))!.Amount.Should().Be(0m);
        var approve = () => service.ApprovePaymentAsync(payment.PendingPaymentId, new ApprovePaymentRequest("ok", "checker"));
        await approve.Should().ThrowAsync<BankingException>().WithMessage("*can only be rejected*");
        await service.RejectPaymentAsync(payment.PendingPaymentId, new RejectPaymentRequest("zero amount", "checker"));
        (await service.GetPaymentAsync(payment.PendingPaymentId))!.Status.Should().Be(PaymentApprovalStatus.Rejected);

        await service.InitiatePaymentAsync(Guid.NewGuid(), request);
        await using var insert = new NpgsqlCommand($"UPDATE {options.Schema}.pending_payments SET amount = -1 WHERE status = 0", connection);
        await insert.Invoking(command => command.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
    }

    [BankingDatabaseFact]
    public async Task PaymentSavedWithAnAmountItsCurrencyCannotPay_CanOnlyBeRejected()
    {
        var (options, service) = await CreateServiceAsync("banking_fine", CancellationToken.None);
        var request = new InitiatePaymentRequest(100.50m, new DateOnly(2026, 2, 1), null, null, "USD") { BoundInitiatedBy = "maker" };
        var fine = await service.InitiatePaymentAsync(Guid.NewGuid(), request);
        var noCurrency = await service.InitiatePaymentAsync(Guid.NewGuid(), request);
        // States an earlier version could leave: a finer amount, and a payment without a currency.
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using (var legacy = new NpgsqlCommand($"""
            UPDATE {options.Schema}.pending_payments SET amount = 100.0050 WHERE pending_payment_id = @fine;
            UPDATE {options.Schema}.pending_payments SET currency = NULL WHERE pending_payment_id = @no_currency;
            """, connection))
        {
            legacy.Parameters.AddWithValue("fine", fine.PendingPaymentId);
            legacy.Parameters.AddWithValue("no_currency", noCurrency.PendingPaymentId);
            await legacy.ExecuteNonQueryAsync();
        }

        var approve = () => service.ApprovePaymentAsync(fine.PendingPaymentId, new ApprovePaymentRequest("ok", "checker"));
        await approve.Should().ThrowAsync<BankingException>().WithMessage("*finer amount than USD*");
        await service.RejectPaymentAsync(fine.PendingPaymentId, new RejectPaymentRequest("too fine", "checker"));
        (await service.GetPaymentAsync(fine.PendingPaymentId))!.Status.Should().Be(PaymentApprovalStatus.Rejected);

        var asYen = () => service.RemediatePaymentCurrencyAsync(
            noCurrency.PendingPaymentId, new RemediatePaymentCurrencyRequest("JPY", "from the bank file", "checker"));
        await asYen.Should().ThrowAsync<BankingException>().WithMessage("*finer amount than JPY*");
        (await service.GetPaymentAsync(noCurrency.PendingPaymentId))!.Currency.Should().BeNull();
        await service.RemediatePaymentCurrencyAsync(
            noCurrency.PendingPaymentId, new RemediatePaymentCurrencyRequest("USD", "from the bank file", "checker"));
        (await service.ApprovePaymentAsync(noCurrency.PendingPaymentId, new ApprovePaymentRequest("ok", "checker")))!
            .Status.Should().Be(PaymentApprovalStatus.Approved);
    }

    [BankingDatabaseFact]
    public async Task RequestKey_MatchesSharedServiceContract()
    {
        var (_, service) = await CreateServiceAsync("banking_request_key", CancellationToken.None);
        await BankingServiceContractTests.AssertRequestKeyAsync(service);
    }

    [BankingDatabaseFact]
    public async Task SimultaneousRequestsWithOneKey_CreateOnePayment()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (_, service) = await CreateServiceAsync("banking_request_race", cts.Token);
        var entity = Guid.NewGuid();
        var request = new InitiatePaymentRequest(10m, new DateOnly(2026, 2, 1), null, null, "USD", RequestKey: "retry-storm");

        var payments = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.InitiatePaymentAsync(entity, request, cts.Token))));

        payments.Select(payment => payment.PendingPaymentId).Distinct().Should().ContainSingle();
        (await service.GetPendingPaymentsAsync(entity, cts.Token)).Should().ContainSingle();
    }

    [BankingDatabaseFact]
    public async Task CompetingReviews_MatchSharedServiceContract()
    {
        var (_, service) = await CreateServiceAsync("banking_reviews", CancellationToken.None);
        await BankingServiceContractTests.AssertCompetingReviewsAsync(service);
    }

    [BankingDatabaseFact]
    public async Task EvidenceRacingApproval_MatchesSharedServiceContract()
    {
        var (_, service) = await CreateServiceAsync("banking_race", CancellationToken.None);
        await BankingServiceContractTests.AssertEvidenceRacingApprovalAsync(service);
    }

    [BankingDatabaseFact]
    public async Task UnknownPaymentsAndEvidenceKinds_MatchSharedServiceContract()
    {
        var (_, service) = await CreateServiceAsync("banking_kinds", CancellationToken.None);
        await BankingServiceContractTests.AssertUnknownPaymentsAndEvidenceKindsAsync(service);
    }

    [BankingDatabaseFact]
    public async Task Migration003_ShouldPreserveGenericRowsAndLeaveLegacyPaymentCurrencyUnresolved()
    {
        var options = CreateOptions("banking_legacy");
        var legacyPaymentId = Guid.NewGuid();
        var legacyPendingPaymentId = Guid.NewGuid();
        var legacyRejectPaymentId = Guid.NewGuid();
        var entityId = Guid.NewGuid();
        var genericTransactionId = Guid.NewGuid();

        await using (var connection = new NpgsqlConnection(options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE SCHEMA {options.Schema};
                CREATE TABLE {options.Schema}.pending_payments (
                    pending_payment_id UUID NOT NULL PRIMARY KEY,
                    entity_id UUID NOT NULL,
                    amount NUMERIC(19,4) NOT NULL,
                    effective_date DATE NOT NULL,
                    external_ref TEXT,
                    notes TEXT,
                    status SMALLINT NOT NULL DEFAULT 0,
                    reviewed_by TEXT,
                    review_notes TEXT,
                    initiated_at TIMESTAMPTZ NOT NULL,
                    reviewed_at TIMESTAMPTZ);
                CREATE TABLE {options.Schema}.bank_transactions (
                    bank_transaction_id UUID NOT NULL PRIMARY KEY,
                    entity_id UUID NOT NULL,
                    transaction_type TEXT NOT NULL,
                    effective_date DATE NOT NULL,
                    transaction_date DATE NOT NULL,
                    settlement_date DATE NOT NULL,
                    amount NUMERIC(19,4) NOT NULL,
                    currency TEXT NOT NULL DEFAULT 'USD',
                    external_ref TEXT,
                    recorded_at TIMESTAMPTZ NOT NULL,
                    is_voided BOOLEAN NOT NULL DEFAULT FALSE);
                INSERT INTO {options.Schema}.pending_payments
                    (pending_payment_id, entity_id, amount, effective_date, status, initiated_at)
                VALUES (@payment_id, @entity_id, 125.00, DATE '2026-02-01', 1, now());
                INSERT INTO {options.Schema}.pending_payments
                    (pending_payment_id, entity_id, amount, effective_date, status, initiated_at)
                VALUES (@pending_payment_id, @entity_id, 250.00, DATE '2026-02-02', 0, now());
                INSERT INTO {options.Schema}.pending_payments
                    (pending_payment_id, entity_id, amount, effective_date, status, initiated_at)
                VALUES (@reject_payment_id, @entity_id, 275.00, DATE '2026-02-03', 0, now());
                INSERT INTO {options.Schema}.bank_transactions
                    (bank_transaction_id, entity_id, transaction_type, effective_date,
                     transaction_date, settlement_date, amount, currency, recorded_at, is_voided)
                VALUES (@transaction_id, @entity_id, 'InterestPayment', DATE '2026-02-01',
                        DATE '2026-02-01', DATE '2026-02-03', 125.00, 'USD', now(), false);
                """;
            command.Parameters.AddWithValue("payment_id", legacyPaymentId);
            command.Parameters.AddWithValue("pending_payment_id", legacyPendingPaymentId);
            command.Parameters.AddWithValue("reject_payment_id", legacyRejectPaymentId);
            command.Parameters.AddWithValue("entity_id", entityId);
            command.Parameters.AddWithValue("transaction_id", genericTransactionId);
            await command.ExecuteNonQueryAsync();
        }

        await new BankingMigrationRunner(options).EnsureMigratedAsync();
        await new BankingMigrationRunner(options).EnsureMigratedAsync();
        var store = new PostgresBankingStore(options);
        var legacyPayment = await store.GetPendingPaymentAsync(legacyPaymentId);
        var genericTransaction = (await store.GetBankTransactionsAsync(entityId)).Single();

        legacyPayment.Should().NotBeNull();
        legacyPayment!.Currency.Should().BeNull("migration 003 must not invent historical USD intent currency");
        genericTransaction.BankTransactionId.Should().Be(genericTransactionId);
        genericTransaction.PendingPaymentId.Should().BeNull();
        genericTransaction.EvidenceId.Should().BeNull();
        genericTransaction.CanonicalInputHash.Should().BeNull();

        await using (var connection = new NpgsqlConnection(options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT count(*)
                FROM {options.Schema}.schema_migrations
                WHERE filename = '003_payment_intent_integrity.sql';
                """;
            ((long)(await command.ExecuteScalarAsync() ?? 0L)).Should().Be(1);
        }

        var service = new PostgresBankingService(store);
        var approveLegacy = () => service.ApprovePaymentAsync(
            legacyPendingPaymentId,
            new ApprovePaymentRequest("should remain pending", "reviewer"));
        var approvalException = await Assert.ThrowsAsync<BankingException>(approveLegacy);
        approvalException.Message.Should().Contain("Remediate this legacy intent before approval");
        (await store.GetPendingPaymentAsync(legacyPendingPaymentId))!.Status
            .Should().Be(PaymentApprovalStatus.Pending);

        var remediated = await service.RemediatePaymentCurrencyAsync(
            legacyPendingPaymentId,
            new RemediatePaymentCurrencyRequest(
                " eur ",
                "Recovered from signed source instruction",
                "currency-operator"));
        remediated.Should().NotBeNull();
        remediated!.Currency.Should().Be("EUR");
        remediated.CurrencyRemediatedBy.Should().Be("currency-operator");
        remediated.CurrencyRemediationReason.Should().Be("Recovered from signed source instruction");
        remediated.CurrencyRemediatedAt.Should().NotBeNull();

        var duplicateRemediation = () => service.RemediatePaymentCurrencyAsync(
            legacyPendingPaymentId,
            new RemediatePaymentCurrencyRequest("USD", "Attempted replacement", "other-operator"));
        await Assert.ThrowsAsync<BankingConflictException>(duplicateRemediation);
        var approvedLegacy = await service.ApprovePaymentAsync(
            legacyPendingPaymentId,
            new ApprovePaymentRequest("currency repaired", "reviewer"));
        approvedLegacy!.Status.Should().Be(PaymentApprovalStatus.Approved);
        approvedLegacy.Currency.Should().Be("EUR");
        approvedLegacy.CurrencyRemediatedBy.Should().Be("currency-operator");

        var rejectedLegacy = await service.RejectPaymentAsync(
            legacyRejectPaymentId,
            new RejectPaymentRequest("currency unresolved", "reviewer"));
        rejectedLegacy!.Status.Should().Be(PaymentApprovalStatus.Rejected,
            "rejection must remain available to close an unsafe legacy intent");

        var act = () => service.RecordPaymentBankEvidenceAsync(
            legacyPaymentId,
            new RecordPaymentBankEvidenceRequest(
                "BankConfirmation",
                EvidenceId: "legacy-confirmation"));

        var exception = await Assert.ThrowsAsync<BankingException>(act);
        exception.Message.Should().Contain("Remediate this legacy intent");
        (await store.GetBankTransactionsAsync(entityId)).Should().ContainSingle();
    }

    [BankingDatabaseFact]
    public async Task ApproveAndRejectConcurrentBarrier_ShouldPersistOneTerminalDecision()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (options, service) = await CreateServiceAsync("banking_cas", cts.Token);
        var pending = await service.InitiatePaymentAsync(
            Guid.NewGuid(),
            new InitiatePaymentRequest(1_000m, new DateOnly(2026, 2, 1), null, null, "USD"),
            cts.Token);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(PendingPaymentDto? Payment, Exception? Error)> CaptureAsync(
            Func<Task<PendingPaymentDto?>> transition)
        {
            await start.Task.WaitAsync(cts.Token);
            try
            {
                return (await transition(), null);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        }

        var approve = CaptureAsync(() => service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("approve", "approver"),
            cts.Token));
        var reject = CaptureAsync(() => service.RejectPaymentAsync(
            pending.PendingPaymentId,
            new RejectPaymentRequest("reject", "rejector"),
            cts.Token));
        start.SetResult();
        var outcomes = await Task.WhenAll(approve, reject);

        outcomes.Should().ContainSingle(outcome => outcome.Payment != null);
        outcomes.Should().ContainSingle(outcome => outcome.Error is BankingConflictException);
        var restarted = new PostgresBankingService(new PostgresBankingStore(options));
        var retained = await restarted.GetPaymentAsync(pending.PendingPaymentId, cts.Token);
        retained!.Status.Should().Be(outcomes.Single(outcome => outcome.Payment is not null).Payment!.Status);
    }

    [BankingDatabaseFact]
    public async Task PendingPaymentInsert_ShouldBeIdempotentButNeverRewriteIntentOrTerminalDecision()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (options, service) = await CreateServiceAsync("banking_immutable_intent", cts.Token);
        var pending = await service.InitiatePaymentAsync(
            Guid.NewGuid(),
            new InitiatePaymentRequest(1_250m, new DateOnly(2026, 2, 7), "immutable", null, "USD"),
            cts.Token);
        var store = new PostgresBankingStore(options);

        await store.UpsertPendingPaymentAsync(pending, cts.Token);

        var changedEconomics = () => store.UpsertPendingPaymentAsync(
            pending with { Amount = 1_251m },
            cts.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(changedEconomics);
        (await store.GetPendingPaymentAsync(pending.PendingPaymentId, cts.Token))!
            .Amount.Should().Be(1_250m);

        var approved = await service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("approved once", "reviewer"),
            cts.Token);
        approved.Should().NotBeNull();

        var resetDecision = () => store.UpsertPendingPaymentAsync(pending, cts.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(resetDecision);
        var retained = await store.GetPendingPaymentAsync(pending.PendingPaymentId, cts.Token);
        retained!.Status.Should().Be(PaymentApprovalStatus.Approved);
        retained.ReviewNotes.Should().Be("approved once");
        retained.ReviewedBy.Should().Be("reviewer");
    }

    [BankingDatabaseFact]
    public async Task BookBoundPayment_ShouldRetainItsBindingAndNeverRebindOnReplay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (options, _) = await CreateServiceAsync("banking_book_binding", cts.Token);
        var store = new PostgresBankingStore(options);
        var book = Guid.NewGuid();
        var pending = new PendingPaymentDto(Guid.NewGuid(), Guid.NewGuid(), 250m, new DateOnly(2026, 6, 1), null, null,
            PaymentApprovalStatus.Pending, null, null, DateTimeOffset.UtcNow, null, "USD",
            TenantId: "tenant-a", CompanyId: "company-a", LedgerBookId: book);

        await store.UpsertPendingPaymentAsync(pending, cts.Token);
        await store.UpsertPendingPaymentAsync(pending, cts.Token);
        var rebind = () => store.UpsertPendingPaymentAsync(pending with { LedgerBookId = Guid.NewGuid() }, cts.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(rebind);
        var retained = await store.GetPendingPaymentAsync(pending.PendingPaymentId, cts.Token);
        (retained!.TenantId, retained.CompanyId, retained.LedgerBookId).Should().Be(("tenant-a", "company-a", book));
    }

    [BankingDatabaseFact]
    public async Task ApproveTransition_ShouldRefuseTheInitiatorInsideTheStatement()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (options, _) = await CreateServiceAsync("banking_initiator_separation", cts.Token);
        var store = new PostgresBankingStore(options);
        var pending = new PendingPaymentDto(Guid.NewGuid(), Guid.NewGuid(), 250m, new DateOnly(2026, 6, 1), null, null,
            PaymentApprovalStatus.Pending, null, null, DateTimeOffset.UtcNow, null, "USD", InitiatedBy: "Maker");

        await store.UpsertPendingPaymentAsync(pending, cts.Token);
        (await store.GetPendingPaymentAsync(pending.PendingPaymentId, cts.Token))!.InitiatedBy.Should().Be("Maker");

        // The store guards separation itself, so a caller that skips the service check still cannot
        // approve its own payment; the comparison ignores case and surrounding space.
        var self = await store.TryTransitionPendingPaymentAsync(pending.PendingPaymentId, PaymentApprovalStatus.Approved,
            " maker ", "own approval", DateTimeOffset.UtcNow, cts.Token);
        self.Should().BeNull();
        (await store.GetPendingPaymentAsync(pending.PendingPaymentId, cts.Token))!.Status.Should().Be(PaymentApprovalStatus.Pending);

        var checker = await store.TryTransitionPendingPaymentAsync(pending.PendingPaymentId, PaymentApprovalStatus.Approved,
            "checker", "independent approval", DateTimeOffset.UtcNow, cts.Token);
        checker!.Status.Should().Be(PaymentApprovalStatus.Approved);
        checker.InitiatedBy.Should().Be("Maker");
    }

    [BankingDatabaseFact]
    public async Task ConcurrentEvidenceIdentityConflict_RetainsOneCanonicalResult()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (_, service) = await CreateServiceAsync("banking_conflicting_evidence", cts.Token);
        await Meridian.Tests.FinancialOperations.Banking.BankingServiceContractTests
            .AssertConcurrentEvidenceIdentityConflictAsync(service);
    }

    [BankingDatabaseFact]
    public async Task RecordEvidence_ConcurrentReplayConflictAndRestart_ShouldRetainOneCanonicalResult()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (options, service) = await CreateServiceAsync("banking_replay", cts.Token);
        var entityId = Guid.NewGuid();
        var pending = await service.InitiatePaymentAsync(
            entityId,
            new InitiatePaymentRequest(2_500m, new DateOnly(2026, 2, 2), "payment-2500", null, "gbp"),
            cts.Token);
        pending.Currency.Should().Be("GBP");
        (await new PostgresBankingStore(options).GetPendingPaymentAsync(pending.PendingPaymentId, cts.Token))!
            .Currency.Should().Be("GBP");
        await service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("approved", "reviewer"),
            cts.Token);
        var request = new RecordPaymentBankEvidenceRequest(
            "BankConfirmation",
            TransactionDate: new DateOnly(2026, 2, 3),
            SettlementDate: new DateOnly(2026, 2, 4),
            Amount: 2_500m,
            Currency: "GBP",
            ExternalRef: "bank-2500",
            RecordedBy: "cash-ops",
            EvidenceId: "bank-event-2500");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = Enumerable.Range(0, 20)
            .Select(async _ =>
            {
                await start.Task.WaitAsync(cts.Token);
                return await service.RecordPaymentBankEvidenceAsync(
                    pending.PendingPaymentId,
                    request,
                    cts.Token);
            })
            .ToArray();
        start.SetResult();
        var retained = await Task.WhenAll(writes);

        retained.Should().OnlyContain(transaction =>
            transaction != null &&
            transaction.BankTransactionId == retained[0]!.BankTransactionId);
        (await service.GetBankTransactionsAsync(entityId, cts.Token)).Should().ContainSingle();

        var restarted = new PostgresBankingService(new PostgresBankingStore(options));
        var replay = await restarted.RecordPaymentBankEvidenceAsync(
            pending.PendingPaymentId,
            request,
            cts.Token);
        replay!.BankTransactionId.Should().Be(retained[0]!.BankTransactionId);
        replay.CanonicalInputHash.Should().Be(retained[0]!.CanonicalInputHash);

        var conflict = () => restarted.RecordPaymentBankEvidenceAsync(
            pending.PendingPaymentId,
            request with { ExternalRef = "different-bank-reference" },
            cts.Token);
        await Assert.ThrowsAsync<BankingConflictException>(conflict);
        (await restarted.GetBankTransactionsAsync(entityId, cts.Token)).Should().ContainSingle();
    }

    [BankingDatabaseFact]
    public async Task RecordEvidence_ShouldReverifyEntityAmountAndCurrencyInsideStoreTransaction()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (options, service) = await CreateServiceAsync("banking_binding", cts.Token);
        var entityId = Guid.NewGuid();
        var pending = await service.InitiatePaymentAsync(
            entityId,
            new InitiatePaymentRequest(600m, new DateOnly(2026, 2, 5), null, null, "EUR"),
            cts.Token);
        await service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("Approved for the test", "reviewer"),
            cts.Token);
        var store = new PostgresBankingStore(options);

        BankTransactionDto Candidate(Guid candidateEntityId, decimal amount, string currency, string evidenceId)
            => new(
                Guid.NewGuid(),
                candidateEntityId,
                "BankConfirmation",
                pending.EffectiveDate,
                pending.EffectiveDate,
                pending.EffectiveDate,
                amount,
                currency,
                null,
                DateTimeOffset.UtcNow,
                false,
                "cash-ops",
                pending.PendingPaymentId,
                evidenceId,
                new string('A', 64));

        var wrongEntity = await store.RecordPaymentBankEvidenceAsync(
            Candidate(Guid.NewGuid(), 600m, "EUR", "wrong-entity"),
            cts.Token);
        var wrongAmount = await store.RecordPaymentBankEvidenceAsync(
            Candidate(entityId, 601m, "EUR", "wrong-amount"),
            cts.Token);
        var wrongCurrency = await store.RecordPaymentBankEvidenceAsync(
            Candidate(entityId, 600m, "USD", "wrong-currency"),
            cts.Token);

        wrongEntity.Status.Should().Be(PaymentBankEvidenceWriteStatus.PaymentBindingConflict);
        wrongAmount.Status.Should().Be(PaymentBankEvidenceWriteStatus.PaymentBindingConflict);
        wrongCurrency.Status.Should().Be(PaymentBankEvidenceWriteStatus.PaymentBindingConflict);
        (await store.GetBankTransactionsAsync(entityId, cts.Token)).Should().BeEmpty();
    }

    [BankingDatabaseFact]
    public async Task RecordEvidence_CancellationWhileInsertIsBlocked_ShouldRollbackWithoutEvidence()
    {
        using var overallCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (options, service) = await CreateServiceAsync("banking_cancel", overallCts.Token);
        var entityId = Guid.NewGuid();
        var pending = await service.InitiatePaymentAsync(
            entityId,
            new InitiatePaymentRequest(700m, new DateOnly(2026, 2, 6), null, null, "USD"),
            overallCts.Token);
        await service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("Approved for the test", "reviewer"),
            overallCts.Token);

        await using var blockerConnection = new NpgsqlConnection(options.ConnectionString);
        await blockerConnection.OpenAsync(overallCts.Token);
        await using var blockerTransaction = await blockerConnection.BeginTransactionAsync(overallCts.Token);
        await using (var blockerCommand = blockerConnection.CreateCommand())
        {
            blockerCommand.Transaction = blockerTransaction;
            blockerCommand.CommandText = $"LOCK TABLE {options.Schema}.bank_transactions IN ACCESS EXCLUSIVE MODE;";
            await blockerCommand.ExecuteNonQueryAsync(overallCts.Token);
        }

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
        var write = service.RecordPaymentBankEvidenceAsync(
            pending.PendingPaymentId,
            new RecordPaymentBankEvidenceRequest(
                "BankConfirmation",
                EvidenceId: "cancelled-bank-event"),
            writeCts.Token);
        await WaitForBlockedInsertAsync(options, overallCts.Token);
        await writeCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        await blockerTransaction.RollbackAsync(overallCts.Token);
        (await service.GetBankTransactionsAsync(entityId, overallCts.Token)).Should().BeEmpty();
    }

    private BankingStoreOptions CreateOptions(string prefix)
    {
        _server.Should().NotBeNull();
        return new BankingStoreOptions
        {
            ConnectionString = _server!.ConnectionString,
            Schema = _server.CreateSchemaName(prefix)
        };
    }

    private async Task<(BankingStoreOptions Options, PostgresBankingService Service)> CreateServiceAsync(
        string prefix,
        CancellationToken ct)
    {
        var options = CreateOptions(prefix);
        await new BankingMigrationRunner(options).EnsureMigratedAsync(ct);
        return (options, new PostgresBankingService(new PostgresBankingStore(options)));
    }

    private static async Task WaitForBlockedInsertAsync(
        BankingStoreOptions options,
        CancellationToken ct)
    {
        await using var observer = new NpgsqlConnection(options.ConnectionString);
        await observer.OpenAsync(ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using var command = observer.CreateCommand();
            command.CommandText =
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_stat_activity
                    WHERE pid <> pg_backend_pid()
                      AND wait_event_type = 'Lock'
                      AND query ILIKE @query_pattern);
                """;
            command.Parameters.AddWithValue("query_pattern", $"%INSERT INTO {options.Schema}.bank_transactions%");
            if (await command.ExecuteScalarAsync(ct) is true)
            {
                return;
            }

            await Task.Yield();
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class BankingDatabaseFactAttribute : FactAttribute
{
    private const string DisableDockerVariable = "MERIDIAN_DISABLE_DOCKER_TESTS";
    private const string ConnectionStringVariable = "MERIDIAN_BANKING_CONNECTION_STRING";

    public BankingDatabaseFactAttribute()
    {
        if (string.Equals(
                Environment.GetEnvironmentVariable(DisableDockerVariable),
                "true",
                StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Banking PostgreSQL tests are skipped because {DisableDockerVariable}=true.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(PostgresTestServer.ResolveExternalConnectionString(ConnectionStringVariable)))
        {
            return;
        }

        if (!DockerAvailability.IsDockerAvailable())
        {
            Skip = "Banking PostgreSQL tests are skipped because Docker is unavailable. " +
                   $"Start Docker or set {ConnectionStringVariable} to an external PostgreSQL instance.";
        }
    }
}
