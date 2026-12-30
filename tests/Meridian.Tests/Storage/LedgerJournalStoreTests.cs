using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Data;
using System.Reflection;
using System.Text.Json;

namespace Meridian.Tests.Storage;

public sealed class LedgerJournalStoreTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task HardClose_PostgresRechecksBalancesAfterEarlierAppendCommits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var period = await database.SavePeriodAsync(Guid.NewGuid(), "SoftClosed", ct);
        var write = BuildBalancedJournalWrite(period.PeriodId, DateTimeOffset.Parse("2026-05-31T21:00:00Z")) with
        {
            PostingKind = LedgerPostingKindDto.ClosingEntry
        };
        await using var postingConnection = new NpgsqlConnection(database.Options.ConnectionString);
        await postingConnection.OpenAsync(ct);
        await using var postingTransaction = await postingConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await database.JournalStore.AppendAsync(postingConnection, postingTransaction, write, ct);

        var closeApplication = $"close-after-append-{Guid.NewGuid():N}";
        var closeStore = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(database.Options.ConnectionString)
            {
                ApplicationName = closeApplication
            }.ConnectionString,
            SchemaName = database.Options.SchemaName
        });
        var closeTask = closeStore.SaveHardClosedPeriodAsync(
            period with { Status = "HardClosed" }, period.Version,
            new PeriodCloseEventRecord(Guid.NewGuid(), period.PeriodId, "SoftClosed", "HardClosed",
                "controller", "Balance refresh after waiting", DateTimeOffset.UtcNow), ct);
        await WaitForAdvisoryLockWaitAsync(database.Options.ConnectionString, closeApplication, ct, "transactionid");
        closeTask.IsCompleted.Should().BeFalse("hard close must wait for the earlier append to commit");
        await postingTransaction.CommitAsync(ct);

        var awaitClose = async () => await closeTask;
        await awaitClose.Should().ThrowAsync<LedgerBookValidationException>().WithMessage("*remain non-zero*");
        var retained = await database.JournalStore.GetPeriodAsync(period.PeriodId, ct);
        retained!.Status.Should().Be("SoftClosed");
        retained.Version.Should().Be(period.Version);
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().ContainSingle();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task HardClose_PostgresPeriodLockRejectsConcurrentFabricatedClosingEntry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var period = await database.SavePeriodAsync(Guid.NewGuid(), "SoftClosed", ct);
        var write = BuildBalancedJournalWrite(period.PeriodId, DateTimeOffset.Parse("2026-05-31T21:00:00Z")) with
        {
            PostingKind = LedgerPostingKindDto.ClosingEntry
        };
        LedgerPeriodPostingGuard.Validate(write, period);

        var closeApplication = $"hard-close-{Guid.NewGuid():N}";
        var appendApplication = $"late-close-entry-{Guid.NewGuid():N}";
        var closeStore = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(database.Options.ConnectionString)
            {
                ApplicationName = closeApplication
            }.ConnectionString,
            SchemaName = database.Options.SchemaName
        });
        await using var blocker = new NpgsqlConnection(database.Options.ConnectionString);
        await blocker.OpenAsync(ct);
        var lockKey = Random.Shared.NextInt64(1, long.MaxValue);
        await using (var setup = blocker.CreateCommand())
        {
            // This test-only trigger pauses the real close transaction after it holds the period row.
            setup.CommandText = $"""
                create function {database.Options.SchemaName}.pause_hard_close_for_test()
                returns trigger language plpgsql as $$
                begin
                    if new.status = 'HardClosed' then
                        perform pg_advisory_xact_lock({lockKey});
                    end if;
                    return new;
                end;
                $$;
                create trigger pause_hard_close_for_test before update
                on {database.Options.SchemaName}.accounting_periods
                for each row execute function {database.Options.SchemaName}.pause_hard_close_for_test();
                """;
            await setup.ExecuteNonQueryAsync(ct);
        }

        await using var blockingTransaction = await blocker.BeginTransactionAsync(ct);
        await using (var hold = blocker.CreateCommand())
        {
            hold.Transaction = blockingTransaction;
            hold.CommandText = "select pg_advisory_xact_lock(@key);";
            hold.Parameters.AddWithValue("key", lockKey);
            await hold.ExecuteNonQueryAsync(ct);
        }

        await using var appendConnection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(database.Options.ConnectionString)
            {
                ApplicationName = appendApplication
            }.ConnectionString);
        await appendConnection.OpenAsync(ct);
        await using var appendTransaction = await appendConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var closeTask = closeStore.SaveHardClosedPeriodAsync(
            period with { Status = "HardClosed" }, period.Version,
            new PeriodCloseEventRecord(Guid.NewGuid(), period.PeriodId, "SoftClosed", "HardClosed",
                "controller", "Concurrent close proof", DateTimeOffset.UtcNow), ct);
        Task? appendTask = null;
        try
        {
            await WaitForAdvisoryLockWaitAsync(database.Options.ConnectionString, closeApplication, ct);
            appendTask = database.JournalStore.AppendAsync(appendConnection, appendTransaction, write, ct);
            await WaitForAdvisoryLockWaitAsync(database.Options.ConnectionString, appendApplication, ct, "transactionid");
            appendTask.IsCompleted.Should().BeFalse("the durable append must wait behind the closing period transaction");
        }
        finally
        {
            await blockingTransaction.RollbackAsync(CancellationToken.None);
        }

        var closed = await closeTask;
        closed.Status.Should().Be("HardClosed");
        closed.Version.Should().Be(period.Version + 1);
        var awaitAppend = async () => await appendTask!;
        await awaitAppend.Should().ThrowAsync<LedgerValidationException>().WithMessage("*hard-closed*");
        await appendTransaction.RollbackAsync(ct);
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().BeEmpty();

        // A fresh request after close must fail too, even when it claims to be a closing entry.
        var retry = async () => await database.JournalStore.AppendAsync(write, ct);
        await retry.Should().ThrowAsync<LedgerValidationException>().WithMessage("*hard-closed*");
        (await database.JournalStore.GetByPeriodAsync(period.PeriodId, ct)).Should().BeEmpty();
    }

    [Fact]
    public void LedgerJournalStoreOptions_DefaultsToLedgerSchemaAndPeriodLocking()
    {
        var options = new LedgerJournalStoreOptions();

        options.SchemaName.Should().Be("ledger");
        options.EnablePeriodLocking.Should().BeTrue();
        options.ConnectionString.Should().BeEmpty();
    }

    [Fact]
    public void AddLedgerJournalStore_RegistersOptionsAndStore()
    {
        const string connectionString = "Host=localhost;Database=meridian_test;Username=meridian;Password=secret";
        var services = new ServiceCollection();

        services.AddLedgerJournalStore(connectionString);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<LedgerJournalStoreOptions>().ConnectionString.Should().Be(connectionString);
        var journalStore = provider.GetRequiredService<ILedgerJournalStore>();
        journalStore.Should().BeOfType<PostgresLedgerJournalStore>();
        provider.GetRequiredService<ITransactionalLedgerJournalStore>().Should().BeSameAs(journalStore);
        provider.GetRequiredService<ILedgerReportingSnapshotSource>().Should().BeSameAs(journalStore);
        provider.GetRequiredService<IAccountingConfigurationStore>().Should().BeOfType<PostgresAccountingConfigurationStore>();
        provider.GetRequiredService<IAccountingActionAuditStore>().Should().BeOfType<PostgresAccountingConfigurationStore>();
        provider.GetRequiredService<LedgerMigrationRunner>().Should().NotBeNull();
        provider.GetRequiredService<PostgresLedgerCurrencyBackfill>().Should().NotBeNull();
        provider.GetRequiredService<ILedgerBookService>().Should().BeOfType<PostgresLedgerBookService>();
    }

    [Fact]
    public void AddLedgerJournalStore_RejectsBlankConnectionString()
    {
        var services = new ServiceCollection();

        var act = () => services.AddLedgerJournalStore(" ");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*connection string*");
    }

    [Fact]
    public async Task AppendAsync_UnbalancedJournal_RejectsBeforeOpeningConnection()
    {
        var store = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions());
        var write = new LedgerJournalEntryWrite(
            BuildUnbalancedJournalEntry(),
            AggregateId: Guid.NewGuid(),
            PeriodId: Guid.NewGuid());

        var act = () => store.AppendAsync(write);

        await act.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("*not balanced*");
    }

    [Fact]
    public async Task QueryAsync_EmptyFilter_RejectsBeforeOpeningConnection()
    {
        var store = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions());

        var act = () => store.QueryAsync(new LedgerJournalEntryQuery());

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*At least one journal query filter is required*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportingSnapshot_RequiresExactBookBeforeOpeningConnection(bool emptyBook)
    {
        var store = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions());
        var query = new LedgerJournalEntryQuery(
            LedgerBookId: emptyBook ? Guid.Empty : null,
            EffectiveTo: new DateOnly(2026, 5, 31));

        var capture = () => store.CaptureReportingSnapshotAsync(query);

        await capture.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*ledger book is required*");
    }

    [Fact]
    public async Task ReportingSnapshot_RejectsEmptyRequestedPeriodBeforeOpeningConnection()
    {
        var store = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions());

        var capture = () => store.CaptureReportingSnapshotAsync(new(LedgerBookId: Guid.NewGuid()), Guid.Empty);

        await capture.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*valid accounting period is required*");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task QueryAsync_ExactJournalPreservesCompleteEntryAndBookPeriodTenantScope()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("fund-journal-detail", "tenant-alpha");
        var now = DateTimeOffset.Parse("2026-05-15T12:00:00Z");
        var book = new LedgerBookRecord(Guid.NewGuid(), "fund-journal-detail", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Journal detail book", "USD", now, now);
        await database.JournalStore.SaveLedgerBookAsync(book);
        var otherBook = book with { LedgerBookId = Guid.NewGuid(), FundStructureNodeId = Guid.NewGuid() };
        await database.JournalStore.SaveLedgerBookAsync(otherBook);
        var period = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(
            Guid.NewGuid(), book.LedgerBookId, 2026, 5, "2026-05", new(2026, 5, 1), new(2026, 5, 31),
            "Open", now, null, 0), expectedVersion: 0);
        var otherPeriod = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(
            Guid.NewGuid(), book.LedgerBookId, 2026, 6, "2026-06", new(2026, 6, 1), new(2026, 6, 30),
            "Open", now, null, 0), expectedVersion: 0);
        var target = BuildBalancedJournalWrite(period.PeriodId, now) with
        {
            AggregateId = book.LedgerBookId,
            LedgerBookId = book.LedgerBookId
        };
        target = target with
        {
            Entry = new JournalEntry(target.Entry.JournalEntryId, target.Entry.Timestamp, target.Entry.Description,
                target.Entry.Lines.Select(line => line with
                {
                    ChartAccount = StandardChartOfAccounts.Instance.GetPostingReference(line.Account),
                    Memo = "Retained line memo"
                }).ToArray(), target.Entry.Metadata)
        };
        var neighbor = BuildBalancedJournalWrite(period.PeriodId, now.AddMinutes(1)) with
        {
            AggregateId = book.LedgerBookId,
            LedgerBookId = book.LedgerBookId
        };
        await database.JournalStore.AppendAsync(target);
        await database.JournalStore.AppendAsync(neighbor);
        var owner = new PostgresLedgerJournalStore(database.Options, new FixedQueryTenantAccessor("tenant-alpha"),
            TenantScopeEnforcementOptions.FailClosed);
        var query = new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId,
            PeriodId: period.PeriodId, JournalEntryId: target.Entry.JournalEntryId);

        var selected = await owner.QueryAsync(query);

        var entry = selected.Should().ContainSingle().Which.Entry;
        entry.JournalEntryId.Should().Be(target.Entry.JournalEntryId);
        entry.Lines.Should().BeEquivalentTo(target.Entry.Lines);
        entry.IsBalanced.Should().BeTrue("exact selection must hydrate every leg of the requested journal");
        (await owner.QueryAsync(new LedgerJournalEntryQuery(JournalEntryId: target.Entry.JournalEntryId)))
            .Should().ContainSingle().Which.Entry.JournalEntryId.Should().Be(target.Entry.JournalEntryId);
        (await owner.QueryAsync(query with { LedgerBookId = otherBook.LedgerBookId })).Should().BeEmpty();
        (await owner.QueryAsync(query with { PeriodId = otherPeriod.PeriodId })).Should().BeEmpty();
        (await owner.QueryAsync(query with { JournalEntryId = Guid.NewGuid() })).Should().BeEmpty();
        var foreign = new PostgresLedgerJournalStore(database.Options, new FixedQueryTenantAccessor("tenant-beta"),
            TenantScopeEnforcementOptions.FailClosed);
        (await foreign.QueryAsync(query)).Should().BeEmpty("knowing the journal identity must not bypass tenant scope");

        var prefixQuery = query with
        {
            JournalEntryId = null,
            JournalEntryIdPrefix = target.Entry.JournalEntryId.ToString("D")[..23].ToUpperInvariant()
        };
        (await owner.QueryAsync(prefixQuery)).Should().ContainSingle().Which.Entry.JournalEntryId.Should().Be(target.Entry.JournalEntryId);
        (await owner.QueryAsync(prefixQuery with { LedgerBookId = otherBook.LedgerBookId })).Should().BeEmpty();
        (await foreign.QueryAsync(prefixQuery)).Should().BeEmpty();
    }

    [Fact]
    public void ExecutionLineageFilter_MatchesExactMetadataIdentifiersOnly()
    {
        var fillId = Guid.Parse("6F8B2C1E-0000-4000-8000-000000000001");
        var (fillSql, fillParameters) = PostgresLedgerJournalStore.BuildExecutionLineageFilter(new LedgerJournalEntryQuery(FillId: fillId));
        fillSql.Should().Be(" and je_filter.metadata ->> 'fillId' = @execution_fill_id");
        fillParameters.Should().ContainSingle().Which.Should().Be(("execution_fill_id", (object)"6f8b2c1e-0000-4000-8000-000000000001"),
            "metadata stores GUIDs in lowercase D form");

        var (orderSql, orderParameters) = PostgresLedgerJournalStore.BuildExecutionLineageFilter(new LedgerJournalEntryQuery(OrderId: " PO-1 "));
        orderSql.Should().Be(" and je_filter.metadata -> 'tags' ->> 'source.orderId' = @execution_order_id");
        orderParameters.Should().ContainSingle().Which.Should().Be(("execution_order_id", (object)"PO-1"));

        var orderGuid = Guid.NewGuid();
        var (guidSql, guidParameters) = PostgresLedgerJournalStore.BuildExecutionLineageFilter(new LedgerJournalEntryQuery(OrderId: orderGuid.ToString("N")));
        guidSql.Should().Contain("'source.orderId' = @execution_order_id").And.Contain("->> 'orderId' = @execution_order_guid");
        guidParameters.Should().Contain(("execution_order_guid", (object)orderGuid.ToString("D")));

        PostgresLedgerJournalStore.BuildExecutionLineageFilter(new LedgerJournalEntryQuery(LedgerBookId: Guid.NewGuid()))
            .Sql.Should().BeEmpty();
    }

    [Fact]
    public void ExecutionLineageFilter_ComparesExactlyTheExpressionsMigration075Indexes()
    {
        // The partial expression indexes are used only when the filter compares the identical expression.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? migrationPath = null;
        while (directory is not null && migrationPath is null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "Meridian.Storage", "Ledger", "Migrations",
                "V_ledger_075__journal_execution_lineage_indexes.sql");
            migrationPath = File.Exists(candidate) ? candidate : null;
            directory = directory.Parent;
        }
        migrationPath.Should().NotBeNull("the execution-lineage index migration ships with the store");
        var migration = File.ReadAllText(migrationPath!);

        var sql = PostgresLedgerJournalStore.BuildExecutionLineageFilter(new LedgerJournalEntryQuery(FillId: Guid.NewGuid())).Sql
            + PostgresLedgerJournalStore.BuildExecutionLineageFilter(new LedgerJournalEntryQuery(OrderId: Guid.NewGuid().ToString())).Sql;
        foreach (var expression in new[] { "metadata ->> 'fillId'", "metadata -> 'tags' ->> 'source.orderId'", "metadata ->> 'orderId'" })
        {
            sql.Should().Contain($"je_filter.{expression} =");
            migration.Should().Contain($"(({expression}))").And.Contain($"where ({expression}) is not null");
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task QueryAsync_ExecutionLineageFindsPostingsByRecordedFillAndOrderWithinBookAndTenant()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("fund-lineage", "tenant-alpha");
        var now = DateTimeOffset.Parse("2026-05-15T12:00:00Z");
        var book = new LedgerBookRecord(Guid.NewGuid(), "fund-lineage", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Lineage book", "USD", now, now);
        await database.JournalStore.SaveLedgerBookAsync(book);
        var otherBook = book with { LedgerBookId = Guid.NewGuid(), FundStructureNodeId = Guid.NewGuid() };
        await database.JournalStore.SaveLedgerBookAsync(otherBook);
        var period = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(
            Guid.NewGuid(), book.LedgerBookId, 2026, 5, "2026-05", new(2026, 5, 1), new(2026, 5, 31),
            "Open", now, null, 0), expectedVersion: 0);
        LedgerJournalEntryWrite Write(DateTimeOffset at, JournalEntryMetadata metadata)
        {
            var write = BuildBalancedJournalWrite(period.PeriodId, at) with { AggregateId = book.LedgerBookId, LedgerBookId = book.LedgerBookId };
            return write with { Entry = new JournalEntry(write.Entry.JournalEntryId, write.Entry.Timestamp, write.Entry.Description, write.Entry.Lines, metadata) };
        }
        var fillA = Guid.NewGuid();
        var fillB = Guid.NewGuid();
        var orderGuid = Guid.NewGuid();
        var taggedFill = Write(now, new JournalEntryMetadata(ActivityType: "trade-fill", FillId: fillA,
            Tags: new Dictionary<string, string> { ["source.orderId"] = "PO-1" }));
        var guidOrderFill = Write(now.AddMinutes(1), new JournalEntryMetadata(ActivityType: "trade-fill", OrderId: orderGuid, FillId: fillB));
        var unrelated = Write(now.AddMinutes(2), new JournalEntryMetadata(ActivityType: "margin-interest"));
        foreach (var write in new[] { taggedFill, guidOrderFill, unrelated })
            await database.JournalStore.AppendAsync(write);
        var owner = new PostgresLedgerJournalStore(database.Options, new FixedQueryTenantAccessor("tenant-alpha"),
            TenantScopeEnforcementOptions.FailClosed);

        (await owner.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, FillId: fillA)))
            .Should().ContainSingle().Which.Entry.JournalEntryId.Should().Be(taggedFill.Entry.JournalEntryId);
        (await owner.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, OrderId: "PO-1")))
            .Should().ContainSingle().Which.Entry.JournalEntryId.Should().Be(taggedFill.Entry.JournalEntryId);
        (await owner.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, OrderId: orderGuid.ToString("D").ToUpperInvariant())))
            .Should().ContainSingle().Which.Entry.JournalEntryId.Should().Be(guidOrderFill.Entry.JournalEntryId);
        (await owner.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book.LedgerBookId, OrderId: "PO-2"))).Should().BeEmpty();
        (await owner.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: otherBook.LedgerBookId, FillId: fillA))).Should().BeEmpty();
        var foreign = new PostgresLedgerJournalStore(database.Options, new FixedQueryTenantAccessor("tenant-beta"),
            TenantScopeEnforcementOptions.FailClosed);
        (await foreign.QueryAsync(new LedgerJournalEntryQuery(FillId: fillA))).Should().BeEmpty("a fill identifier must not bypass tenant scope");

        var fee = Write(now.AddMinutes(3), new JournalEntryMetadata(ActivityType: "trade-commission", FillId: fillA));
        await database.JournalStore.AppendAsync(fee);
        var result = await LedgerExecutionPostings.ReadAsync(owner, book.LedgerBookId, "PO-1", [fillA, fillA]);
        result.Select(p => p.Record.Entry.JournalEntryId).Should().BeEquivalentTo(
            [taggedFill.Entry.JournalEntryId, fee.Entry.JournalEntryId]);
        (await LedgerExecutionPostings.ReadAsync(foreign, book.LedgerBookId, "PO-1", [fillA])).Should().BeEmpty();
        (await LedgerExecutionPostings.ReadAsync(owner, otherBook.LedgerBookId, "PO-1", [fillA])).Should().BeEmpty();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task QueryAsync_EffectiveWindow_IncludesEntryPostedAfterWindow()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        // The posting belongs to June even though its economic effective date is in May.
        // Querying by effective date must not require posting into an out-of-range period.
        var period = BuildAccountingPeriod("Open") with
        {
            PeriodId = periodId,
            LedgerBookId = null,
            PeriodNo = 6,
            Label = "2026-06",
            StartDate = new DateOnly(2026, 6, 1),
            EndDate = new DateOnly(2026, 6, 30),
            OpenedAt = DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
            Version = 0
        };
        await database.JournalStore.SavePeriodAsync(period, expectedVersion: 0);
        var postedAt = DateTimeOffset.Parse("2026-06-15T14:30:00Z");
        var write = BuildBalancedJournalWrite(periodId, postedAt);
        write = write with
        {
            Entry = new JournalEntry(
                write.Entry.JournalEntryId,
                write.Entry.Timestamp,
                write.Entry.Description,
                write.Entry.Lines,
                new JournalEntryMetadata(EffectiveDate: new DateOnly(2026, 5, 30)))
        };
        await database.JournalStore.AppendAsync(write);

        var oldPostingWindow = await database.JournalStore.QueryAsync(
            new LedgerJournalEntryQuery(
                OccurredFrom: DateTimeOffset.Parse("2026-05-01T00:00:00Z"),
                OccurredTo: DateTimeOffset.Parse("2026-05-31T23:59:59Z")));
        var effectiveWindow = await database.JournalStore.QueryAsync(
            new LedgerJournalEntryQuery(
                EffectiveFrom: new DateOnly(2026, 5, 1),
                EffectiveTo: new DateOnly(2026, 5, 31)));

        oldPostingWindow.Should().BeEmpty("the entry was posted in June");
        effectiveWindow.Should().ContainSingle().Which.Entry.JournalEntryId
            .Should().Be(write.Entry.JournalEntryId);
    }

    [Fact]
    public async Task AppendAsync_TypedPostingCommandWithoutBookContext_RejectsBeforeOpeningConnection()
    {
        var ledgerBookId = Guid.NewGuid();
        var write = BuildBookScopedPostingWrite(
            ledgerBookId,
            Guid.NewGuid(),
            bookContext: null,
            accountingPolicyId: "gaap-policy",
            accountingPolicyVersion: "v1");
        var store = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions());

        var act = () => store.AppendAsync(write);

        await act.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("*require authoritative book context*");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task AppendAsync_ClientContextConflictsWithRetainedBook_RejectsEveryConflict()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var ledgerBookId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var ownerNodeId = Guid.NewGuid();
        var recordedAt = DateTimeOffset.Parse("2026-01-02T12:00:00Z");
        var book = new LedgerBookRecord(
            ledgerBookId,
            "fund-alpha",
            ownerNodeId,
            FundStructureNodeKindDto.Fund,
            "Fund Alpha GAAP",
            "USD",
            recordedAt,
            recordedAt,
            AccountingBasis: AccountingBasisKindDto.Gaap,
            AccountingPolicyId: "gaap-policy",
            AccountingPolicyVersion: "v1");
        await database.JournalStore.SaveLedgerBookAsync(book);
        await database.JournalStore.SavePeriodAsync(
            new LedgerAccountingPeriod(
                periodId,
                ledgerBookId,
                2026,
                1,
                "2026-01",
                new DateOnly(2026, 1, 1),
                new DateOnly(2026, 1, 31),
                "Open",
                recordedAt,
                ClosedAt: null,
                Version: 0),
            expectedVersion: 0);

        var retainedContext = new AccountingBookContextDto(
            ledgerBookId,
            book.FundProfileId,
            book.FundStructureNodeId,
            book.FundStructureNodeKind,
            book.DisplayName,
            book.BaseCurrency,
            book.AccountingBasis,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion,
            periodId);
        var conflicts = new (string Name, AccountingBookContextDto Context, string PolicyId, string PolicyVersion)[]
        {
            ("policy id", retainedContext with { AccountingPolicyId = "client-policy" }, "client-policy", book.AccountingPolicyVersion),
            ("policy version", retainedContext with { AccountingPolicyVersion = "v2" }, book.AccountingPolicyId, "v2"),
            ("fund owner", retainedContext with { FundProfileId = "fund-beta" }, book.AccountingPolicyId, book.AccountingPolicyVersion),
            ("owner node", retainedContext with { FundStructureNodeId = Guid.NewGuid() }, book.AccountingPolicyId, book.AccountingPolicyVersion),
            ("owner kind", retainedContext with { FundStructureNodeKind = FundStructureNodeKindDto.Entity }, book.AccountingPolicyId, book.AccountingPolicyVersion),
            ("base currency", retainedContext with { BaseCurrency = "EUR" }, book.AccountingPolicyId, book.AccountingPolicyVersion)
        };

        foreach (var conflict in conflicts)
        {
            var write = BuildBookScopedPostingWrite(
                ledgerBookId,
                periodId,
                conflict.Context,
                conflict.PolicyId,
                conflict.PolicyVersion);
            var act = () => database.JournalStore.AppendAsync(write);

            await act.Should().ThrowAsync<LedgerValidationException>(conflict.Name)
                .WithMessage("*retained ledger book*");
        }

        var validWrite = BuildBookScopedPostingWrite(
            ledgerBookId,
            periodId,
            retainedContext,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion);

        var foreignFunctionalEntry = new JournalEntry(
            validWrite.Entry.JournalEntryId,
            validWrite.Entry.Timestamp,
            validWrite.Entry.Description,
            validWrite.Entry.Lines.Select(line => new LedgerEntry(
                line.EntryId, line.JournalEntryId, line.Timestamp, line.Account, line.Debit, line.Credit,
                line.Description, line.Dimensions,
                new LedgerEntryCurrency("EUR", "EUR", line.Debit, line.Credit, 1m))).ToArray(),
            validWrite.Entry.Metadata);
        var foreignFunctionalWrite = validWrite with { Entry = foreignFunctionalEntry };
        var appendForeignCurrency = () => database.JournalStore.AppendAsync(foreignFunctionalWrite);
        await appendForeignCurrency.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("*line functional currency 'EUR'*retained ledger book*currency 'USD'*");

        await database.JournalStore.AppendAsync(validWrite);

        var retained = await database.JournalStore.QueryAsync(
            new LedgerJournalEntryQuery(PeriodId: periodId));
        retained.Should().ContainSingle(record =>
            record.Entry.JournalEntryId == validWrite.Entry.JournalEntryId);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetainedJournal_V30RejectsUpdateAndDeleteAtTheDatabase()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        await database.SavePeriodAsync(periodId, "Open");
        var write = BuildBalancedJournalWrite(periodId, DateTimeOffset.Parse("2026-05-15T18:00:00Z"));
        await database.JournalStore.AppendAsync(write);
        var journalEntryId = write.Entry.JournalEntryId;

        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        var mutations = new[]
        {
            $"update {database.Options.SchemaName}.journal_entries set description = 'tampered' where journal_entry_id = @id;",
            $"delete from {database.Options.SchemaName}.journal_entries where journal_entry_id = @id;",
            $"update {database.Options.SchemaName}.journal_legs set debit = debit + 1 where journal_entry_id = @id;",
            $"delete from {database.Options.SchemaName}.journal_legs where journal_entry_id = @id;",
        };

        foreach (var sql in mutations)
        {
            var act = async () =>
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("id", journalEntryId);
                await command.ExecuteNonQueryAsync();
            };
            (await act.Should().ThrowAsync<PostgresException>(
                    "V_ledger_030 makes the retained journal append-only at the database"))
                .Which.SqlState.Should().Be("55000");
        }

        var retained = await database.JournalStore.GetByPeriodAsync(periodId);
        retained.Should().ContainSingle(record => record.Entry.JournalEntryId == journalEntryId);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetainedJournal_V31SealsNormalAppendAndRejectsLaterBalancedLegPair()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        await database.SavePeriodAsync(periodId, "Open");
        var write = BuildBalancedJournalWrite(periodId, DateTimeOffset.Parse("2026-05-15T18:00:00Z"));

        await database.JournalStore.AppendAsync(write);

        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using (var seal = connection.CreateCommand())
        {
            seal.CommandText =
                $"select leg_count from {database.Options.SchemaName}.journal_entry_integrity_seals where journal_entry_id = @id;";
            seal.Parameters.AddWithValue("id", write.Entry.JournalEntryId);
            (await seal.ExecuteScalarAsync()).Should().Be(2, "a normal parent-then-legs append is sealed at commit");
        }

        await using (var openMarker = connection.CreateCommand())
        {
            openMarker.CommandText =
                $"select count(*) from {database.Options.SchemaName}.journal_entry_open_postings where journal_entry_id = @id;";
            openMarker.Parameters.AddWithValue("id", write.Entry.JournalEntryId);
            (await openMarker.ExecuteScalarAsync()).Should().Be(0L,
                "the same-transaction append marker must be removed when the aggregate is sealed");
        }

        var appendExtraBalancedPair = async () =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"""
                insert into {database.Options.SchemaName}.journal_legs (
                    entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at,
                    account_name, account_type, debit, credit, description)
                values
                    (@debit_id, @journal_entry_id, 3, @aggregate_id, @period_id, now(),
                        'Cash', 'Asset', 50, 0, 'late balanced debit'),
                    (@credit_id, @journal_entry_id, 4, @aggregate_id, @period_id, now(),
                        'Revenue', 'Revenue', 0, 50, 'late balanced credit');
                """;
            command.Parameters.AddWithValue("debit_id", Guid.NewGuid());
            command.Parameters.AddWithValue("credit_id", Guid.NewGuid());
            command.Parameters.AddWithValue("journal_entry_id", write.Entry.JournalEntryId);
            command.Parameters.AddWithValue("aggregate_id", write.AggregateId);
            command.Parameters.AddWithValue("period_id", periodId);
            await command.ExecuteNonQueryAsync();
        };

        (await appendExtraBalancedPair.Should().ThrowAsync<PostgresException>(
                "a balanced pair still changes the already-posted aggregate"))
            .Which.SqlState.Should().Be("55000");

        var retained = await database.JournalStore.GetByPeriodAsync(periodId);
        retained.Should().ContainSingle().Which.Entry.Lines.Should().HaveCount(2);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetainedJournal_V31RepeatableReadConcurrentLegInsertFailsClosedAfterPostingSeal()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        await database.SavePeriodAsync(periodId, "Open");
        var write = BuildBalancedJournalWrite(periodId, DateTimeOffset.Parse("2026-05-15T18:00:00Z"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using var postingConnection = new NpgsqlConnection(database.Options.ConnectionString);
        await postingConnection.OpenAsync(timeout.Token);
        await using var postingTransaction = await postingConnection.BeginTransactionAsync(timeout.Token);
        await database.JournalStore.AppendAsync(
            postingConnection,
            postingTransaction,
            write,
            timeout.Token);

        var contenderApplicationName = $"ledger-seal-{Guid.NewGuid():N}";
        var contenderConnectionString = new NpgsqlConnectionStringBuilder(database.Options.ConnectionString)
        {
            ApplicationName = contenderApplicationName
        }.ConnectionString;
        await using var contenderConnection = new NpgsqlConnection(contenderConnectionString);
        await contenderConnection.OpenAsync(timeout.Token);
        await using var contenderTransaction = await contenderConnection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            timeout.Token);
        await using (var establishSnapshot = contenderConnection.CreateCommand())
        {
            establishSnapshot.Transaction = contenderTransaction;
            establishSnapshot.CommandText =
                $"select count(*) from {database.Options.SchemaName}.journal_entries;";
            await establishSnapshot.ExecuteScalarAsync(timeout.Token);
        }

        await using var contenderCommand = contenderConnection.CreateCommand();
        contenderCommand.Transaction = contenderTransaction;
        contenderCommand.CommandText =
            $"""
            insert into {database.Options.SchemaName}.journal_legs (
                entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at,
                account_name, account_type, debit, credit, description)
            values
                (@debit_id, @journal_entry_id, 3, @aggregate_id, @period_id, now(),
                    'Cash', 'Asset', 50, 0, 'concurrent balanced debit'),
                (@credit_id, @journal_entry_id, 4, @aggregate_id, @period_id, now(),
                    'Revenue', 'Revenue', 0, 50, 'concurrent balanced credit');
            """;
        contenderCommand.Parameters.AddWithValue("debit_id", Guid.NewGuid());
        contenderCommand.Parameters.AddWithValue("credit_id", Guid.NewGuid());
        contenderCommand.Parameters.AddWithValue("journal_entry_id", write.Entry.JournalEntryId);
        contenderCommand.Parameters.AddWithValue("aggregate_id", write.AggregateId);
        contenderCommand.Parameters.AddWithValue("period_id", periodId);

        var racingInsert = contenderCommand.ExecuteNonQueryAsync(timeout.Token);
        await WaitForAdvisoryLockWaitAsync(
            database.Options.ConnectionString,
            contenderApplicationName,
            timeout.Token);

        await postingTransaction.CommitAsync(timeout.Token);

        var awaitRacingInsert = async () => await racingInsert;
        (await awaitRacingInsert.Should().ThrowAsync<PostgresException>(
                "the contender must re-check the seal after the original posting releases its entry lock"))
            .Which.SqlState.Should().Be("55000");

        var retained = await database.JournalStore.GetByPeriodAsync(periodId, timeout.Token);
        retained.Should().ContainSingle().Which.Entry.Lines.Should().HaveCount(2,
            "a balanced child pair racing the initial commit must not extend the sealed aggregate");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetainedJournal_V31ZeroLegRawEntry_IsRejectedWhenTheTransactionCommits()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        await database.SavePeriodAsync(periodId, "Open");
        var journalEntryId = Guid.NewGuid();

        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText =
                    $"""
                    insert into {database.Options.SchemaName}.journal_entries (
                        journal_entry_id, aggregate_id, period_id, occurred_at, description)
                    values (@journal_entry_id, @aggregate_id, @period_id, now(), 'zero-leg bypass attempt');
                    """;
                command.Parameters.AddWithValue("journal_entry_id", journalEntryId);
                command.Parameters.AddWithValue("aggregate_id", Guid.NewGuid());
                command.Parameters.AddWithValue("period_id", periodId);
                await command.ExecuteNonQueryAsync();
            }

            var commit = () => transaction.CommitAsync();

            (await commit.Should().ThrowAsync<PostgresException>(
                    "the parent-row constraint trigger must fire even when no leg insert occurred"))
                .Which.SqlState.Should().Be("23514");
        }

        await using var count = connection.CreateCommand();
        count.CommandText =
            $"select count(*) from {database.Options.SchemaName}.journal_entries where journal_entry_id = @id;";
        count.Parameters.AddWithValue("id", journalEntryId);
        (await count.ExecuteScalarAsync()).Should().Be(0L);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task JournalBalance_IsCheckedOncePerJournal_ButStillWhenForcedEarly()
    {
        // DL-38: every leg added up the whole journal again. The seal check now stands in for the
        // legs' checks only after this transaction wrote the seal.
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        await database.SavePeriodAsync(periodId, "Open");
        var schema = database.Options.SchemaName;
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();

        async Task<Guid> InsertAsync(NpgsqlTransaction transaction, decimal credit)
        {
            var journalEntryId = Guid.NewGuid();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                insert into {schema}.journal_entries (journal_entry_id, aggregate_id, period_id, occurred_at, description)
                values (@id, @id, @period, now(), 'balance check');
                savepoint legs;
                insert into {schema}.journal_legs (entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at,
                    account_name, account_type, debit, credit, description)
                values (gen_random_uuid(), @id, 1, @id, @period, now(), 'Cash', 'Asset', 100, 0, 'debit'),
                       (gen_random_uuid(), @id, 2, @id, @period, now(), 'Income', 'Revenue', 0, @credit, 'credit');
                release savepoint legs;
                """;
            command.Parameters.AddWithValue("id", journalEntryId);
            command.Parameters.AddWithValue("period", periodId);
            command.Parameters.AddWithValue("credit", credit);
            await command.ExecuteNonQueryAsync();
            return journalEntryId;
        }

        async Task RunAsync(NpgsqlTransaction transaction, string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertAsync(transaction, 99m);
            var forced = () => RunAsync(transaction, $"set constraints {schema}.ctrg_journal_legs_entry_balanced immediate");
            (await forced.Should().ThrowAsync<PostgresException>("no seal exists yet, so the legs' own check must add up"))
                .Which.SqlState.Should().Be("23514");
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertAsync(transaction, 99m);
            var commit = () => transaction.CommitAsync();
            (await commit.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23514");
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var balanced = await InsertAsync(transaction, 100m);
            await RunAsync(transaction, "set constraints all immediate");
            var afterSeal = () => RunAsync(transaction, $"""
                insert into {schema}.journal_legs (entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at,
                    account_name, account_type, debit, credit, description)
                values (gen_random_uuid(), '{balanced}', 3, '{balanced}', '{periodId}', now(), 'Cash', 'Asset', 5, 0, 'late');
                """);
            (await afterSeal.Should().ThrowAsync<PostgresException>("a sealed journal takes no more legs"))
                .Which.SqlState.Should().Be("55000");
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertAsync(transaction, 100m);
            await transaction.CommitAsync();
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RetainedJournal_UnbalancedRawInsert_IsRejectedWhenTheTransactionCommits()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        await database.SavePeriodAsync(periodId, "Open");
        var journalEntryId = Guid.NewGuid();

        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                $"""
                insert into {database.Options.SchemaName}.journal_entries (
                    journal_entry_id, aggregate_id, period_id, occurred_at, description)
                values (@journal_entry_id, @aggregate_id, @period_id, now(), 'unbalanced bypass attempt');
                insert into {database.Options.SchemaName}.journal_legs (
                    entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at,
                    account_name, account_type, debit, credit, description)
                values (@entry_id, @journal_entry_id, 1, @aggregate_id, @period_id, now(),
                    'Cash', 'Asset', 100, 0, 'debit with no balancing credit');
                """;
            command.Parameters.AddWithValue("journal_entry_id", journalEntryId);
            command.Parameters.AddWithValue("aggregate_id", Guid.NewGuid());
            command.Parameters.AddWithValue("period_id", periodId);
            command.Parameters.AddWithValue("entry_id", Guid.NewGuid());
            await command.ExecuteNonQueryAsync();
        }

        var act = () => transaction.CommitAsync();

        (await act.Should().ThrowAsync<PostgresException>(
                "per-entry debits = credits is enforced by the deferred constraint trigger at commit"))
            .Which.SqlState.Should().Be("23514");
        (await database.JournalStore.GetByPeriodAsync(periodId)).Should().BeEmpty();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task AppendAsync_SameCommandAcrossAggregates_V25GlobalIdentityRejectsSecondPosting()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var periodId = Guid.NewGuid();
        await database.SavePeriodAsync(periodId, "Open");
        var commandId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.Parse("2026-05-15T18:00:00Z");
        var first = BuildBalancedJournalWrite(periodId, occurredAt) with
        {
            AggregateId = Guid.NewGuid(),
            CommandId = commandId
        };
        var second = BuildBalancedJournalWrite(periodId, occurredAt.AddMinutes(1)) with
        {
            AggregateId = Guid.NewGuid(),
            CommandId = commandId
        };
        await database.JournalStore.AppendAsync(first);

        var act = () => database.JournalStore.AppendAsync(second);

        await act.Should().ThrowAsync<LedgerValidationException>().WithMessage("*identity collision*");
        // The append boundary now rejects mismatched receipts before insertion. Keep proving
        // the database's global uniqueness guard as well as the unchanged retained posting.
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using var index = connection.CreateCommand();
        index.CommandText = "select indexdef from pg_indexes where schemaname=@schema and indexname='ux_journal_entries_command'";
        index.Parameters.AddWithValue("schema", database.Options.SchemaName);
        var definition = (string?)await index.ExecuteScalarAsync();
        definition.Should().NotBeNull();
        definition.Should().Contain("CREATE UNIQUE INDEX").And.Contain("(command_id)");
        var retained = await database.JournalStore.GetByPeriodAsync(periodId);
        retained.Should().ContainSingle(record =>
            record.Entry.JournalEntryId == first.Entry.JournalEntryId &&
            record.AggregateId == first.AggregateId);
    }

    [Fact]
    public void LineDimensionContainmentJson_UsesSparseCanonicalDimensionPayload()
    {
        var instrumentId = Guid.Parse("2a9e5505-f6c6-4ce4-aac5-a80ab95968f2");
        var positionId = Guid.Parse("51e16a9e-56f3-4765-81b6-403c38a29d70");
        var json = PostgresLedgerJournalStore.BuildLineDimensionContainmentJson(new LedgerLineDimensionSet(
            FundId: " fund-alpha ",
            EntityId: "entity-master",
            InstrumentId: instrumentId,
            CostCenterId: "fund-accounting",
            CounterpartyId: "administrator",
            ExternalGlDimensions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Department"] = "FundAccounting",
                [" "] = "ignored",
                ["Region"] = " US "
            })
        {
            PositionId = positionId
        });

        json.Should().NotBeNull();
        using var document = JsonDocument.Parse(json!);
        var root = document.RootElement;
        root.GetProperty("fundId").GetString().Should().Be("fund-alpha");
        root.GetProperty("entityId").GetString().Should().Be("entity-master");
        root.GetProperty("instrumentId").GetGuid().Should().Be(instrumentId);
        root.GetProperty("positionId").GetGuid().Should().Be(positionId);
        root.GetProperty("costCenterId").GetString().Should().Be("fund-accounting");
        root.GetProperty("counterpartyId").GetString().Should().Be("administrator");
        root.TryGetProperty("investorId", out _).Should().BeFalse();
        root.GetProperty("externalGlDimensions").GetProperty("Department").GetString().Should().Be("FundAccounting");
        root.GetProperty("externalGlDimensions").GetProperty("Region").GetString().Should().Be("US");
        root.GetProperty("externalGlDimensions").TryGetProperty(" ", out _).Should().BeFalse();
    }

    [Fact]
    public void LineDimensions_AreCanonicalizedBeforeDurableStorageAndQueryFilters()
    {
        var instrumentId = Guid.Parse("2a9e5505-f6c6-4ce4-aac5-a80ab95968f2");
        var positionId = Guid.Parse("51e16a9e-56f3-4765-81b6-403c38a29d70");
        var dimensions = new LedgerLineDimensionSet(
            FundId: " fund-alpha ",
            EntityId: " entity-master ",
            SleeveId: " sleeve-core ",
            StrategyId: " strategy-income ",
            InvestorId: " investor-lp-1 ",
            CapitalAccountId: " capital-account-lp-1 ",
            InstrumentId: instrumentId,
            TaxLotId: " tax-lot-2026-001 ",
            CostCenterId: " fund-accounting ",
            CounterpartyId: " counterparty-admin ",
            ExternalGlDimensions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [" Department "] = " FundAccounting ",
                ["department"] = "ignored-duplicate",
                [" "] = "ignored",
                ["Region"] = " US "
            },
            OrganizationId: " org-meridian ",
            PortfolioId: " portfolio-alpha ",
            BookId: " book-gaap ",
            AccountId: " account-cash ",
            CustomerId: " customer-investor-services ",
            VendorId: " vendor-administrator ",
            ProjectId: " project-close ")
        {
            PositionId = positionId
        };

        var canonical = PostgresLedgerJournalStore.CanonicalizeLineDimensions(dimensions);
        var json = PostgresLedgerJournalStore.BuildLineDimensionContainmentJson(dimensions);

        canonical.Should().NotBeNull();
        canonical!.FundId.Should().Be("fund-alpha");
        canonical.EntityId.Should().Be("entity-master");
        canonical.SleeveId.Should().Be("sleeve-core");
        canonical.StrategyId.Should().Be("strategy-income");
        canonical.InvestorId.Should().Be("investor-lp-1");
        canonical.CapitalAccountId.Should().Be("capital-account-lp-1");
        canonical.InstrumentId.Should().Be(instrumentId);
        canonical.PositionId.Should().Be(positionId);
        canonical.TaxLotId.Should().Be("tax-lot-2026-001");
        canonical.CostCenterId.Should().Be("fund-accounting");
        canonical.CounterpartyId.Should().Be("counterparty-admin");
        canonical.OrganizationId.Should().Be("org-meridian");
        canonical.PortfolioId.Should().Be("portfolio-alpha");
        canonical.BookId.Should().Be("book-gaap");
        canonical.AccountId.Should().Be("account-cash");
        canonical.CustomerId.Should().Be("customer-investor-services");
        canonical.VendorId.Should().Be("vendor-administrator");
        canonical.ProjectId.Should().Be("project-close");
        canonical.ExternalGlDimensions.Should().ContainKey("Department");
        canonical.ExternalGlDimensions["Department"].Should().Be("FundAccounting");
        canonical.ExternalGlDimensions["Region"].Should().Be("US");
        canonical.ExternalGlDimensions.Should().NotContainKey(" ");

        json.Should().NotBeNull();
        using var document = JsonDocument.Parse(json!);
        var root = document.RootElement;
        root.GetProperty("fundId").GetString().Should().Be("fund-alpha");
        root.GetProperty("entityId").GetString().Should().Be("entity-master");
        root.GetProperty("sleeveId").GetString().Should().Be("sleeve-core");
        root.GetProperty("strategyId").GetString().Should().Be("strategy-income");
        root.GetProperty("investorId").GetString().Should().Be("investor-lp-1");
        root.GetProperty("capitalAccountId").GetString().Should().Be("capital-account-lp-1");
        root.GetProperty("instrumentId").GetGuid().Should().Be(instrumentId);
        root.GetProperty("positionId").GetGuid().Should().Be(positionId);
        root.GetProperty("taxLotId").GetString().Should().Be("tax-lot-2026-001");
        root.GetProperty("costCenterId").GetString().Should().Be("fund-accounting");
        root.GetProperty("counterpartyId").GetString().Should().Be("counterparty-admin");
        root.GetProperty("organizationId").GetString().Should().Be("org-meridian");
        root.GetProperty("portfolioId").GetString().Should().Be("portfolio-alpha");
        root.GetProperty("bookId").GetString().Should().Be("book-gaap");
        root.GetProperty("accountId").GetString().Should().Be("account-cash");
        root.GetProperty("customerId").GetString().Should().Be("customer-investor-services");
        root.GetProperty("vendorId").GetString().Should().Be("vendor-administrator");
        root.GetProperty("projectId").GetString().Should().Be("project-close");
        root.GetProperty("externalGlDimensions").GetProperty("Department").GetString().Should().Be("FundAccounting");
        root.GetProperty("externalGlDimensions").GetProperty("Region").GetString().Should().Be("US");
    }

    [Fact]
    public void LineDimensions_BlankScopeCanonicalizesToNull()
    {
        var canonical = PostgresLedgerJournalStore.CanonicalizeLineDimensions(new LedgerLineDimensionSet(
            FundId: " ",
            ExternalGlDimensions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Department"] = " "
            }));

        canonical.Should().BeNull();
        PostgresLedgerJournalStore.BuildLineDimensionContainmentJson(new LedgerLineDimensionSet(FundId: " "))
            .Should()
            .BeNull();
    }

    [Fact]
    public void JournalEntryQueryFilterSql_HeaderOnlyAvoidsLegScanAndDistinct()
    {
        var sql = PostgresLedgerJournalStore.BuildJournalEntryQueryFilterSql(
            "ledger.journal_entries", "ledger.journal_legs", "ledger.accounting_periods",
            new LedgerJournalEntryQuery(PeriodId: Guid.NewGuid()));

        sql.Should().Contain("select je_filter.*");
        sql.Should().Contain("from ledger.journal_entries je_filter");
        sql.Should().Contain("join ledger.accounting_periods p_filter on p_filter.period_id = je_filter.period_id");
        sql.Should().NotContain("journal_legs");
        sql.Should().NotContain("distinct");
    }

    [Fact]
    public void JournalEntryQueryFilterSql_LineConstraintsShareOneCandidateLeg()
    {
        var query = new LedgerJournalEntryQuery(AccountName: "Cash") { FinancialAccountIds = ["bank"] };
        var sql = PostgresLedgerJournalStore.BuildJournalEntryQueryFilterSql(
            "ledger.journal_entries", "ledger.journal_legs", "ledger.accounting_periods",
            query, hasLineDimensions: true);

        sql.Should().Contain("exists (select 1 from ledger.journal_legs jl_filter " +
            "where jl_filter.journal_entry_id = je_filter.journal_entry_id " +
            "and jl_filter.account_name = @account_name " +
            "and jl_filter.financial_account_id = any(@financial_account_ids) " +
            "and jl_filter.dimensions @> cast(@line_dimensions as jsonb))");
        sql.Should().NotContain("where jl.");
        sql.Should().NotContain("where p.");

        var legacy = PostgresLedgerJournalStore.BuildJournalEntryQueryFilterSql(
            "ledger.journal_entries", "ledger.journal_legs", "ledger.accounting_periods",
            query, hasLineDimensions: true, legacy: true);
        legacy.Should().Contain("where je.journal_entry_id in");
        legacy.Should().Contain("select distinct je_filter.journal_entry_id");
        legacy.Should().Contain("join ledger.journal_legs jl_filter on jl_filter.journal_entry_id = je_filter.journal_entry_id");
        legacy.Should().Contain("jl_filter.dimensions @>");
    }

    [Fact]
    public void JournalEntryQueryFilterSql_SourceEvent_UsesIndexedJournalEntryColumn()
    {
        var sourceEventId = Guid.NewGuid();

        var sql = PostgresLedgerJournalStore.BuildJournalEntryQueryFilterSql(
            "ledger.journal_entries",
            "ledger.journal_legs",
            "ledger.accounting_periods",
            new LedgerJournalEntryQuery(SourceEventId: sourceEventId));

        sql.Should().Contain("je_filter.source_event_id = @source_event_id");
        sql.Should().NotContain("jl_filter.source_event_id");
    }

    [Fact]
    public void JournalEntryQueryFilterSql_EffectiveWindow_UsesMetadataDateWithPostingDateFallback()
    {
        var sql = PostgresLedgerJournalStore.BuildJournalEntryQueryFilterSql(
            "ledger.journal_entries",
            "ledger.journal_legs",
            "ledger.accounting_periods",
            new LedgerJournalEntryQuery(
                EffectiveFrom: new DateOnly(2026, 5, 1),
                EffectiveTo: new DateOnly(2026, 5, 31)));

        sql.Should().Contain("je_filter.metadata ->> 'effectiveDate'");
        sql.Should().Contain("je_filter.occurred_at at time zone 'UTC'");
        sql.Should().Contain(">= @effective_from");
        sql.Should().Contain("<= @effective_to");
    }

    [Fact]
    public void PostingGuard_OpenPeriod_AllowsOriginatingAndAdjustmentEntries()
    {
        var period = BuildAccountingPeriod("Open");
        var originating = BuildBalancedJournalWrite(period.PeriodId);
        var adjustment = originating with { PostingKind = LedgerPostingKindDto.Adjustment };

        var originatingAct = () => LedgerPeriodPostingGuard.Validate(originating, period);
        var adjustmentAct = () => LedgerPeriodPostingGuard.Validate(adjustment, period);

        originatingAct.Should().NotThrow();
        adjustmentAct.Should().NotThrow();
    }

    [Theory]
    [InlineData("controller-1", false)]
    [InlineData(" Controller-1 ", false)]
    [InlineData("preparer-2", true)]
    [InlineData(null, true)]
    public void PostingGuard_ApprovedAdjustment_RequiresAnApproverOtherThanItsPreparer(string? preparedBy, bool allowed)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.Adjustment,
            AdjustmentApproval = new LedgerAdjustmentApprovalMetadataDto(
                "approval-1", LedgerAdjustmentApprovalStatusDto.Approved, "controller-1",
                DateTimeOffset.UtcNow, "error-correction", GovernanceCaseId: "case-1"),
            PostingCommand = new AccountingPostingCommandDto(
                Guid.NewGuid(), Guid.NewGuid(), period.PeriodId, new DateOnly(2026, 5, 15), DateTimeOffset.UtcNow,
                "adjustment-1", AccountingPostingIntentDto.Adjustment,
                ApprovalState: AccountingPostingApprovalStateDto.Approved, ApprovalId: "approval-1")
            {
                PreparedBy = preparedBy
            }
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        if (allowed)
            act.Should().NotThrow("a writer that names no preparer, or a different one, is unaffected");
        else
            act.Should().Throw<LedgerValidationException>().WithMessage("*approved by its own preparer*independent approver*");
    }

    [Fact]
    public void PostingGuard_OpenPeriod_RejectsClosingEntryUntilPeriodIsSoftClosed()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.ClosingEntry
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*ClosingEntry postings*soft-closed*");
    }

    [Fact]
    public void PostingGuard_SoftClosedPeriod_RejectsOriginatingEntry()
    {
        var period = BuildAccountingPeriod("SoftClosed");
        var write = BuildBalancedJournalWrite(period.PeriodId);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*soft-closed*Adjustment*");
    }

    [Fact]
    public void PostingGuard_SoftClosedPeriod_AllowsAdjustmentEntry()
    {
        var period = BuildAccountingPeriod("SoftClosed");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.Adjustment,
            AdjustmentApproval = BuildApprovedAdjustmentApproval()
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().NotThrow();
    }

    [Fact]
    public void PostingGuard_SoftClosedAdjustment_RequiresApprovalMetadata()
    {
        var period = BuildAccountingPeriod("SoftClosed");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.Adjustment
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*require approved governance metadata*");
    }

    [Fact]
    public void PostingGuard_AdjustmentApprovalMetadata_RequiresApprovedStatus()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.Adjustment,
            AdjustmentApproval = BuildApprovedAdjustmentApproval() with
            {
                Status = LedgerAdjustmentApprovalStatusDto.Pending
            }
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*must be Approved*");
    }

    [Fact]
    public void PostingGuard_OriginatingEntry_RejectsAdjustmentApprovalMetadata()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            AdjustmentApproval = BuildApprovedAdjustmentApproval()
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*approval metadata*not an Adjustment*");
    }

    [Fact]
    public void PostingGuard_HardClosedPeriod_RejectsAdjustmentEntry()
    {
        var period = BuildAccountingPeriod("HardClosed");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.Adjustment
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*hard-closed*no postings*");
    }

    [Fact]
    public void PostingGuard_SoftClosedPeriod_AllowsClosingEntry()
    {
        var period = BuildAccountingPeriod("SoftClosed");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.ClosingEntry
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().NotThrow("closing entries finalize the period being closed");
    }

    [Fact]
    public void PostingGuard_HardClosedPeriod_RejectsClosingEntrySoHardCloseIsFinalMutationBoundary()
    {
        var period = BuildAccountingPeriod("HardClosed");
        var write = BuildBalancedJournalWrite(period.PeriodId) with
        {
            PostingKind = LedgerPostingKindDto.ClosingEntry
        };

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*hard-closed*no postings*");
    }

    [Fact]
    public void PostingGuard_UnknownStatus_RejectsEntry()
    {
        var period = BuildAccountingPeriod("Archived");
        var write = BuildBalancedJournalWrite(period.PeriodId);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*unsupported status 'Archived'*");
    }

    [Fact]
    public void PostingGuard_TimestampOutsidePeriod_RejectsEntry()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildBalancedJournalWrite(
            period.PeriodId,
            DateTimeOffset.Parse("2026-02-01T00:00:00Z"));

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*outside accounting period*2026-P01*");
    }

    [Fact]
    public void PostingGuard_TreasuryLedgerMetadata_AllowsCompleteContextWithinPeriod()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildTreasuryJournalWrite(period.PeriodId);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().NotThrow();
    }

    [Fact]
    public void PostingGuard_EffectiveDateOnlyMetadata_AllowsGeneralLedgerEntry()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildBalancedJournalWrite(period.PeriodId);
        var entry = new JournalEntry(
            write.Entry.JournalEntryId,
            write.Entry.Timestamp,
            write.Entry.Description,
            write.Entry.Lines,
            new JournalEntryMetadata(EffectiveDate: new DateOnly(2026, 1, 31)));

        var act = () => LedgerPeriodPostingGuard.Validate(write with { Entry = entry }, period);

        act.Should().NotThrow();
    }

    [Fact]
    public void PostingGuard_TreasuryLedgerMetadata_RejectsMissingIdempotencyKey()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildTreasuryJournalWrite(period.PeriodId, idempotencyKey: null);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*idempotency key*");
    }

    [Fact]
    public void PostingGuard_TreasuryLedgerMetadata_RejectsEffectiveDateOutsidePeriod()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildTreasuryJournalWrite(period.PeriodId, effectiveDate: new DateOnly(2026, 2, 1));

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*effective date*outside accounting period*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_AllowsApprovedMappedSecurityMasterLineage()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(period.PeriodId);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(MultiAssetInstrumentGuardCases))]
    public void PostingGuard_MultiAssetInstrumentEntry_AllowsApprovedMappedSecurityMasterLineage(InstrumentLedgerGuardCase asset)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(period.PeriodId, asset);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().NotThrow();
    }

    [Theory]
    [MemberData(nameof(MultiAssetInstrumentGuardCases))]
    public void PostingGuard_MultiAssetInstrumentEntry_RequiresSecurityMasterProvenance(InstrumentLedgerGuardCase asset)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            asset,
            includeSecurityMasterProvenance: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage($"*without Security Master provenance for security '{asset.SecurityId}'*");
    }

    [Theory]
    [MemberData(nameof(MultiAssetInstrumentGuardCases))]
    public void PostingGuard_MultiAssetInstrumentEntry_RejectsMismatchedSecurityMasterIdentity(InstrumentLedgerGuardCase asset)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            asset,
            provenanceSecurityId: Guid.Parse("FD064111-2940-4FF8-B4E7-48C053F97F40"));

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage($"*without Security Master provenance for security '{asset.SecurityId}'*");
    }

    [Theory]
    [MemberData(nameof(MultiAssetInstrumentGuardCases))]
    public void PostingGuard_MultiAssetInstrumentEntry_RequiresApprovedSecurityMasterEvidence(InstrumentLedgerGuardCase asset)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            asset,
            includeApprovalEvidence: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without approved Security Master evidence*");
    }

    [Theory]
    [MemberData(nameof(MultiAssetInstrumentGuardCases))]
    public void PostingGuard_MultiAssetInstrumentEntry_RequiresActiveSecurityMasterStatus(InstrumentLedgerGuardCase asset)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            asset,
            includeActiveSecurityMasterStatus: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without active Security Master status evidence*");
    }

    [Theory]
    [MemberData(nameof(MultiAssetInstrumentGuardCases))]
    public void PostingGuard_MultiAssetInstrumentEntry_RequiresLedgerMappingEvidence(InstrumentLedgerGuardCase asset)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            asset,
            includeLedgerMapping: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without a Security Master ledger mapping reference*");
    }

    [Theory]
    [MemberData(nameof(MultiAssetInstrumentGuardCases))]
    public void PostingGuard_MultiAssetInstrumentEntry_RejectsLedgerMappingForDifferentInstrument(InstrumentLedgerGuardCase asset)
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            asset,
            ledgerMappingReference: "ledger-map:unrelated-security-gaap");

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage($"*{asset.Symbol}*without a Security Master ledger mapping tied to the resolved symbol or security id*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RequiresSecurityMasterProvenance()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            includeSecurityMasterProvenance: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without Security Master provenance*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RequiresSecurityMasterApprovalEvidence()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            includeApprovalEvidence: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without approved Security Master evidence*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RequiresActiveSecurityMasterStatus()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            includeActiveSecurityMasterStatus: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without active Security Master status evidence*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RejectsActiveStatusFromProvenanceOnly()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            includeActiveSecurityMasterStatus: false,
            includeProvenanceActiveSecurityStatus: true);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without active Security Master status evidence*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RequiresSecurityMasterLedgerMapping()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            includeLedgerMapping: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without a Security Master ledger mapping reference*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RequiresLedgerMappingForResolvedInstrument()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            ledgerMappingReference: "ledger-map:generic-securities");

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without a Security Master ledger mapping tied to the resolved symbol or security id*");
    }

    [Fact]
    public void PostingGuard_MetadataSymbol_RequiresLedgerMappingForResolvedInstrument()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            ledgerMappingReference: "ledger-map:generic-securities",
            includeInstrumentLine: false);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*declares instrument symbol 'AAPL' without a Security Master ledger mapping tied to the resolved symbol or security id*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RequiresLineSymbolForSecurityMasterLineage()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            instrumentLineSymbol: null);

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*without an instrument symbol for Security Master lineage*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RejectsLineageThatOnlyMatchesBySymbolSubstring()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(period.PeriodId);
        var firstLine = write.Entry.Lines[0];
        var mutatedLines = write.Entry.Lines
            .Select(line => line.EntryId == firstLine.EntryId
                ? new LedgerEntry(
                    line.EntryId,
                    line.JournalEntryId,
                    line.Timestamp,
                    line.Account with { Symbol = "A" },
                    line.Debit,
                    line.Credit,
                    line.Description)
                : line)
            .ToArray();
        var mutatedEntry = new JournalEntry(
            write.Entry.JournalEntryId,
            write.Entry.Timestamp,
            write.Entry.Description,
            mutatedLines,
            write.Entry.Metadata with { Symbol = "A" });

        var act = () => LedgerPeriodPostingGuard.Validate(write with { Entry = mutatedEntry }, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*declares instrument symbol 'A' without matching Security Master lineage*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RejectsMultipleSymbolsWithSingleSecurityMasterId()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            extraInstrumentLineSymbol: "MSFT");

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*multiple instrument symbols with a single Security Master security id*");
    }

    [Fact]
    public void PostingGuard_InstrumentEntry_RejectsMetadataSymbolThatDiffersFromLineSymbol()
    {
        var period = BuildAccountingPeriod("Open");
        var write = BuildInstrumentJournalWrite(
            period.PeriodId,
            metadataSymbol: "MSFT");

        var act = () => LedgerPeriodPostingGuard.Validate(write, period);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*multiple instrument symbols with a single Security Master security id*");
    }

    [Fact]
    public void LedgerJournalMigration_DefinesJournalTablesAndLineageColumns()
    {
        var sql = ReadMigration("V_ledger_001__journal_entries.sql");

        sql.Should().Contain("create table if not exists __SCHEMA__.journal_entries");
        sql.Should().Contain("create table if not exists __SCHEMA__.journal_legs");
        sql.Should().Contain("unique (journal_entry_id)");
        sql.Should().Contain("aggregate_id uuid not null");
        sql.Should().Contain("period_id uuid not null");
        sql.Should().Contain("command_id uuid null");
        sql.Should().Contain("correlation_id uuid null");
    }

    [Fact]
    public void LedgerPeriodMigration_DefinesAccountingPeriodsAndCloseAudit()
    {
        var sql = ReadMigration("V_ledger_002__accounting_periods.sql");

        sql.Should().Contain("create table if not exists __SCHEMA__.accounting_periods");
        sql.Should().Contain("optimistic_version bigint not null default 1");
        sql.Should().Contain("create table if not exists __SCHEMA__.period_close_events");
        sql.Should().Contain("period_version bigint not null");
    }

    [Fact]
    public void LedgerBasisLineageMigration_DefinesJournalBasisColumnsAndIndexes()
    {
        var sql = ReadMigration("V_ledger_005__journal_basis_lineage.sql");

        sql.Should().Contain("add column if not exists accounting_basis text not null default 'Primary'");
        sql.Should().Contain("add column if not exists accounting_policy_id text not null default 'legacy-v1'");
        sql.Should().Contain("add column if not exists rule_id text null");
        sql.Should().Contain("add column if not exists source_event_id uuid null");
        sql.Should().Contain("ix_journal_entries_basis_period");
        sql.Should().Contain("ix_journal_entries_source_event");
        sql.Should().Contain("ix_journal_legs_basis_account");
    }

    [Fact]
    public void LedgerJournalIdempotencyMigration_DefinesDurableDuplicateGuards()
    {
        var sql = ReadMigration("V_ledger_013__journal_idempotency_guards.sql");

        sql.Should().Contain("ux_journal_entries_aggregate_command");
        sql.Should().Contain("on __SCHEMA__.journal_entries (aggregate_id, command_id)");
        sql.Should().Contain("where command_id is not null");
        sql.Should().Contain("ux_journal_entries_aggregate_source_event");
        sql.Should().Contain("on __SCHEMA__.journal_entries (aggregate_id, source_event_id)");
        sql.Should().Contain("where source_event_id is not null");
        sql.Should().Contain("ux_journal_entries_aggregate_idempotency_key");
        sql.Should().Contain("lower(metadata ->> 'idempotencyKey')");
        sql.Should().Contain("where nullif(btrim(metadata ->> 'idempotencyKey'), '') is not null");
    }

    [Fact]
    public void LedgerJournalLineDimensionMigration_DefinesDurableLineDimensions()
    {
        var sql = ReadMigration("V_ledger_014__journal_leg_dimensions.sql");

        sql.Should().Contain("alter table __SCHEMA__.journal_legs");
        sql.Should().Contain("add column if not exists dimensions jsonb null");
        sql.Should().Contain("ix_journal_legs_dimensions_gin");
        sql.Should().Contain("using gin (dimensions)");
    }

    [Fact]
    public void LedgerJournalCurrencyMigration_DefinesTransactionCurrencyColumns()
    {
        var sql = ReadMigration("V_ledger_026__journal_leg_currency.sql");

        sql.Should().Contain("alter table __SCHEMA__.journal_legs");
        sql.Should().Contain("add column if not exists transaction_currency text null");
        sql.Should().Contain("add column if not exists functional_currency text null");
        sql.Should().Contain("add column if not exists transaction_debit numeric(38, 10) null");
        sql.Should().Contain("add column if not exists transaction_credit numeric(38, 10) null");
        sql.Should().Contain("add column if not exists fx_rate_to_functional numeric(38, 10) null");
        sql.Should().Contain("ck_journal_legs_currency_detail");
    }

    [Fact]
    public void LedgerJournalImmutabilityMigration_DefinesTriggersBalanceGuardAndPlainForeignKey()
    {
        var sql = ReadMigration("V_ledger_030__journal_immutability.sql");

        sql.Should().Contain("trg_journal_entries_immutable");
        sql.Should().Contain("trg_journal_legs_immutable");
        sql.Should().Contain("trg_journal_entries_truncate_guard");
        sql.Should().Contain("trg_journal_legs_truncate_guard");
        sql.Should().Contain("ctrg_journal_legs_entry_balanced");
        sql.Should().Contain("deferrable initially deferred");
        sql.Should().Contain("meridian.ledger_currency_repair");
        sql.Should().Contain("add constraint fk_journal_legs_journal_entry");
        sql.Should().NotContain("on delete cascade");
    }

    [Fact]
    public void LedgerJournalAggregateSealMigration_DefinesCompleteEntryAndLaterInsertGuards()
    {
        var sql = ReadMigration("V_ledger_031__journal_aggregate_seal.sql");

        sql.Should().Contain("journal_entry_integrity_seals");
        sql.Should().Contain("journal_entry_open_postings");
        sql.Should().Contain("opening_xid = pg_current_xact_id()");
        sql.Should().Contain("lock table __SCHEMA__.journal_entries, __SCHEMA__.journal_legs");
        sql.Should().Contain("in share row exclusive mode");
        sql.Should().Contain("trg_journal_entries_integrity_lock");
        sql.Should().Contain("trg_journal_entries_mark_open");
        sql.Should().Contain("pg_advisory_xact_lock");
        sql.Should().Contain("ctrg_journal_entry_complete");
        sql.Should().Contain("deferrable initially deferred");
        sql.Should().Contain("trg_journal_legs_reject_sealed_insert");
        sql.Should().Contain("retained_leg_count < 2");
        sql.Should().Contain("total_debit <> total_credit");
        sql.Should().Contain("trg_journal_integrity_seals_immutable");
        sql.Should().Contain("trg_journal_integrity_seals_truncate_guard");
        sql.Should().Contain("trg_journal_open_postings_guard");

        sql.IndexOf("lock table __SCHEMA__.journal_entries", StringComparison.Ordinal)
            .Should().BeLessThan(
                sql.IndexOf("do $migration$", StringComparison.Ordinal),
                "writers must be excluded before retained entries are validated and backfilled");
    }

    [Fact]
    public void LedgerJournalAsOfIndexMigration_DefinesHydrationIndexes()
    {
        var sql = ReadMigration("V_ledger_023__journal_as_of_indexes.sql");

        sql.Should().Contain("ix_accounting_periods_ledger_book_period");
        sql.Should().Contain("on __SCHEMA__.accounting_periods (ledger_book_id, period_id)");
        sql.Should().Contain("ix_journal_entries_period_as_of");
        sql.Should().Contain("on __SCHEMA__.journal_entries (period_id, occurred_at, global_sequence, journal_entry_id)");
        sql.Should().Contain("ix_journal_entries_as_of");
        sql.Should().Contain("on __SCHEMA__.journal_entries (occurred_at, global_sequence, journal_entry_id)");
    }


    [Theory]
    [InlineData("Simulated")]
    [InlineData("seeded")]
    [InlineData("seed")]
    [InlineData("demo")]
    [InlineData("fixture")]
    [InlineData("sample")]
    [InlineData("placeholder")]
    public void PostingCommand_UnmarkedNonRealEvidence_IsRejectedAtAppendBoundary(string evidenceSource)
    {
        var write = BuildSimulatedOriginPostingWrite(DataProvenance.Real, evidenceSource);

        var act = () => AccountingPostingCommandValidator.NormalizeAndValidate(write);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*unmarked simulated figure*");
    }

    [Fact]
    public void PostingCommand_SimulatedMarkRetained_PostsAndRetainsProvenanceTag()
    {
        var write = BuildSimulatedOriginPostingWrite(DataProvenance.Simulated);

        var normalized = AccountingPostingCommandValidator.NormalizeAndValidate(write);

        normalized.Entry.Metadata.Tags.Should().ContainKey("dataProvenance");
        normalized.Entry.Metadata.Tags["dataProvenance"].Should().Be("SIMULATED");
    }

    private static LedgerJournalEntryWrite BuildSimulatedOriginPostingWrite(
        DataProvenance provenance,
        string evidenceSource = "Simulated")
    {
        var periodId = Guid.NewGuid();
        var aggregateId = Guid.NewGuid();
        var ledgerBookId = Guid.NewGuid();
        return BuildBalancedJournalWrite(periodId) with
        {
            AggregateId = aggregateId,
            PostingCommand = new AccountingPostingCommandDto(
                Guid.NewGuid(),
                aggregateId,
                periodId,
                new DateOnly(2026, 1, 31),
                DateTimeOffset.Parse("2026-01-31T21:00:00Z"),
                "sim:shadow-book:20260131",
                SourceEventType: "CapitalCall",
                ApprovalState: AccountingPostingApprovalStateDto.Approved,
                ApprovalId: "approval-sim-1",
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        "evidence-sim-1",
                        "evidence://sim/shadow-book-1",
                        AccountingPostingEvidenceKindDto.Source,
                        evidenceSource,
                        DateTimeOffset.Parse("2026-01-31T20:00:00Z"),
                        "fund-controller")
                ],
                LedgerBookId: ledgerBookId)
            {
                Provenance = provenance
            }
        };
    }

    [Fact]
    public void PostingCommand_ApprovedCommand_NormalizesWriteMetadataAndEvidence()
    {
        var periodId = Guid.NewGuid();
        var aggregateId = Guid.NewGuid();
        var sourceEventId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var ledgerBookId = Guid.NewGuid();
        var write = BuildBalancedJournalWrite(periodId) with
        {
            AggregateId = aggregateId,
            PostingCommand = new AccountingPostingCommandDto(
                commandId,
                aggregateId,
                periodId,
                new DateOnly(2026, 1, 31),
                DateTimeOffset.Parse("2026-01-31T21:00:00Z"),
                "capital-call:fund-alpha:20260131",
                SourceEventId: sourceEventId,
                SourceEventType: "CapitalCall",
                TreasuryContext: new TreasuryLedgerContextDto(
                    EffectiveDate: new DateOnly(2026, 1, 31),
                    IdempotencyKey: "capital-call:fund-alpha:20260131",
                    FundEventId: "fund-event:fund-alpha:capital-call:20260131",
                    FundEventType: "CapitalCall",
                    CapitalAccountId: "capital-account:fund-alpha:lp-1"),
                ApprovalState: AccountingPostingApprovalStateDto.Approved,
                ApprovalId: "approval-capital-call-1",
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        "evidence-capital-call-1",
                        "evidence://capital-call/notice-1",
                        AccountingPostingEvidenceKindDto.Source,
                        "DocumentVault",
                        DateTimeOffset.Parse("2026-01-31T20:00:00Z"),
                        "fund-controller")
                ],
                LedgerBookId: ledgerBookId)
        };

        var normalized = AccountingPostingCommandValidator.NormalizeAndValidate(write);

        normalized.CommandId.Should().Be(commandId);
        normalized.SourceEventId.Should().Be(sourceEventId);
        normalized.LedgerBookId.Should().Be(ledgerBookId);
        normalized.Entry.Metadata.EffectiveDate.Should().Be(new DateOnly(2026, 1, 31));
        normalized.Entry.Metadata.IdempotencyKey.Should().Be("capital-call:fund-alpha:20260131");
        normalized.Entry.Metadata.FundEventId.Should().Be("fund-event:fund-alpha:capital-call:20260131");
        normalized.Entry.Metadata.CapitalAccountId.Should().Be("capital-account:fund-alpha:lp-1");
        normalized.Entry.Metadata.EvidenceReferences.Should().ContainSingle(evidence =>
            evidence.EvidenceId == "evidence-capital-call-1" &&
            evidence.Uri == "evidence://capital-call/notice-1" &&
            evidence.Kind == AccountingPostingEvidenceKindDto.Source.ToString());
    }

    [Fact]
    public void PostingCommand_MetadataLineDimensions_AreMaterializedBeforeAppend()
    {
        var periodId = Guid.NewGuid();
        var aggregateId = Guid.NewGuid();
        var sourceEventId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var instrumentId = Guid.NewGuid();
        var positionId = Guid.NewGuid();
        var ledgerBookId = Guid.NewGuid();
        var write = BuildBalancedJournalWrite(periodId) with
        {
            AggregateId = aggregateId
        };
        var debitLine = write.Entry.Lines.Single(line => line.Debit > 0m);
        var creditLine = write.Entry.Lines.Single(line => line.Credit > 0m);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [$"lineDimensions.{debitLine.EntryId:N}.fundId"] = " fund-alpha ",
            [$"lineDimensions.{debitLine.EntryId:N}.entityId"] = "entity-master",
            [$"lineDimensions.{debitLine.EntryId:N}.instrumentId"] = instrumentId.ToString("D"),
            [$"lineDimensions.{debitLine.EntryId:N}.positionId"] = positionId.ToString("D"),
            [$"lineDimensions.{debitLine.EntryId:N}.costCenterId"] = "investment-ops",
            [$"lineDimensions.{debitLine.EntryId:N}.counterpartyId"] = "custodian-bny",
            [$"lineDimensions.{debitLine.EntryId:N}.externalGl.Department"] = " InvestmentOps ",
            [$"lineDimensions.{creditLine.EntryId:N}.fundId"] = "fund-alpha",
            [$"lineDimensions.{creditLine.EntryId:N}.entityId"] = "entity-master",
            [$"lineDimensions.{creditLine.EntryId:N}.costCenterId"] = "income-review",
            [$"lineDimensions.{creditLine.EntryId:N}.externalGl.Department"] = "FundAccounting"
        };
        write = write with
        {
            Entry = new JournalEntry(
                write.Entry.JournalEntryId,
                write.Entry.Timestamp,
                write.Entry.Description,
                write.Entry.Lines,
                new JournalEntryMetadata(
                    ActivityType: "CustodianInterestAccrual",
                    Tags: tags)),
            PostingCommand = new AccountingPostingCommandDto(
                commandId,
                aggregateId,
                periodId,
                new DateOnly(2026, 1, 31),
                DateTimeOffset.Parse("2026-01-31T21:00:00Z"),
                "custodian-interest:fund-alpha:20260131",
                SourceEventId: sourceEventId,
                SourceEventType: "CustodianInterestAccrual",
                ApprovalState: AccountingPostingApprovalStateDto.Approved,
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        "evidence-interest-accrual-1",
                        "evidence://custodian/interest-accrual-1",
                        AccountingPostingEvidenceKindDto.Source,
                        "DocumentVault",
                        DateTimeOffset.Parse("2026-01-31T20:00:00Z"),
                        "fund-controller")
                ],
                LedgerBookId: ledgerBookId)
        };

        var normalized = AccountingPostingCommandValidator.NormalizeAndValidate(write);

        normalized.LedgerBookId.Should().Be(ledgerBookId);
        var normalizedDebit = normalized.Entry.Lines.Single(line => line.EntryId == debitLine.EntryId);
        normalizedDebit.Dimensions.Should().NotBeNull();
        normalizedDebit.Dimensions!.FundId.Should().Be("fund-alpha");
        normalizedDebit.Dimensions.EntityId.Should().Be("entity-master");
        normalizedDebit.Dimensions.InstrumentId.Should().Be(instrumentId);
        normalizedDebit.Dimensions.PositionId.Should().Be(positionId);
        normalizedDebit.Dimensions.CostCenterId.Should().Be("investment-ops");
        normalizedDebit.Dimensions.CounterpartyId.Should().Be("custodian-bny");
        normalizedDebit.Dimensions.ExternalGlDimensions["Department"].Should().Be("InvestmentOps");

        var normalizedCredit = normalized.Entry.Lines.Single(line => line.EntryId == creditLine.EntryId);
        normalizedCredit.Dimensions.Should().NotBeNull();
        normalizedCredit.Dimensions!.FundId.Should().Be("fund-alpha");
        normalizedCredit.Dimensions.EntityId.Should().Be("entity-master");
        normalizedCredit.Dimensions.CostCenterId.Should().Be("income-review");
        normalizedCredit.Dimensions.ExternalGlDimensions["Department"].Should().Be("FundAccounting");
    }

    [Fact]
    public void PostingCommand_PendingReviewerState_RejectsBeforeAppend()
    {
        var periodId = Guid.NewGuid();
        var aggregateId = Guid.NewGuid();
        var ledgerBookId = Guid.NewGuid();
        var write = BuildBalancedJournalWrite(periodId) with
        {
            AggregateId = aggregateId,
            PostingCommand = new AccountingPostingCommandDto(
                Guid.NewGuid(),
                aggregateId,
                periodId,
                new DateOnly(2026, 1, 31),
                DateTimeOffset.Parse("2026-01-31T21:00:00Z"),
                "capital-call:fund-alpha:pending",
                SourceEventId: Guid.NewGuid(),
                SourceEventType: "CapitalCall",
                ApprovalState: AccountingPostingApprovalStateDto.Pending,
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        "evidence-capital-call-pending",
                        "evidence://capital-call/pending",
                        AccountingPostingEvidenceKindDto.Source,
                        "DocumentVault",
                        DateTimeOffset.Parse("2026-01-31T20:00:00Z"),
                        "fund-controller")
                ],
                LedgerBookId: ledgerBookId)
        };

        var act = () => AccountingPostingCommandValidator.NormalizeAndValidate(write);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*approved or not-required reviewer state*");
    }

    [Fact]
    public void PostingCommand_LedgerBookMismatch_RejectsBeforeAppend()
    {
        var periodId = Guid.NewGuid();
        var aggregateId = Guid.NewGuid();
        var writeLedgerBookId = Guid.NewGuid();
        var commandLedgerBookId = Guid.NewGuid();
        var write = BuildBalancedJournalWrite(periodId) with
        {
            AggregateId = aggregateId,
            LedgerBookId = writeLedgerBookId,
            PostingCommand = new AccountingPostingCommandDto(
                Guid.NewGuid(),
                aggregateId,
                periodId,
                new DateOnly(2026, 1, 31),
                DateTimeOffset.Parse("2026-01-31T21:00:00Z"),
                "capital-call:fund-alpha:book-mismatch",
                SourceEventId: Guid.NewGuid(),
                SourceEventType: "CapitalCall",
                ApprovalState: AccountingPostingApprovalStateDto.Approved,
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        "evidence-capital-call-book-mismatch",
                        "evidence://capital-call/book-mismatch",
                        AccountingPostingEvidenceKindDto.Source,
                        "DocumentVault",
                        DateTimeOffset.Parse("2026-01-31T20:00:00Z"),
                        "fund-controller")
                ],
                LedgerBookId: commandLedgerBookId)
        };

        var act = () => AccountingPostingCommandValidator.NormalizeAndValidate(write);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*ledger book id conflicts*");
    }

    [Fact]
    public void PostingCommand_MissingLedgerBook_RejectsBeforeAppend()
    {
        var periodId = Guid.NewGuid();
        var aggregateId = Guid.NewGuid();
        var write = BuildBalancedJournalWrite(periodId) with
        {
            AggregateId = aggregateId,
            PostingCommand = new AccountingPostingCommandDto(
                Guid.NewGuid(),
                aggregateId,
                periodId,
                new DateOnly(2026, 1, 31),
                DateTimeOffset.Parse("2026-01-31T21:00:00Z"),
                "capital-call:fund-alpha:missing-book",
                SourceEventId: Guid.NewGuid(),
                SourceEventType: "CapitalCall",
                ApprovalState: AccountingPostingApprovalStateDto.Approved,
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        "evidence-capital-call-missing-book",
                        "evidence://capital-call/missing-book",
                        AccountingPostingEvidenceKindDto.Source,
                        "DocumentVault",
                        DateTimeOffset.Parse("2026-01-31T20:00:00Z"),
                        "fund-controller")
                ])
        };

        var act = () => AccountingPostingCommandValidator.NormalizeAndValidate(write);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*ledger book id is required*");
    }

    [Fact]
    public void PostingCommand_ReversalWithoutSourceJournalLineage_RejectsBeforeAppend()
    {
        var periodId = Guid.NewGuid();
        var aggregateId = Guid.NewGuid();
        var ledgerBookId = Guid.NewGuid();
        var write = BuildBalancedJournalWrite(periodId) with
        {
            AggregateId = aggregateId,
            PostingCommand = new AccountingPostingCommandDto(
                Guid.NewGuid(),
                aggregateId,
                periodId,
                new DateOnly(2026, 1, 31),
                DateTimeOffset.Parse("2026-01-31T21:00:00Z"),
                "capital-call:fund-alpha:reversal",
                AccountingPostingIntentDto.Reversal,
                SourceEventId: Guid.NewGuid(),
                SourceEventType: "CapitalCallReversal",
                ApprovalState: AccountingPostingApprovalStateDto.Approved,
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        "evidence-capital-call-reversal",
                        "evidence://capital-call/reversal",
                        AccountingPostingEvidenceKindDto.Correction,
                        "DocumentVault",
                        DateTimeOffset.Parse("2026-01-31T20:00:00Z"),
                        "fund-controller")
                ],
                LedgerBookId: ledgerBookId)
        };

        var act = () => AccountingPostingCommandValidator.NormalizeAndValidate(write);

        act.Should().Throw<LedgerValidationException>()
            .WithMessage("*source journal entry lineage*");
    }

    [Fact]
    public void LedgerPostingKindMigration_DefinesJournalPostingKindColumnsAndIndexes()
    {
        var sql = ReadMigration("V_ledger_006__journal_posting_kind.sql");

        sql.Should().Contain("add column if not exists posting_kind text not null default 'Originating'");
        sql.Should().Contain("ck_journal_entries_posting_kind");
        sql.Should().Contain("ck_journal_legs_posting_kind");
        sql.Should().Contain("ix_journal_entries_period_posting_kind");
        sql.Should().Contain("ix_journal_legs_period_posting_kind");
    }

    [Fact]
    public void LedgerAdjustmentApprovalMigration_DefinesJournalApprovalMetadataColumnsAndIndexes()
    {
        var sql = ReadMigration("V_ledger_007__journal_adjustment_approval_metadata.sql");

        sql.Should().Contain("add column if not exists adjustment_approval_metadata jsonb null");
        sql.Should().Contain("ck_journal_entries_adjustment_approval_metadata");
        sql.Should().Contain("ck_journal_legs_adjustment_approval_metadata");
        sql.Should().Contain("ix_journal_entries_adjustment_approval_id");
        sql.Should().Contain("ix_journal_entries_period_adjustment_approval_status");
    }

    [Fact]
    public void LedgerOperationsContinuityMigration_DefinesWorkflowSnapshotAndAuditTables()
    {
        var sql = ReadMigration("V_ledger_008__operations_continuity.sql");

        sql.Should().Contain("create table if not exists __SCHEMA__.operations_continuity_workflows");
        sql.Should().Contain("workflow_json jsonb not null");
        sql.Should().Contain("derived_status text not null");
        sql.Should().Contain("create table if not exists __SCHEMA__.operations_continuity_audit");
        sql.Should().Contain("audit_json jsonb not null");
        sql.Should().Contain("ux_operations_continuity_audit_previous_hash");
        sql.Should().Contain("ux_operations_continuity_open_workflow");
    }

    [Fact]
    public void LedgerTaxLotPersistenceMigration_DefinesPoliciesLotsAndOpenLotIndexes()
    {
        var sql = ReadMigration("V_ledger_009__tax_lot_persistence.sql");

        sql.Should().Contain("create table if not exists __SCHEMA__.tax_lot_policies");
        sql.Should().Contain("relief_method text not null");
        sql.Should().Contain("ck_tax_lot_policies_relief_method");
        sql.Should().Contain("ux_tax_lot_policies_book_account_effective");
        sql.Should().Contain("create table if not exists __SCHEMA__.tax_lots");
        sql.Should().Contain("original_quantity numeric(38, 12) not null");
        sql.Should().Contain("open_quantity numeric(38, 12) not null");
        sql.Should().Contain("ck_tax_lots_quantity");
        sql.Should().Contain("ux_tax_lots_book_account_lot");
        sql.Should().Contain("ix_tax_lots_book_account_open");
        sql.Should().Contain("ix_tax_lots_source_journal_entry");
    }

    [Fact]
    public async Task SaveTaxLotPolicyAsync_RejectsInvalidPolicyBeforeOpeningConnection()
    {
        var store = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions());
        var policy = new LedgerAccountTaxLotPolicyRecord(
            PolicyRecordId: Guid.Empty,
            LedgerBookId: Guid.NewGuid(),
            Account: new LedgerAccount("Assets:Securities", LedgerAccountType.Asset, "AAPL"),
            ReliefMethod: LedgerTaxLotReliefMethod.Hifo,
            PolicyId: "tax-lot-policy-aapl-hifo",
            EffectiveDate: new DateOnly(2026, 1, 1),
            CreatedAt: DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            UpdatedAt: DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

        var act = () => store.SaveTaxLotPolicyAsync(policy);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*policy record id*");
    }

    [Fact]
    public async Task SaveTaxLotAsync_RejectsInvalidLotQuantityBeforeOpeningConnection()
    {
        var store = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions());
        var lot = new LedgerTaxLotRecord(
            TaxLotRecordId: Guid.NewGuid(),
            LedgerBookId: Guid.NewGuid(),
            Account: new LedgerAccount("Assets:Securities", LedgerAccountType.Asset, "AAPL"),
            LotId: "lot-aapl-1",
            AcquiredDate: new DateOnly(2026, 1, 5),
            OriginalQuantity: 100m,
            OpenQuantity: 125m,
            UnitCost: 145m,
            Currency: "USD",
            CreatedAt: DateTimeOffset.Parse("2026-01-05T00:00:00Z"),
            UpdatedAt: DateTimeOffset.Parse("2026-01-05T00:00:00Z"));

        var act = () => store.SaveTaxLotAsync(lot);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>()
            .WithMessage("*Open tax-lot quantity*");
    }

    private static LedgerJournalEntryWrite BuildBalancedJournalWrite(
        Guid periodId,
        DateTimeOffset? timestamp = null)
    {
        var journalEntryId = Guid.NewGuid();
        var occurredAt = timestamp ?? DateTimeOffset.Parse("2026-01-31T21:00:00Z");
        const string description = "Balanced month-end test posting";
        return new LedgerJournalEntryWrite(
            new JournalEntry(
                journalEntryId,
                occurredAt,
                description,
                [
                    new LedgerEntry(
                        Guid.NewGuid(),
                        journalEntryId,
                        occurredAt,
                        new LedgerAccount("Cash", LedgerAccountType.Asset),
                        debit: 100m,
                        credit: 0m,
                        description),
                    new LedgerEntry(
                        Guid.NewGuid(),
                        journalEntryId,
                        occurredAt,
                        new LedgerAccount("Management fees", LedgerAccountType.Revenue),
                        debit: 0m,
                        credit: 100m,
                        description)
                ]),
            AggregateId: Guid.NewGuid(),
            PeriodId: periodId);
    }

    private static LedgerJournalEntryWrite BuildBookScopedPostingWrite(
        Guid ledgerBookId,
        Guid periodId,
        AccountingBookContextDto? bookContext,
        string accountingPolicyId,
        string accountingPolicyVersion)
    {
        var write = BuildBalancedJournalWrite(
            periodId,
            DateTimeOffset.Parse("2026-01-15T18:00:00Z")) with
        {
            AggregateId = ledgerBookId,
            AccountingBasis = AccountingBasisKindDto.Gaap,
            AccountingPolicyId = accountingPolicyId,
            AccountingPolicyVersion = accountingPolicyVersion,
            LedgerBookId = ledgerBookId
        };
        var command = new AccountingPostingCommandDto(
            Guid.NewGuid(),
            write.AggregateId,
            periodId,
            new DateOnly(2026, 1, 15),
            write.Entry.Timestamp,
            $"governed-book-context:{Guid.NewGuid():N}",
            AccountingPostingIntentDto.Originating,
            SourceEventId: Guid.NewGuid(),
            CorrelationId: Guid.NewGuid(),
            CausationId: Guid.NewGuid(),
            SourceEventType: "GovernedBookContextTest",
            ApprovalState: AccountingPostingApprovalStateDto.Approved,
            ApprovalId: $"approval:{Guid.NewGuid():N}",
            Evidence:
            [
                new AccountingPostingEvidenceReferenceDto(
                    $"evidence:{Guid.NewGuid():N}",
                    "evidence://ledger-book/context",
                    AccountingPostingEvidenceKindDto.Source,
                    "LedgerBookAuthority",
                    write.Entry.Timestamp.AddMinutes(-1),
                    "fund-controller")
            ],
            LedgerBookId: ledgerBookId)
        {
            BookContext = bookContext,
            RulePackReference = new AccountingRulePackReferenceDto(
                "gaap-rule-pack",
                "v1",
                "governed-book-context",
                "v1")
        };

        return write with { PostingCommand = command };
    }

    private static LedgerJournalEntryWrite BuildTreasuryJournalWrite(
        Guid periodId,
        DateOnly? effectiveDate = null,
        string? idempotencyKey = "capital-call:fund-alpha:20260131")
    {
        var write = BuildBalancedJournalWrite(periodId);
        var entry = new JournalEntry(
            write.Entry.JournalEntryId,
            write.Entry.Timestamp,
            write.Entry.Description,
            write.Entry.Lines,
            new JournalEntryMetadata(
                ActivityType: "CapitalCall",
                EffectiveDate: effectiveDate ?? new DateOnly(2026, 1, 31),
                IdempotencyKey: idempotencyKey,
                FundEventId: "fund-event:fund-alpha:capital-call:20260131",
                FundEventType: "CapitalCall",
                CapitalAccountId: "capital-account:fund-alpha:lp-1",
                InvestorId: "investor:lp-1",
                PaymentIntentId: "payment:fund-alpha:capital-call:20260131",
                SettlementReference: "settlement:fund-alpha:capital-call:20260131"));

        return write with { Entry = entry };
    }

    private static LedgerJournalEntryWrite BuildInstrumentJournalWrite(
        Guid periodId,
        bool includeSecurityMasterProvenance = true,
        bool includeApprovalEvidence = true,
        bool includeActiveSecurityMasterStatus = true,
        bool includeLedgerMapping = true,
        string? instrumentLineSymbol = "AAPL",
        string? ledgerMappingReference = null,
        string? extraInstrumentLineSymbol = null,
        string? metadataSymbol = "AAPL",
        bool includeInstrumentLine = true,
        bool includeProvenanceActiveSecurityStatus = false)
    {
        var journalEntryId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.Parse("2026-01-31T21:00:00Z");
        var securityId = Guid.Parse("BCE42470-8F6B-4BD3-9FC7-B8763F8B48B1");
        var symbol = metadataSymbol ?? "AAPL";
        const string description = "Approved Security Master instrument posting";
        var mapping = includeLedgerMapping ? ledgerMappingReference ?? "ledger-map:aapl-gaap-securities" : "missing";
        var approval = includeApprovalEvidence ? "sm-approval:aapl-controller" : "missing";
        var activeStatus = includeActiveSecurityMasterStatus ? "security-status:active" : "missing";
        var provenanceStatus = includeProvenanceActiveSecurityStatus ? ";security-status:active" : string.Empty;
        var provenance = includeApprovalEvidence
            ? $"security-master:{securityId:N};snapshot:test-source-hash;approved:true{provenanceStatus}"
            : $"security-master:{securityId:N};snapshot:test-source-hash{provenanceStatus}";
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["securityMasterLineage"] = $"{symbol}:{securityId:N}:{mapping}:{approval}:{activeStatus}:{provenance}"
        };
        if (includeSecurityMasterProvenance)
        {
            tags["securityMasterProvenance"] = provenance;
        }

        var lines = new List<LedgerEntry>();
        if (includeInstrumentLine)
        {
            lines.Add(new LedgerEntry(
                Guid.NewGuid(),
                journalEntryId,
                occurredAt,
                new LedgerAccount("Securities", LedgerAccountType.Asset, instrumentLineSymbol),
                debit: 100m,
                credit: 0m,
                description));
        }
        else
        {
            lines.Add(new LedgerEntry(
                Guid.NewGuid(),
                journalEntryId,
                occurredAt,
                new LedgerAccount("Cash", LedgerAccountType.Asset),
                debit: 100m,
                credit: 0m,
                description));
        }

        if (!string.IsNullOrWhiteSpace(extraInstrumentLineSymbol))
        {
            lines.Add(new LedgerEntry(
                Guid.NewGuid(),
                journalEntryId,
                occurredAt,
                new LedgerAccount("Securities", LedgerAccountType.Asset, extraInstrumentLineSymbol),
                debit: 50m,
                credit: 0m,
                description));
        }

        lines.Add(new LedgerEntry(
            Guid.NewGuid(),
            journalEntryId,
            occurredAt,
            new LedgerAccount("Cash", LedgerAccountType.Asset),
            debit: 0m,
            credit: lines.Sum(static line => line.Debit),
            description));

        return new LedgerJournalEntryWrite(
            new JournalEntry(
                journalEntryId,
                occurredAt,
                description,
                lines,
                new JournalEntryMetadata(
                    ActivityType: "operations-continuity",
                    Symbol: metadataSymbol,
                    SecurityId: securityId,
                    LedgerBook: "fund-close",
                    Tags: tags)),
            AggregateId: Guid.NewGuid(),
            PeriodId: periodId,
            CommandId: Guid.NewGuid(),
            AccountingPolicyId: "legacy-v1",
            AccountingPolicyVersion: "legacy-v1",
            RuleId: "operations-continuity-instrument-posting",
            RuleVersion: "v1",
            SourceEventId: Guid.NewGuid(),
            PostingKind: LedgerPostingKindDto.Originating);
    }

    private static LedgerJournalEntryWrite BuildInstrumentJournalWrite(
        Guid periodId,
        InstrumentLedgerGuardCase asset,
        bool includeSecurityMasterProvenance = true,
        bool includeApprovalEvidence = true,
        bool includeActiveSecurityMasterStatus = true,
        bool includeLedgerMapping = true,
        string? ledgerMappingReference = null,
        Guid? provenanceSecurityId = null)
    {
        var journalEntryId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.Parse("2026-01-31T21:00:00Z");
        var description = $"Approved Security Master {asset.AssetClass} posting";
        var mapping = includeLedgerMapping
            ? ledgerMappingReference ?? asset.LedgerMappingReference
            : "missing";
        var approval = includeApprovalEvidence
            ? $"sm-approval:{asset.AssetClass.ToLowerInvariant()}-controller"
            : "missing";
        var activeStatus = includeActiveSecurityMasterStatus ? "security-status:active" : "missing";
        var provenanceId = provenanceSecurityId ?? asset.SecurityId;
        var provenance = includeApprovalEvidence
            ? $"security-master:{provenanceId:N};asset-class:{asset.AssetClass};snapshot:{asset.AssetClass.ToLowerInvariant()}-source-hash;approved:true"
            : $"security-master:{provenanceId:N};asset-class:{asset.AssetClass};snapshot:{asset.AssetClass.ToLowerInvariant()}-source-hash";
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["securityMasterLineage"] = $"{asset.Symbol}:{asset.SecurityId:N}:asset-class:{asset.AssetClass}:{mapping}:{approval}:{activeStatus}:{provenance}",
            ["assetClass"] = asset.AssetClass
        };
        if (includeSecurityMasterProvenance)
        {
            tags["securityMasterProvenance"] = provenance;
        }

        return new LedgerJournalEntryWrite(
            new JournalEntry(
                journalEntryId,
                occurredAt,
                description,
                [
                    new LedgerEntry(
                        Guid.NewGuid(),
                        journalEntryId,
                        occurredAt,
                        new LedgerAccount(asset.AccountName, LedgerAccountType.Asset, asset.Symbol),
                        debit: asset.Debit,
                        credit: 0m,
                        description),
                    new LedgerEntry(
                        Guid.NewGuid(),
                        journalEntryId,
                        occurredAt,
                        new LedgerAccount(asset.OffsetAccountName, LedgerAccountType.Asset),
                        debit: 0m,
                        credit: asset.Debit,
                        description)
                ],
                new JournalEntryMetadata(
                    ActivityType: "multi-asset-ledger-proof",
                    Symbol: asset.Symbol,
                    SecurityId: asset.SecurityId,
                    LedgerBook: "fund-close",
                    Tags: tags)),
            AggregateId: Guid.NewGuid(),
            PeriodId: periodId,
            CommandId: Guid.NewGuid(),
            AccountingPolicyId: "legacy-v1",
            AccountingPolicyVersion: "legacy-v1",
            RuleId: $"multi-asset-{asset.AssetClass.ToLowerInvariant()}-posting",
            RuleVersion: "v1",
            SourceEventId: Guid.NewGuid(),
            PostingKind: LedgerPostingKindDto.Originating);
    }

    public static IEnumerable<object[]> MultiAssetInstrumentGuardCases()
    {
        foreach (var asset in InstrumentLedgerGuardCases)
        {
            yield return [asset];
        }
    }

    private static readonly IReadOnlyList<InstrumentLedgerGuardCase> InstrumentLedgerGuardCases =
    [
        new(
            AssetClass: "Equity",
            Symbol: "AAPL",
            SecurityId: Guid.Parse("A1111111-1111-4111-8111-111111111111"),
            AccountName: "Securities",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:aapl-equity-gaap",
            Debit: 100m),
        new(
            AssetClass: "Option",
            Symbol: "AAPL260117C00150000",
            SecurityId: Guid.Parse("A2222222-2222-4222-8222-222222222222"),
            AccountName: "Option Premium Asset",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:aapl260117c00150000-option-gaap",
            Debit: 12.50m),
        new(
            AssetClass: "Future",
            Symbol: "ESZ6",
            SecurityId: Guid.Parse("A3333333-3333-4333-8333-333333333333"),
            AccountName: "Futures MTM Settlement",
            OffsetAccountName: "Variation Margin",
            LedgerMappingReference: "ledger-map:esz6-future-gaap",
            Debit: 25m),
        new(
            AssetClass: "FxSpot",
            Symbol: "EURUSD",
            SecurityId: Guid.Parse("A4444444-4444-4444-8444-444444444444"),
            AccountName: "FxSpot Position",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:eurusd-fxspot-gaap",
            Debit: 75m),
        new(
            AssetClass: "Bond",
            Symbol: "US91282CJT89",
            SecurityId: Guid.Parse("A5555555-5555-4555-8555-555555555555"),
            AccountName: "Accrued Interest Receivable",
            OffsetAccountName: "Interest Income",
            LedgerMappingReference: "ledger-map:us91282cjt89-bond-gaap",
            Debit: 9.25m),
        new(
            AssetClass: "Mbs",
            Symbol: "FNMA-POOL-AL1234",
            SecurityId: Guid.Parse("A9999999-9999-4999-8999-999999999999"),
            AccountName: "Structured Product Investment",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:fnma-pool-al1234-mbs-gaap",
            Debit: 85m),
        new(
            AssetClass: "Abs",
            Symbol: "ABS-AUTO-2026-A",
            SecurityId: Guid.Parse("AA111111-1111-4111-8111-111111111111"),
            AccountName: "Structured Product Investment",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:abs-auto-2026-a-gaap",
            Debit: 72m),
        new(
            AssetClass: "Clo",
            Symbol: "CLO-WAREHOUSE-26A",
            SecurityId: Guid.Parse("AA222222-2222-4222-8222-222222222222"),
            AccountName: "Structured Product Investment",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:clo-warehouse-26a-gaap",
            Debit: 91m),
        new(
            AssetClass: "Cmbs",
            Symbol: "CMBS-OFFICE-2026A",
            SecurityId: Guid.Parse("AA333333-3333-4333-8333-333333333333"),
            AccountName: "Structured Product Investment",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:cmbs-office-2026a-gaap",
            Debit: 64m),
        new(
            AssetClass: "DirectLoan",
            Symbol: "DL-ACME-2026",
            SecurityId: Guid.Parse("A6666666-6666-4666-8666-666666666666"),
            AccountName: "LoanPrincipal",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:dl-acme-2026-directloan-gaap",
            Debit: 250m),
        new(
            AssetClass: "CustomAsset",
            Symbol: "CA-WIND-01",
            SecurityId: Guid.Parse("A7777777-7777-4777-8777-777777777777"),
            AccountName: "Securities",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:ca-wind-01-customasset-gaap",
            Debit: 150m),
        new(
            AssetClass: "OtherSecurity",
            Symbol: "OS-SIDEPOCKET-01",
            SecurityId: Guid.Parse("A8888888-8888-4888-8888-888888888888"),
            AccountName: "Securities",
            OffsetAccountName: "Cash",
            LedgerMappingReference: "ledger-map:os-sidepocket-01-othersecurity-gaap",
            Debit: 60m)
    ];

    public sealed record InstrumentLedgerGuardCase(
        string AssetClass,
        string Symbol,
        Guid SecurityId,
        string AccountName,
        string OffsetAccountName,
        string LedgerMappingReference,
        decimal Debit);

    private static LedgerAccountingPeriod BuildAccountingPeriod(string status) =>
        new(
            PeriodId: Guid.NewGuid(),
            LedgerBookId: Guid.NewGuid(),
            FiscalYear: 2026,
            PeriodNo: 1,
            Label: "2026-P01",
            StartDate: new DateOnly(2026, 1, 1),
            EndDate: new DateOnly(2026, 1, 31),
            Status: status,
            OpenedAt: DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            ClosedAt: null,
            Version: 1);

    private static LedgerAdjustmentApprovalMetadataDto BuildApprovedAdjustmentApproval() =>
        new(
            ApprovalId: "approval-ledger-adjustment-1",
            Status: LedgerAdjustmentApprovalStatusDto.Approved,
            ApprovedBy: "fund-controller",
            ApprovedAt: DateTimeOffset.Parse("2026-01-31T22:00:00Z"),
            ReasonCode: "month-end-true-up",
            GovernanceCaseId: "case-ledger-close-1",
            EvidenceLink: "evidence://ledger/adjustment/approval-1",
            Notes: "Controller approved soft-close true-up.");

    private static JournalEntry BuildUnbalancedJournalEntry()
    {
        var journalEntryId = Guid.NewGuid();
        var timestamp = DateTimeOffset.Parse("2026-01-31T21:00:00Z");
        const string description = "Unbalanced month-end test posting";
        return new JournalEntry(
            journalEntryId,
            timestamp,
            description,
            [
                new LedgerEntry(
                    Guid.NewGuid(),
                    journalEntryId,
                    timestamp,
                    new LedgerAccount("Cash", LedgerAccountType.Asset),
                    debit: 100m,
                    credit: 0m,
                    description),
            ]);
    }

    private static async Task WaitForAdvisoryLockWaitAsync(
        string connectionString,
        string applicationName,
        CancellationToken ct,
        string waitEvent = "advisory")
    {
        await using var observer = new NpgsqlConnection(connectionString);
        await observer.OpenAsync(ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using var command = observer.CreateCommand();
            command.CommandText =
                """
                select exists (
                    select 1
                    from pg_catalog.pg_stat_activity
                    where application_name = @application_name
                      and wait_event_type = 'Lock'
                      and wait_event = @wait_event);
                """;
            command.Parameters.AddWithValue("application_name", applicationName);
            command.Parameters.AddWithValue("wait_event", waitEvent);
            if (await command.ExecuteScalarAsync(ct) is true)
            {
                return;
            }

            await Task.Delay(25, ct);
        }
    }

    private static string ReadMigration(string fileName)
    {
        var root = FindRepoRoot();
        var path = Path.Combine(root, "src", "Meridian.Storage", "Ledger", "Migrations", fileName);
        return File.ReadAllText(path);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "Meridian.Storage")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate Meridian repository root.");
    }

    /// <summary>
    /// Every dimension declared on <see cref="LedgerLineDimensionSet"/> must survive
    /// canonicalization and reach the JSONB containment predicate.
    ///
    /// Both paths rebuild the field list by hand -- <c>CanonicalizeLineDimensions</c> reconstructs
    /// the record field by field, and <c>BuildLineDimensionContainmentJson</c> re-lists every key --
    /// and neither can reach <c>LedgerLineDimensionSetFields</c>, which is internal to
    /// Meridian.Ledger. A dimension added to the record but not threaded through them fails
    /// silently in the worst way: canonicalization strips it before persistence, and the
    /// containment predicate ignores it, so a dimension-scoped journal query returns rows that do
    /// not match the requested scope. No exception, no log -- wrong rows (ACCT-CHECKLIST-03).
    ///
    /// Reflecting over the record turns that drift into a build failure here instead.
    /// </summary>
    [Fact]
    public void LineDimensions_CarryEveryDeclaredDimensionThroughCanonicalizationAndContainment()
    {
        var populated = FullyPopulatedLineDimensions();
        var declared = typeof(LedgerLineDimensionSet)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(static property => property.Name, StringComparer.Ordinal)
            .ToArray();

        // Check the fixture first, so a newly declared dimension reports as an unset fixture rather
        // than as a mysterious missing key in one of the assertions below.
        foreach (var property in declared)
        {
            HasDimensionValue(property, populated).Should().BeTrue(
                "{0} is declared on LedgerLineDimensionSet but this fixture leaves it unset; populate "
                + "it so the canonicalization and containment assertions actually cover it",
                property.Name);
        }

        var canonical = PostgresLedgerJournalStore.CanonicalizeLineDimensions(populated);

        canonical.Should().NotBeNull();
        foreach (var property in declared)
        {
            HasDimensionValue(property, canonical!).Should().BeTrue(
                "canonicalization must preserve {0}; it rebuilds the record field by field, so a "
                + "dimension it does not list is stripped before the line is ever persisted",
                property.Name);
        }

        var json = PostgresLedgerJournalStore.BuildLineDimensionContainmentJson(populated);

        json.Should().NotBeNull();
        using var document = JsonDocument.Parse(json!);
        var containmentKeys = document.RootElement
            .EnumerateObject()
            .Select(static property => property.Name)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var property in declared)
        {
            containmentKeys.Should().Contain(
                ToCamelCase(property.Name),
                "the containment predicate must filter on {0}; a dimension missing from it is ignored "
                + "by dimension-scoped journal queries, which then return rows outside the requested scope",
                property.Name);
        }
    }

    /// <summary>
    /// A <see cref="LedgerLineDimensionSet"/> with every declared dimension populated. Kept beside
    /// the reflection test that consumes it: when a dimension is added to the record, that test
    /// fails here first and names the field to add.
    /// </summary>
    private static LedgerLineDimensionSet FullyPopulatedLineDimensions()
        => new(
            FundId: "fund-alpha",
            EntityId: "entity-master",
            SleeveId: "sleeve-core",
            StrategyId: "strategy-momentum",
            InvestorId: "investor-lp-1",
            CapitalAccountId: "capital-account-1",
            InstrumentId: Guid.Parse("2a9e5505-f6c6-4ce4-aac5-a80ab95968f2"),
            TaxLotId: "tax-lot-1",
            CostCenterId: "fund-accounting",
            CounterpartyId: "administrator",
            ExternalGlDimensions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Department"] = "FundAccounting"
            },
            OrganizationId: "organization-1",
            PortfolioId: "portfolio-1",
            BookId: "book-1",
            AccountId: "account-1",
            CustomerId: "customer-1",
            VendorId: "vendor-1",
            ProjectId: "project-1")
        {
            PositionId = Guid.Parse("51e16a9e-56f3-4765-81b6-403c38a29d70"),
            IntercompanyAgreementId = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
            IntercompanyAgreementVersion = 1,
            AccountingArrangementId = "51e16a9e-56f3-4765-81b6-403c38a29d71",
            AccountingArrangementRevisionId = "51e16a9e-56f3-4765-81b6-403c38a29d72",
            ChartAccountNodeId = "51e16a9e-56f3-4765-81b6-403c38a29d73",
            AccountBindingRevisionId = "51e16a9e-56f3-4765-81b6-403c38a29d74",
            IntercompanyTransactionId = "recharge-transaction-1"
        };

    private static bool HasDimensionValue(PropertyInfo property, LedgerLineDimensionSet dimensions)
        => property.GetValue(dimensions) switch
        {
            null => false,
            string text => !string.IsNullOrWhiteSpace(text),
            // Never null -- it defaults to an empty dictionary -- so emptiness is what "unset" means.
            IReadOnlyDictionary<string, string> externalGlDimensions => externalGlDimensions.Count > 0,
            _ => true
        };

    private sealed class FixedQueryTenantAccessor(string tenantId) : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => tenantId;
    }

    private static string ToCamelCase(string name)
        => char.ToLowerInvariant(name[0]) + name[1..];
}
