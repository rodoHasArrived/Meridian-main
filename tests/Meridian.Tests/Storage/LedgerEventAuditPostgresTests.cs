using System.Data;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

[Trait("Category", "Integration")]
public sealed partial class LedgerEventAuditPostgresTests
{
    [LedgerDatabaseFact]
    public async Task PostReverseCloseReopen_RetainsActualActorsAndOneAuditPerCommittedFact()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var store = GovernedStore(database);
        var write = Write(book, period, "posting-controller");
        await store.AppendAsync(write, ct);
        var reversal = Write(book, period, "correction-controller", write.Entry.JournalEntryId);
        await store.AppendAsync(reversal, ct);
        var beforeReplay = await store.VerifyLedgerEventAuditAsync(ct);
        var retainedOriginal = (await store.GetByPeriodAsync(period.PeriodId, ct))
            .Single(entry => entry.Entry.JournalEntryId == write.Entry.JournalEntryId);
        await GovernedStore(database).AppendAsync(write, ct);
        (await store.VerifyLedgerEventAuditAsync(ct)).Should().Be(beforeReplay);
        var afterReplay = await store.GetByPeriodAsync(period.PeriodId, ct);
        afterReplay.Should().HaveCount(2);
        afterReplay.Single(entry => entry.Entry.JournalEntryId == retainedOriginal.Entry.JournalEntryId)
            .GlobalSequence.Should().Be(retainedOriginal.GlobalSequence);
        var altered = write with
        {
            Entry = new JournalEntry(write.Entry.JournalEntryId, write.Entry.Timestamp, write.Entry.Description,
                write.Entry.Lines.Select(line => new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp,
                    line.Account, line.Debit > 0m ? line.Debit + 1m : 0m, line.Credit > 0m ? line.Credit + 1m : 0m,
                    line.Description, line.Dimensions, line.Currency)).ToArray(), write.Entry.Metadata)
        };
        var changedReplay = () => GovernedStore(database).AppendAsync(altered, ct);
        await changedReplay.Should().ThrowAsync<LedgerValidationException>().WithMessage("*identity collision*");
        (await store.VerifyLedgerEventAuditAsync(ct)).Should().Be(beforeReplay);

        var soft = await store.SavePeriodAsync(period with { Status = "SoftClosed" }, period.Version,
            Close(period, "SoftClosed", "soft-close-controller"), ct);
        var hard = await store.SaveHardClosedPeriodAsync(soft with { Status = "HardClosed" }, soft.Version,
            Close(soft, "HardClosed", "hard-close-controller"), ct);
        await store.SavePeriodAsync(hard with { Status = "Open", ClosedAt = null }, hard.Version,
            Close(hard, "Open", "reopening-controller"), ct);

        var reloaded = GovernedStore(database);
        (await reloaded.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(6);
        (await SqlScalarAsync(database, "select string_agg(action || ':' || actor, ',' order by chain_sequence) from {schema}.ledger_event_audit_events", ct))
            .Should().Be("PeriodCreated:period-creator,JournalPosted:posting-controller,JournalReversed:correction-controller,PeriodClosed:soft-close-controller,PeriodClosed:hard-close-controller,PeriodReopened:reopening-controller");
        var stalePeriodReplay = () => reloaded.SavePeriodAsync(hard with { Status = "Open" }, hard.Version,
            Close(hard, "Open", "reopening-controller"), ct);
        await stalePeriodReplay.Should().ThrowAsync<InvalidOperationException>().WithMessage("*version conflict*");
        (await reloaded.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(6);
        (await reloaded.GetByPeriodAsync(period.PeriodId, ct)).Should().HaveCount(2);
    }

    [LedgerDatabaseFact]
    public async Task AuditInsertFailure_RollsBackJournalPeriodAndCloseEvent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        await SqlAsync(database, """
            create function {schema}.reject_audit() returns trigger language plpgsql as $$
            begin raise exception 'injected audit persistence failure'; end $$;
            create trigger reject_audit before insert on {schema}.ledger_event_audit_events
            for each row execute function {schema}.reject_audit();
            """, ct);
        var post = () => GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
        await post.Should().ThrowAsync<PostgresException>().WithMessage("*injected audit persistence failure*");
        var close = () => database.JournalStore.SavePeriodAsync(period with { Status = "SoftClosed" }, period.Version,
            Close(period, "SoftClosed", "controller"), ct);
        await close.Should().ThrowAsync<PostgresException>().WithMessage("*injected audit persistence failure*");
        var create = () => database.SavePeriodAsync(Guid.NewGuid(), "Open", ct);
        await create.Should().ThrowAsync<PostgresException>().WithMessage("*injected audit persistence failure*");
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().BeEmpty();
        (await database.JournalStore.GetPeriodAsync(period.PeriodId, ct))!.Status.Should().Be("Open");
        (await SqlScalarAsync(database, "select count(*) from {schema}.period_close_events", ct)).Should().Be(0L);
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(1);
    }

    [LedgerDatabaseFact]
    public async Task CallerTransactionRollback_RemovesBothJournalAndAudit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            var store = GovernedStore(database);
            var write = Write(book, period, "poster");
            await using var authority = await store.AcquirePostingAuthorityAsync(connection, transaction, [write], ct);
            await store.AppendAsync(connection, transaction, write, ct);
            await transaction.RollbackAsync(ct);
        }
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().BeEmpty();
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(1);
    }

    [LedgerDatabaseFact]
    public async Task ConcurrentIndependentStores_RetainOneUnforkedChain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var writes = Enumerable.Range(0, 6).Select(i => Write(book, period, $"poster-{i}")).ToArray();
        await Task.WhenAll(writes.Select(async write =>
        {
            // SERIALIZABLE is an existing store contract: retry the complete transaction, never
            // an audit insert alone. Every retry retains the original journal/command identity.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await GovernedStore(database).AppendAsync(write, ct);
                    return;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure && attempt < 10)
                {
                    await Task.Delay(10, ct);
                }
            }
        }));
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(7);
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().HaveCount(6);
        (await SqlScalarAsync(database, "select count(distinct subject_id) from {schema}.ledger_event_audit_events where subject_kind = 'journal'", ct)).Should().Be(6L);
    }

    [LedgerDatabaseFact]
    public async Task ManyPostingsAtOnce_NeverHoldEveryConnectionTheirOwnChecksNeed()
    {
        // DL-30: each posting kept its connection while its checks opened another from the same pool.
        const int Postings = 24;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var smallPool = new NpgsqlConnectionStringBuilder(database.Options.ConnectionString)
        {
            MaxPoolSize = 8,
            Timeout = 5
        }.ConnectionString;
        var options = new LedgerJournalStoreOptions
        {
            ConnectionString = smallPool,
            SchemaName = database.Options.SchemaName,
            RequireGovernedPostingCommand = true,
            RequireExpectedVersion = true
        };
        var writes = Enumerable.Range(0, Postings).Select(i => Write(book, period, $"poster-{i}")).ToArray();

        await Task.WhenAll(writes.Select(write => Task.Run(() =>
            new PostgresLedgerJournalStore(options, postingAuthorities: () =>
            [
                .. LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities()
                    .Select(authority => new ConnectingAuthority(authority, smallPool))
            ]).AppendAsync(write, ct), ct)));

        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().HaveCount(Postings);
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(Postings + 1);
    }

    [Fact]
    public async Task PostingAdmission_WaitsForAPlace_AndGoesAheadWhenTheWaitIsOver()
    {
        var pool = $"Host=admission-{Guid.NewGuid():N};Maximum Pool Size=8";
        LedgerPostingAdmission.PlacesFor(pool).Should().Be(1);
        LedgerPostingAdmission.PlacesFor("Host=h").Should().Be(12);

        var first = await LedgerPostingAdmission.EnterAsync(pool, TimeSpan.FromSeconds(30), CancellationToken.None);
        var second = LedgerPostingAdmission.EnterAsync(pool, TimeSpan.FromSeconds(30), CancellationToken.None);
        second.IsCompleted.Should().BeFalse();
        using (await LedgerPostingAdmission.EnterAsync(pool, TimeSpan.Zero, CancellationToken.None))
            second.IsCompleted.Should().BeFalse("a posting that went ahead without a place must not free one");
        first.Dispose();
        first.Dispose();
        using var place = await second.WaitAsync(TimeSpan.FromSeconds(10));

        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var act = () => LedgerPostingAdmission.EnterAsync(pool, TimeSpan.FromSeconds(30), cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Holds a second connection for the length of the posting, as the entity lifecycle check does.</summary>
    private sealed class ConnectingAuthority(ILedgerPostingAuthority inner, string connectionString) : ILedgerPostingAuthority
    {
        public string ControlName => inner.ControlName;

        public async Task<IAsyncDisposable> AcquireAsync(
            IReadOnlyList<LedgerPostingAuthorityContext> contexts, CancellationToken ct = default)
        {
            var connection = new NpgsqlConnection(connectionString);
            try
            {
                await connection.OpenAsync(ct);
                await inner.AcquireAsync(contexts, ct);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }

    [LedgerDatabaseFact]
    public async Task ParallelPostingsToUnrelatedBooks_AllSucceedWithoutACallerRetry()
    {
        const int Books = 3;
        const int PostingsPerBook = 6;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var targets = new List<(LedgerBookRecord Book, LedgerAccountingPeriod Period)>();
        for (var i = 0; i < Books; i++)
            targets.Add(await CreatePeriodAsync(database, ct));

        // Each process posts to its own book, one entry at a time. They share only the audit chain.
        using var start = new Barrier(Books);
        await Task.WhenAll(targets.Select(target => Task.Run(async () =>
        {
            var store = GovernedStore(database);
            start.SignalAndWait(ct);
            for (var i = 0; i < PostingsPerBook; i++)
                await store.AppendAsync(Write(target.Book, target.Period, $"poster-{i}"), ct);
        }, ct)));

        foreach (var (_, period) in targets)
            (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().HaveCount(PostingsPerBook);
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(Books * (PostingsPerBook + 1));
    }

    [LedgerDatabaseFact]
    public async Task PostingQueue_IsLeftAfterEveryPosting_AndNeverBlocksOneForGood()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        var schema = database.Options.SchemaName;
        await using var holder = new NpgsqlConnection(database.Options.ConnectionString);
        await using var waiter = new NpgsqlConnection(database.Options.ConnectionString);
        await holder.OpenAsync(ct);
        await waiter.OpenAsync(ct);

        await GovernedStore(database).AppendAsync(Write(book, period, "first"), ct);

        // Free again after a posting, although its connection went back to the pool.
        (await TryLockAsync(waiter)).Should().BeTrue();
        await UnlockAsync(waiter);

        await using (await LedgerPostingQueue.EnterAsync(holder, schema, LedgerPostingQueue.LongestWait, ct))
        {
            (await TryLockAsync(waiter)).Should().BeFalse();
            await using (await LedgerPostingQueue.EnterAsync(waiter, schema, TimeSpan.FromMilliseconds(100), ct))
            {
                // Gave up waiting, and the connection still works.
                (await TryLockAsync(waiter)).Should().BeFalse();
            }

            await GovernedStore(database).AppendAsync(Write(book, period, "second"), ct);
        }

        (await TryLockAsync(waiter)).Should().BeTrue();
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().HaveCount(2);

        async Task<bool> TryLockAsync(NpgsqlConnection connection) => await ScalarAsync(connection, "pg_try_advisory_lock");

        async Task UnlockAsync(NpgsqlConnection connection) => await ScalarAsync(connection, "pg_advisory_unlock");

        async Task<bool> ScalarAsync(NpgsqlConnection connection, string function)
        {
            await using var command = new NpgsqlCommand($"select {function}(hashtextextended(@key, 0))", connection);
            command.Parameters.AddWithValue("key", $"{schema}:ledger-posting-queue");
            return (bool)(await command.ExecuteScalarAsync(ct))!;
        }
    }

    [LedgerDatabaseFact]
    public async Task TamperDeleteAndHeadRollback_FailClosedBeforeNextMutation()
    {
        string[] corruptions =
        [
            "update {schema}.ledger_event_audit_events set actor = 'forged' where chain_sequence = 1",
            "delete from {schema}.ledger_event_audit_events where chain_sequence = 1",
            "delete from {schema}.ledger_event_audit_events where chain_sequence = 2",
            "delete from {schema}.ledger_event_audit_head",
            "insert into {schema}.ledger_event_audit_genesis values ('journal', gen_random_uuid(), 1)",
            "update {schema}.ledger_event_audit_head set next_sequence = 1, last_hash = null",
            // Internally consistent tail rollback still leaves a retained, uncovered journal.
            "delete from {schema}.ledger_event_audit_events where chain_sequence = 2; update {schema}.ledger_event_audit_head set next_sequence = 2, last_hash = (select entry_hash from {schema}.ledger_event_audit_events where chain_sequence = 1)"
        ];
        foreach (var corruption in corruptions)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
            var (book, period) = await CreatePeriodAsync(database, ct);
            await GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
            await SqlAsync(database, "alter table {schema}.ledger_event_audit_events disable trigger user; " + corruption, ct);
            var verify = () => database.JournalStore.VerifyLedgerEventAuditAsync(ct);
            await verify.Should().ThrowAsync<LedgerValidationException>().WithMessage("*audit integrity failure*");
            var next = () => GovernedStore(database).AppendAsync(Write(book, period, "next-poster"), ct);
            await next.Should().ThrowAsync<LedgerValidationException>().WithMessage("*audit integrity failure*");
            (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().ContainSingle();
        }
    }

    [LedgerDatabaseFact]
    public async Task HeadDisagreement_ReportsTheLinkTheHeadDisagreesWithAndTheFullScan()
    {
        // (corruption, expected failed sequence relative to the final retained link N)
        (string Sql, Func<long, long> Expected)[] cases =
        [
            ("update {schema}.ledger_event_audit_head set last_hash = repeat('0', 64)", n => n),
            ("update {schema}.ledger_event_audit_head set next_sequence = 2, last_hash = (select entry_hash from {schema}.ledger_event_audit_events where chain_sequence = 1)", _ => 2),
            ("update {schema}.ledger_event_audit_head set next_sequence = next_sequence + 1", n => n + 1),
        ];
        foreach (var (sql, expected) in cases)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
            var (book, period) = await CreatePeriodAsync(database, ct);
            await GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
            var finalLink = (long)(await SqlScalarAsync(database, "select max(chain_sequence) from {schema}.ledger_event_audit_events", ct))!;
            finalLink.Should().BeGreaterThan(1);
            await SqlAsync(database, sql, ct);

            var verify = () => database.JournalStore.VerifyLedgerEventAuditAsync(ct);

            var failure = (await verify.Should().ThrowAsync<LedgerValidationException>().WithMessage("*disagree*")).Which;
            failure.Data[LedgerEventAuditFailureData.FailedSequence].Should().Be(expected(finalLink));
            failure.Data[LedgerEventAuditFailureData.ChainedEventsVerified].Should().Be(finalLink, "every retained link verified before the head was compared");
            failure.Data[LedgerEventAuditFailureData.FailureKind].Should().Be(LedgerEventAuditFailureKinds.HeadDisagreement);
        }
    }

    [LedgerDatabaseFact]
    public async Task UnauditedPeriodMutation_IsDetected()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (_, period) = await CreatePeriodAsync(database, ct);
        await SqlAsync(database, $"update {{schema}}.accounting_periods set label = 'unaudited change' where period_id = '{period.PeriodId:D}'", ct);
        var verify = () => database.JournalStore.VerifyLedgerEventAuditAsync(ct);
        await verify.Should().ThrowAsync<LedgerValidationException>().WithMessage("*covered*");
    }

    [LedgerDatabaseFact]
    public async Task AddedNestedJournalMetadataAndLegDimensionKeys_AreDetectedBeforeNextPost()
    {
        string[] corruptions =
        [
            "update {schema}.journal_entries set metadata = metadata || '{\"unrecordedEvidence\":\"forged\"}'::jsonb",
            "update {schema}.journal_legs set dimensions = coalesce(dimensions, '{}'::jsonb) || '{\"unrecordedDimension\":\"forged\"}'::jsonb"
        ];
        foreach (var corruption in corruptions)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
            var (book, period) = await CreatePeriodAsync(database, ct);
            var store = GovernedStore(database);
            await store.AppendAsync(Write(book, period, "poster", dimensions: new(CostCenterId: "audit-fixture")), ct);
            // Privileged corruption injection in a disposable schema only. Normal writes remain
            // protected by immutable-row triggers, which are restored before verification.
            await SqlAsync(database, """
                alter table {schema}.journal_entries disable trigger user;
                alter table {schema}.journal_legs disable trigger user;
                """ + corruption + ";" + """
                alter table {schema}.journal_entries enable trigger user;
                alter table {schema}.journal_legs enable trigger user;
                """, ct);
            var verify = () => store.VerifyLedgerEventAuditAsync(ct);
            await verify.Should().ThrowAsync<LedgerValidationException>().WithMessage("*audit coverage*");
            var next = () => store.AppendAsync(Write(book, period, "next-poster"), ct);
            await next.Should().ThrowAsync<LedgerValidationException>().WithMessage("*audit coverage*");
            (await store.GetByPeriodAsync(period.PeriodId, ct)).Should().ContainSingle();
        }
    }

    [LedgerDatabaseFact]
    public async Task UpgradeDeclaresGenesis_RerunCannotExemptNewFactsOrRecreateMissingHead()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        period = await database.JournalStore.SavePeriodAsync(period with { Label = "Reviewed May period" }, period.Version, ct: ct);
        await GovernedStore(database).AppendAsync(Write(book, period, "legacy-poster"), ct);
        // Reproduce a pre-036 database shape in this disposable schema only.
        await SqlAsync(database, "drop table {schema}.ledger_event_audit_events, {schema}.ledger_event_audit_genesis, {schema}.ledger_event_audit_head", ct);
        await ReapplyAuditMigrationAsync(database, ct);
        var genesis = await database.JournalStore.VerifyLedgerEventAuditAsync(ct);
        genesis.ChainedEvents.Should().Be(0);
        genesis.UnprotectedGenesisFacts.Should().Be(2);
        (await SqlScalarAsync(database, "select subject_version from {schema}.ledger_event_audit_genesis where subject_kind = 'period'", ct))
            .Should().Be(period.Version);
        await GovernedStore(database).AppendAsync(Write(book, period, "new-poster"), ct);
        await ReapplyAuditMigrationAsync(database, ct);
        var rerun = await database.JournalStore.VerifyLedgerEventAuditAsync(ct);
        rerun.ChainedEvents.Should().Be(1);
        rerun.UnprotectedGenesisFacts.Should().Be(2);
        rerun.GenesisAtUtc.Should().Be(genesis.GenesisAtUtc);
        await SqlAsync(database, "delete from {schema}.ledger_event_audit_head", ct);
        var migrate = () => ReapplyAuditMigrationAsync(database, ct);
        await migrate.Should().ThrowAsync<PostgresException>().WithMessage("*head is missing*");
    }

    [LedgerDatabaseFact]
    public async Task LegacyActorAbsenceAndAdditiveDatabaseColumns_DoNotInventAttribution()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var period = await database.SavePeriodAsync(Guid.NewGuid(), "Open", ct);
        await SqlAsync(database, "alter table {schema}.accounting_periods add column future_nullable_field text null", ct);
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(1);
        (await SqlScalarAsync(database, "select actor is null from {schema}.ledger_event_audit_events", ct)).Should().Be(true);
        period.PeriodId.Should().NotBeEmpty();
    }

    [LedgerDatabaseFact]
    public async Task AdditiveJournalAndLegSqlColumns_PreserveExistingSnapshotVerification()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        await GovernedStore(database).AppendAsync(Write(book, period, "poster"), ct);
        await SqlAsync(database, """
            alter table {schema}.journal_entries add column future_nullable_field text null;
            alter table {schema}.journal_legs add column future_nullable_field text null;
            """, ct);
        (await database.JournalStore.VerifyLedgerEventAuditAsync(ct)).ChainedEvents.Should().Be(2);
    }

    private static async Task<(LedgerBookRecord Book, LedgerAccountingPeriod Period)> CreatePeriodAsync(LedgerPostgresTestDatabase database, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var book = new LedgerBookRecord(Guid.NewGuid(), "fund-audit", Guid.NewGuid(), FundStructureNodeKindDto.Fund,
            "Audit fixture", "USD", now, now);
        await database.JournalStore.SaveLedgerBookAsync(book, ct);
        var period = new LedgerAccountingPeriod(Guid.NewGuid(), book.LedgerBookId, 2026, 5, "May 2026",
            new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0)
        { MutationActor = "period-creator" };
        return (book, await database.JournalStore.SavePeriodAsync(period, 0, ct: ct));
    }

    // Isolate audit-chain persistence from independently tested lifecycle/agreement policy while
    // retaining both required named controls and the real append authority scope.
    private static PostgresLedgerJournalStore GovernedStore(LedgerPostgresTestDatabase database) => new(new LedgerJournalStoreOptions
    {
        ConnectionString = database.Options.ConnectionString,
        SchemaName = database.Options.SchemaName,
        RequireGovernedPostingCommand = true,
        RequireExpectedVersion = true
    }, postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);

    private static LedgerJournalEntryWrite Write(LedgerBookRecord book, LedgerAccountingPeriod period, string actor,
        Guid? reverses = null, LedgerLineDimensionSet? dimensions = null)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.Parse("2026-05-20T12:00:00Z");
        const string description = "Reviewed audit integration posting";
        var journal = new JournalEntry(id, at, description,
        [
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset), reverses is null ? 100m : 0m, reverses is null ? 0m : 100m, description, dimensions: dimensions),
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Revenue", LedgerAccountType.Revenue), reverses is null ? 0m : 100m, reverses is null ? 100m : 0m, description, dimensions: dimensions)
        ]);
        var command = new AccountingPostingCommandDto(Guid.NewGuid(), book.LedgerBookId, period.PeriodId,
            new(2026, 5, 20), at, $"audit:{id:D}",
            Intent: reverses is null ? AccountingPostingIntentDto.Originating : AccountingPostingIntentDto.Reversal,
            SourceEventId: Guid.NewGuid(), SourceJournalEntryId: reverses, ExpectedVersion: period.Version,
            ApprovalState: AccountingPostingApprovalStateDto.Approved, ApprovalId: $"review:{id:D}",
            OperatorRationale: "Explicit independent controller approval for the retained balanced fixture.", LedgerBookId: book.LedgerBookId)
        {
            Actor = actor,
            BookContext = new AccountingBookContextDto(book.LedgerBookId, book.FundProfileId, book.FundStructureNodeId,
                book.FundStructureNodeKind, book.DisplayName, book.BaseCurrency, book.AccountingBasis,
                book.AccountingPolicyId, book.AccountingPolicyVersion, period.PeriodId)
        };
        return new(journal, book.LedgerBookId, period.PeriodId, PostingCommand: command, LedgerBookId: book.LedgerBookId);
    }

    private static PeriodCloseEventRecord Close(LedgerAccountingPeriod period, string target, string actor) =>
        new(Guid.NewGuid(), period.PeriodId, period.Status, target, actor, "Reviewed period transition", DateTimeOffset.UtcNow);

    private static async Task SqlAsync(LedgerPostgresTestDatabase database, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql.Replace("{schema}", $"\"{database.Options.SchemaName}\"", StringComparison.Ordinal);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ReapplyAuditMigrationAsync(LedgerPostgresTestDatabase database, CancellationToken ct)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        var root = directory?.FullName ?? throw new InvalidOperationException("Repository root is required.");
        var sql = await File.ReadAllTextAsync(Path.Combine(root, "src", "Meridian.Storage", "Ledger", "Migrations",
            "V_ledger_036__ledger_event_audit_chain.sql"), ct);
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql.Replace("__SCHEMA__", $"\"{database.Options.SchemaName}\"", StringComparison.Ordinal);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static async Task<object?> SqlScalarAsync(LedgerPostgresTestDatabase database, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql.Replace("{schema}", $"\"{database.Options.SchemaName}\"", StringComparison.Ordinal);
        return await command.ExecuteScalarAsync(ct);
    }
}
