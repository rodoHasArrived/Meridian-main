using System.Diagnostics;
using System.Text.Json;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.ProcessTestHelper;
using Microsoft.Extensions.Logging.Abstractions;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed partial class AtomicTaxLotJournalStoreTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _receiptOutput;

    public AtomicTaxLotJournalStoreTests(Xunit.Abstractions.ITestOutputHelper receiptOutput)
        => _receiptOutput = receiptOutput;

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task FillReceipts_ReadOnlyBatchRequiresTenantBookPeriodAndUncorrectedComponents()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("fund-receipts", "tenant-alpha");
        var book = Guid.NewGuid();
        var now = DateTimeOffset.Parse("2026-05-01T00:00:00Z");
        await database.JournalStore.SaveLedgerBookAsync(new LedgerBookRecord(book, "fund-receipts",
            Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Receipts", "USD", now, now));
        var period = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(
            Guid.NewGuid(), book, 2026, 5, "May", new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0), 0);
        var authority = await database.SeedLotReferenceAuthorityAsync(book, TestSecurityId, TestBookPositionId);
        var original = BuildAcquisitionCommand(book, period.PeriodId, period.Version);
        var entry = original.Journal.Entry;
        var fill = Guid.NewGuid();
        var command = (original with
        {
            ReferenceVersions = authority.Versions,
            Journal = original.Journal with
            {
                Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
                    entry.Metadata with { FillId = fill })
            }
        }).WithComputedFingerprint();
        await database.JournalStore.AppendAssetPostingAsync(command);
        var owner = new PostgresLedgerJournalStore(database.Options, new ReceiptTenant("tenant-alpha"),
            TenantScopeEnforcementOptions.FailClosed);
        var foreign = new PostgresLedgerJournalStore(database.Options, new ReceiptTenant("tenant-other"),
            TenantScopeEnforcementOptions.FailClosed);
        var batches = new[] { command.MutationBatchId };
        var initial = await owner.GetPeriodAsync(period.PeriodId);
        var receipt = (await owner.ReadUncorrectedFillReceiptsAsync("tenant-alpha", book, period.PeriodId, batches, default))
            .Should().ContainSingle().Which;
        receipt.Components.Should().Equal(entry.JournalEntryId);
        receipt.Fingerprint.Should().Be(command.CanonicalFingerprint);
        (await foreign.ReadUncorrectedFillReceiptsAsync("tenant-other", book, period.PeriodId, batches, default)).Should().BeEmpty();
        (await foreign.ReadUncorrectedFillReceiptsAsync("tenant-alpha", book, period.PeriodId, batches, default)).Should().BeEmpty();
        (await owner.ReadUncorrectedFillReceiptsAsync("tenant-alpha", Guid.NewGuid(), period.PeriodId, batches, default)).Should().BeEmpty();
        (await owner.ReadUncorrectedFillReceiptsAsync("tenant-alpha", book, Guid.NewGuid(), batches, default)).Should().BeEmpty();
        (await owner.GetPeriodAsync(period.PeriodId)).Should().Be(initial);
    }

    [Fact]
    public void FillReceipts_CompareIdentityAndCompleteUnorderedComponentSet()
    {
        var batch = Guid.NewGuid();
        var trade = Guid.NewGuid();
        var fee = Guid.NewGuid();
        var before = new FillJournalReceipt(batch, trade, "fingerprint", [trade, fee]);
        FillJournalReceipt.SameEvidence([before], [before with { Components = [fee, trade] }]).Should().BeTrue();
        FillJournalReceipt.SameEvidence([before], [before with { Components = [trade] }]).Should().BeFalse();
        FillJournalReceipt.SameEvidence([before], [before with { Components = [trade, trade] }]).Should().BeFalse();
        FillJournalReceipt.SameEvidence([before], [before with { Fingerprint = "different" }]).Should().BeFalse();
        FillJournalReceipt.SameEvidence([before], [before with { JournalId = fee }]).Should().BeFalse();
        FillJournalReceipt.SameEvidence([before], []).Should().BeFalse();
        FillJournalReceipt.SameEvidence([before, before], [before, before]).Should().BeFalse();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task FillReceipts_PartialCommissionRemainsOutstandingAcrossPostgresStoreRestart()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var registry = new PostgresFundProfileTenancyRegistry(database.Options);
        await registry.BindAsync("fund-commission-restart", "tenant-alpha");
        var book = Guid.NewGuid();
        var account = Guid.NewGuid();
        var now = DateTimeOffset.Parse("2026-05-01T00:00:00Z");
        await database.JournalStore.SaveLedgerBookAsync(new LedgerBookRecord(book, "fund-commission-restart",
            account, FundStructureNodeKindDto.Fund, "Commission restart", "USD", now, now));
        var period = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(
            Guid.NewGuid(), book, 2026, 5, "May", new(2026, 5, 1), new(2026, 5, 31), "Open", now, null, 0), 0);
        var authority = await database.SeedLotReferenceAuthorityAsync(book, TestSecurityId, TestBookPositionId);
        var firstId = Guid.NewGuid();
        var report = new ExecutionReport
        {
            ExecutionId = "synthetic-crash-second",
            OrderId = "order-2",
            Symbol = "TEST",
            Side = OrderSide.Buy,
            OrderStatus = OrderStatus.PartiallyFilled,
            ReportType = ExecutionReportType.PartialFill,
            OrderQuantity = 100m,
            FilledQuantity = 30m,
            FillPrice = 11m,
            Commission = 1.50m,
            Fees = 0m,
            SlippageCost = 0m,
            Timestamp = now.AddDays(12)
        };
        var secondId = PaperSessionFillRecord.ComputeCanonicalFillId(report);
        AtomicTaxLotJournalCommand Trade(Guid fillId, decimal quantity, decimal price)
        {
            var command = BuildAcquisitionCommand(book, period.PeriodId, period.Version, $"trade:{fillId:D}");
            var amount = quantity * price;
            var write = BuildJournalWrite(book, period.PeriodId, command.SourceEventId, command.IdempotencyKey, amount: amount);
            var entry = write.Entry;
            var lot = command.AcquisitionLot!;
            return (command with
            {
                ReferenceVersions = authority.Versions,
                Journal = write with
                {
                    Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
                        entry.Metadata with { FillId = fillId })
                },
                AcquisitionLot = lot with
                {
                    LotId = $"lot:{fillId:D}",
                    SourceJournalEntryId = entry.JournalEntryId,
                    OriginalQuantity = quantity,
                    OpenQuantity = quantity,
                    UnitCost = price,
                    Acquisition = lot.Acquisition! with { TransactionCostBasis = amount, FunctionalCostBasis = amount }
                }
            }).WithComputedFingerprint();
        }
        LedgerJournalEntryWrite Charge(Guid fill, decimal amount)
        {
            var id = Guid.NewGuid();
            var at = now.AddDays(12);
            const string description = "Synthetic commission";
            return new(new JournalEntry(id, at, description,
            [
                new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Commissions", LedgerAccountType.Expense),
                    amount, 0m, description, currency: new LedgerEntryCurrency("USD", "USD", amount, 0m, 1m)),
                new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset),
                    0m, amount, description, currency: new LedgerEntryCurrency("USD", "USD", 0m, amount, 1m))
            ], new JournalEntryMetadata(ActivityType: "execution.trade-commission", FillId: fill,
                EffectiveDate: DateOnly.FromDateTime(at.UtcDateTime), IdempotencyKey: $"fee:{fill:D}")),
                book, period.PeriodId, SourceEventId: Guid.NewGuid(), LedgerBookId: book);
        }
        var first = Trade(firstId, 40m, 10m);
        var second = Trade(secondId, 30m, 11m);
        var firstFee = Charge(firstId, 2m);
        var secondFee = Charge(secondId, 1.50m);
        await database.JournalStore.AppendAssetPostingAsync(first);
        await database.JournalStore.AppendAsync(firstFee);
        await database.JournalStore.AppendAssetPostingAsync(second);
        var batches = new[] { first.MutationBatchId, second.MutationBatchId };
        PostgresLedgerJournalStore Reader(string tenant = "tenant-alpha") =>
            new(database.Options, new ReceiptTenant(tenant), TenantScopeEnforcementOptions.FailClosed);
        Task<IReadOnlyList<FillJournalReceipt>> Observe(PostgresLedgerJournalStore reader) =>
            reader.ReadUncorrectedFillReceiptsAsync("tenant-alpha", book, period.PeriodId, batches, default);
        async Task<decimal> Cash(PostgresLedgerJournalStore reader) =>
            (await reader.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: book, PeriodId: period.PeriodId)))
                .SelectMany(row => row.Entry.Lines).Where(line => line.Account.Name == "Cash")
                .Sum(line => line.Debit - line.Credit);

        var before = await Observe(Reader());
        before.Should().HaveCount(2);
        before.Single(r => r.BatchId == first.MutationBatchId).Components.Should()
            .BeEquivalentTo(new[] { first.Journal.Entry.JournalEntryId, firstFee.Entry.JournalEntryId });
        before.Single(r => r.BatchId == second.MutationBatchId).Components.Should()
            .Equal(second.Journal.Entry.JournalEntryId);
        (await Cash(Reader())).Should().Be(-732m);

        // An actual child accepts the fill into the production WAL and stages its fee
        // in a real PostgreSQL transaction, then is killed without rollback or disposal.
        var crashRoot = Path.Combine(Path.GetTempPath(), $"meridian-fill-crash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(crashRoot);
        var context = new TradeFillLedgerPostingContext("synthetic-crash/v2", book, period.PeriodId, book,
            AccountingProtocolVersion: 2);
        var fill = new TradeExecutedEvent(secondId, "order-2", "TEST", OrderSide.Buy,
            30m, 11m, 1.50m, 0m, -733.50m, secondFee.Entry.Timestamp, account.ToString("D"),
            StrategyId: "synthetic-strategy", RunId: "synthetic-run")
        {
            AccountingRunId = "synthetic-run",
            Origin = new ExecutionFillOrigin("local-paper:synthetic", report.OrderId, Guid.NewGuid(), account,
                "synthetic-run", "synthetic-strategy", null, PaperSessionFillRecord.ComputeCanonicalHash(report), 1.50m, 0m)
        };
        var requestPath = Path.Combine(crashRoot, "request.json");
        var ready = Path.Combine(crashRoot, "ready");
        var walRoot = Path.Combine(crashRoot, "posting");
        try
        {
            await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(new { Context = context, Fill = fill, Fee = secondFee }));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            start.Environment["MERIDIAN_TEST_FILL_CRASH_CONNECTION"] = database.Options.ConnectionString;
            foreach (var argument in new[]
            {
                "exec", "--depsfile", Path.Combine(AppContext.BaseDirectory, "Meridian.Tests.deps.json"),
                "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "Meridian.Tests.runtimeconfig.json"),
                typeof(ProcessTestHelperMarker).Assembly.Location, "fill-fee-crash", requestPath,
                walRoot, database.Options.SchemaName, ready
            })
                start.ArgumentList.Add(argument);
            using var producer = Process.Start(start) ?? throw new InvalidOperationException("Synthetic producer did not start.");
            var errors = producer.StandardError.ReadToEndAsync();
            try
            {
                while (!File.Exists(ready))
                {
                    Assert.False(producer.HasExited, producer.HasExited ? await errors : "");
                    await Task.Delay(25, timeout.Token);
                }
                producer.Kill(entireProcessTree: true);
                await producer.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!producer.HasExited)
                    producer.Kill(entireProcessTree: true);
                await producer.WaitForExitAsync();
            }
            var walOptions = new TradeFillPostingStoreOptions(walRoot, context);
            // Force recovery from the WAL rather than the redundant durable snapshot.
            File.Delete(walOptions.SnapshotPath);
            await using var recoveredWal = new WalTradeFillPostingStore(walOptions,
                NullLogger<WalTradeFillPostingStore>.Instance);
            var pending = (await recoveredWal.LoadPendingAsync()).Should().ContainSingle().Which.TradeEvent;
            pending.FillId.Should().Be(secondId);
            pending.Commission.Should().Be(1.50m);
            (await recoveredWal.AcceptAsync(fill)).WasAlreadyPosted.Should().BeFalse();
            var pendingEvidence = await recoveredWal.ReadEvidenceAsync(account, book, [secondId], default);
            pendingEvidence!.Pending.Should().ContainSingle();
            pendingEvidence.Acknowledged.Should().BeEmpty();
            var restarted = Reader();
            FillJournalReceipt.SameEvidence(before, await Observe(restarted)).Should().BeTrue();
            (await Cash(restarted)).Should().Be(-732m);
            (733.50m + await Cash(restarted)).Should().Be(1.50m);
            (await Observe(Reader("tenant-other"))).Should().BeEmpty();

            var writer = database.RestartJournalStore();
            await writer.AppendAsync(secondFee);
            await writer.AppendAsync(secondFee);
            var completedInRecovery = await Observe(Reader());
            FillJournalReceipt.SameEvidence(before, completedInRecovery).Should().BeFalse();
            completedInRecovery.Single(r => r.BatchId == second.MutationBatchId).Components.Should()
                .BeEquivalentTo(new[] { second.Journal.Entry.JournalEntryId, secondFee.Entry.JournalEntryId });
            (await Cash(Reader())).Should().Be(-733.50m);
            FillJournalReceipt.SameEvidence(completedInRecovery, await Observe(Reader())).Should().BeTrue();
            await recoveredWal.MarkPostedWithEvidenceAsync(secondId,
                [TradeFillConfirmedComponent.From(second.Journal.Entry), TradeFillConfirmedComponent.From(secondFee.Entry)]);
            var acknowledged = await recoveredWal.ReadEvidenceAsync(account, book, [secondId], default);
            acknowledged!.Pending.Should().BeEmpty();
            acknowledged.Acknowledged.Should().ContainSingle().Which.Components.Select(c => c.JournalId)
                .Should().BeEquivalentTo(completedInRecovery.Single(r => r.BatchId == second.MutationBatchId).Components);
            var foreignEvidence = await recoveredWal.ReadEvidenceAsync(Guid.NewGuid(), book, [secondId], default);
            (foreignEvidence?.Acknowledged ?? []).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(crashRoot, recursive: true);
        }
        // The following paired benchmark uses the already completed ledger evidence.
        var completed = await Observe(Reader());

        // Paired microbenchmark of the old one-read and new two-read receipt boundary.
        // Same scoped database, same two batches, no writes during measurement. Not a service SLA.
        var benchmarkReader = Reader();
        _ = await Observe(benchmarkReader);
        var single = new double[20];
        var bracketed = new double[20];
        for (var i = 0; i < single.Length; i++)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var once = await Observe(benchmarkReader);
            single[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = System.Diagnostics.Stopwatch.GetTimestamp();
            var left = await Observe(benchmarkReader);
            var right = await Observe(benchmarkReader);
            var same = FillJournalReceipt.SameEvidence(left, right);
            bracketed[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            same.Should().BeTrue();
            FillJournalReceipt.SameEvidence(once, left).Should().BeTrue();
        }
        Array.Sort(single);
        Array.Sort(bracketed);
        _receiptOutput.WriteLine($"Receipt reads (20 pairs, two batches): single median {(single[9] + single[10]) / 2:F3}ms p95 {single[18]:F3}ms; bracketed median {(bracketed[9] + bracketed[10]) / 2:F3}ms p95 {bracketed[18]:F3}ms");

        // A real correction must not resurrect the original uncorrected receipt even if
        // the exact cash economics are later restored. Restart and replay each correction.
        LedgerJournalEntryWrite Reverse(LedgerJournalEntryWrite source)
        {
            var reversal = LedgerJournalReversal.Reverse(source.Entry, Guid.NewGuid(),
                source.Entry.Timestamp.AddDays(1), "Synthetic correction");
            return new LedgerJournalEntryWrite(reversal, book, period.PeriodId,
                SourceEventId: Guid.NewGuid(), SourceJournalEntryId: source.Entry.JournalEntryId,
                PostingKind: LedgerPostingKindDto.Adjustment, LedgerBookId: book);
        }
        var inverse = Reverse(secondFee);
        await database.RestartJournalStore().AppendAsync(inverse);
        await database.RestartJournalStore().AppendAsync(inverse);
        (await Cash(Reader())).Should().Be(-732m);
        var corrected = await Observe(Reader());
        corrected.Should().ContainSingle().Which.BatchId.Should().Be(first.MutationBatchId);
        FillJournalReceipt.SameEvidence(completed, corrected).Should().BeFalse();

        var rebook = Reverse(inverse);
        await database.RestartJournalStore().AppendAsync(rebook);
        await database.RestartJournalStore().AppendAsync(rebook);
        (await Cash(Reader())).Should().Be(-733.50m);
        FillJournalReceipt.SameEvidence(corrected, await Observe(Reader())).Should().BeTrue();
        (await Observe(Reader("tenant-other"))).Should().BeEmpty();
    }

    private sealed class ReceiptTenant(string tenant) : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => tenant;
    }
}
