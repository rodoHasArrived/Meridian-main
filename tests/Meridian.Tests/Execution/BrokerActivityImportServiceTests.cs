using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Tests.Execution;

public sealed class BrokerActivityImportServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-activity-tests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Time = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Restart_RereadsSameTimestampAndRetainsEachProviderIdOnce()
    {
        var first = new Source(_ => Snapshot(Cash("a", 10m)));
        await new BrokerActivityImportService(_root).ImportAsync(first, "account");
        DateTimeOffset? resumed = null;
        var second = new Source(since =>
        {
            resumed = since;
            return Snapshot(Cash("a", 10m), Cash("b", 20m));
        });

        var accepted = await new BrokerActivityImportService(_root).ImportAsync(second, "account");

        resumed.Should().Be(Time.AddTicks(-1));
        accepted.CashTransactions.Should().HaveCount(2);
        accepted.CashTransactions.Select(row => row.TransactionId).Should().BeEquivalentTo("a", "b");
        var replay = await new BrokerActivityImportService(_root).ImportAsync(second, "account");
        replay.CashTransactions.Should().HaveCount(2);
    }

    [Fact]
    public async Task CurrentSnapshot_RemainsDistinctFromVerifiedRetainedHistoryAcrossRestartAndEmptyFetch()
    {
        await new BrokerActivityImportService(_root).ImportAsync(new Source(_ => Snapshot(Cash("a", 10m))), "account");
        var current = Snapshot(Cash("b", 20m)) with { RetrievedAt = Time.AddDays(2) };

        var imported = await new BrokerActivityImportService(_root)
            .ImportWithHistoryAsync(new Source(_ => current), "account");

        imported.Current.Should().BeSameAs(current);
        imported.Current.CashTransactions.Should().ContainSingle(row => row.TransactionId == "b");
        imported.Retained.CashTransactions.Select(row => row.TransactionId).Should().BeEquivalentTo("a", "b");
        imported.Retained.RetrievedAt.Should().Be(current.RetrievedAt);

        var empty = await new BrokerActivityImportService(_root)
            .ImportWithHistoryAsync(new Source(_ => Snapshot()), "account");
        empty.Current.CashTransactions.Should().BeEmpty();
        empty.Retained.CashTransactions.Select(row => row.TransactionId).Should().BeEquivalentTo("a", "b");
    }

    [Fact]
    public async Task ImportWithHistoryAsync_EmptyAndOverlappingRescans_PreservesGapsUntilExplicitlyCovered()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var later = Window(Time.AddHours(2).ToOffset(TimeSpan.FromHours(3)), Time.AddHours(4).ToOffset(TimeSpan.FromHours(3)));
        var empty = await ImportAsync(later, timeout.Token);
        empty.Current.Coverage.Should().Be(later.Coverage);
        empty.Retained.Coverage.Should().BeNull();
        var interval = empty.CoveredIntervals.Should().ContainSingle().Which;
        interval.FromInclusive.Offset.Should().Be(TimeSpan.Zero);
        interval.UntilExclusive.Offset.Should().Be(TimeSpan.Zero);

        var earlier = Window(Time, Time.AddHours(1), Cash("included-at-start", 10m));
        var gap = await ImportAsync(earlier, timeout.Token);
        gap.CoveredIntervals.Should().Equal(
            new BrokerageActivityCoverageDto(Time, Time.AddHours(1)),
            new BrokerageActivityCoverageDto(Time.AddHours(2), Time.AddHours(4)));

        // Adjacent to the earlier window, overlapping the later one, with no new cash.
        var bridge = Window(Time.AddHours(1), Time.AddHours(3));
        await ImportAsync(bridge, timeout.Token);
        var replay = await ImportAsync(bridge, timeout.Token);
        replay.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(4)));
        replay.Current.CashTransactions.Should().BeEmpty();
        replay.Retained.CashTransactions.Should().ContainSingle(row => row.TransactionId == "included-at-start");
        replay.Retained.Coverage.Should().BeNull();

        DateTimeOffset? resumed = null;
        var restored = await new BrokerActivityImportService(_root).ImportWithHistoryAsync(new Source(since =>
        {
            resumed = since;
            return Snapshot();
        }), "account", ct: timeout.Token).WaitAsync(timeout.Token);
        resumed.Should().Be(Time.AddTicks(-1), "verified empty periods do not move the activity watermark");
        restored.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(4)));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(null, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, null, true)]
    [InlineData(true, true, false)]
    public async Task ImportWithHistoryAsync_InsufficientEvidence_CannotExtendCashCoverage(
        bool? supportsCash, bool? complete, bool declaresBounds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ImportAsync(Window(Time, Time.AddHours(1)), timeout.Token);
        var next = Window(Time.AddHours(1), Time.AddHours(2));
        var result = await ImportAsync(next with
        {
            CashTransactionsSupported = supportsCash,
            Cursor = complete.HasValue ? next.Cursor! with { IsComplete = complete.Value } : null,
            Coverage = declaresBounds ? next.Coverage : null
        }, timeout.Token);

        result.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(1)));
        var restarted = await ImportAsync(Snapshot(), timeout.Token);
        restarted.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(1)));
    }

    [Theory]
    [InlineData(0, 0, false, null)]
    [InlineData(-1, 0, false, null)]
    [InlineData(1, -1, false, null)]
    [InlineData(1, 1, false, null)]
    [InlineData(1, 1, true, null)]
    [InlineData(1, 2, true, "missing-id")]
    public async Task ImportWithHistoryAsync_InconsistentCompleteCursorWithoutWatermark_RejectsBeforeAcceptance(
        int pages, int sourceRecords, bool hasCash, string? lastId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        BrokerageCashTransactionDto[] rows = hasCash ? [Cash("a", 10m), Cash("b", 20m)] : [];
        var snapshot = Window(Time, Time.AddHours(1), rows) with
        {
            Cursor = new(lastId, null, pages, sourceRecords, true)
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(snapshot, timeout.Token));

        Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json").Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ImportWithHistoryAsync_DividendWithMultipleProjections_CountsDistinctCashIds(int sourceRecords)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cash = Cash("dividend-cash", 10m);
        var snapshot = Window(Time, Time.AddHours(1), cash, cash) with
        {
            CorporateActions = [new("dividend-event", "DIV", "XYZ", null, null, 10m)],
            Cursor = new("dividend-event", null, 1, sourceRecords, true)
        };

        var result = await ImportAsync(snapshot, timeout.Token);

        result.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(1)));
        result.Retained.CashTransactions.Should().ContainSingle().Which.Amount.Should().Be(10m);
        result.Retained.CorporateActions.Should().ContainSingle();
    }

    [Theory]
    [InlineData(BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit)]
    [InlineData(BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashWithdrawal)]
    [InlineData(BrokerageActivityCategory.Transfer, BrokerageActivitySubtype.CashTransfer)]
    [InlineData(BrokerageActivityCategory.Transfer, BrokerageActivitySubtype.AcatsCash)]
    [InlineData(BrokerageActivityCategory.Journal, BrokerageActivitySubtype.CashJournal)]
    [InlineData(BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.CashDividend)]
    [InlineData(BrokerageActivityCategory.Interest, BrokerageActivitySubtype.CreditInterest)]
    [InlineData(BrokerageActivityCategory.Fee, BrokerageActivitySubtype.Fee)]
    [InlineData(BrokerageActivityCategory.Borrow, BrokerageActivitySubtype.BorrowFee)]
    public async Task ImportWithHistoryAsync_MonetaryEventWithoutCashRow_CannotCertifyNoCashMovements(
        BrokerageActivityCategory category, BrokerageActivitySubtype subtype)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var snapshot = Window(Time, Time.AddHours(1)) with
        {
            Activities = [new("event", "synthetic", category, subtype, Time, "USD", 10m)],
            Cursor = new("event", Time, 1, 1, true)
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(snapshot, timeout.Token));

        Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task ImportWithHistoryAsync_LateUnpairedDepositCannotAdvancePastCoveredPeriod()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ImportAsync(Window(Time, Time.AddHours(1)), timeout.Token);
        var late = Snapshot() with
        {
            Activities = [new("late", "CSD", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit,
                Time, "USD", 100m)],
            Cursor = new("late", Time, 1, 1, true)
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(late, timeout.Token));
        var restarted = await ImportAsync(Window(Time, Time.AddHours(1), Cash("late", 100m)), timeout.Token);
        restarted.Retained.CashTransactions.Should().ContainSingle().Which.Amount.Should().Be(100m);
    }

    [Fact]
    public async Task ImportWithHistoryAsync_EarlierUnpairedDeposit_CannotBeHiddenByEmptyRescan()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var legacy = Snapshot() with
        {
            Activities = [new("deposit", "CSD", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit,
                Time, "USD", 100m)],
            Cursor = new("deposit", Time, 1, 1, true)
        };
        await ImportAsync(legacy, timeout.Token);

        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(Window(Time, Time.AddHours(1)), timeout.Token));

        var restarted = await ImportAsync(Snapshot(), timeout.Token);
        restarted.CoveredIntervals.Should().BeEmpty();
        restarted.Retained.Activities.Should().ContainSingle(row => row.EventId == "deposit");
    }

    [Theory]
    [InlineData("other")]
    [InlineData("ACCOUNT")]
    [InlineData("")]
    [InlineData(null)]
    public async Task ImportWithHistoryAsync_ConflictingActivityAccount_RejectsBeforeAcceptance(string? accountId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var snapshot = Window(Time, Time.AddHours(1), Cash("a", 10m)) with
        {
            Activities = [new("a", "DIV", BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.CashDividend,
                Time, "USD", 10m, "XYZ", Metadata: new Dictionary<string, string> { [BrokerageActivityMetadataKeys.AccountId] = accountId! })]
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(snapshot, timeout.Token));

        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(snapshot with { Coverage = null }, timeout.Token));
        Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task ImportWithHistoryAsync_FillOnlyInCashCapableWindow_DoesNotRequireSeparateCashMovement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var snapshot = Window(Time, Time.AddHours(1)) with
        {
            Fills = [new("trade", "order", "XYZ", OrderSide.Buy, 1m, 100m, Time)],
            Activities = [new("trade", "FILL", BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeFill,
                Time, "USD", -100m, "XYZ", Metadata: new Dictionary<string, string> { [BrokerageActivityMetadataKeys.AccountId] = "account" })],
            Cursor = new("trade", Time, 1, 1, true)
        };

        var result = await ImportAsync(snapshot, timeout.Token);

        result.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(1)));
        result.Retained.Fills.Should().ContainSingle(row => row.FillId == "trade");
        result.Retained.CashTransactions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, 1, 0)]
    [InlineData(0, null, 0)]
    [InlineData(1, 1, 1)]
    [InlineData(2, 1, 1)]
    [InlineData(0, 25, 0)]
    [InlineData(0, 1, -1)]
    [InlineData(0, 1, 1)]
    public async Task ImportWithHistoryAsync_InvalidBoundsOrOutOfWindowCash_RefusesBeforeAnyRecordWrite(
        int? fromHours, int? untilHours, int cashHours)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var snapshot = Window(fromHours.HasValue ? Time.AddHours(fromHours.Value) : default,
            untilHours.HasValue ? Time.AddHours(untilHours.Value) : default,
            Cash("outside", 10m) with { PostedAt = Time.AddHours(cashHours) });

        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(snapshot, timeout.Token));

        Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task ImportWithHistoryAsync_CompleteRescanOmitsAcceptedCash_LeavesOriginalEvidenceIntact()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ImportAsync(Window(Time, Time.AddHours(1), Cash("original", 10m)), timeout.Token);
        var rescan = Window(Time, Time.AddHours(2), Cash("new", 30m));

        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(rescan, timeout.Token));

        Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json").Should().HaveCount(2);
        var restarted = await ImportAsync(Snapshot(), timeout.Token);
        restarted.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(1)));
        restarted.Retained.CashTransactions.Should().ContainSingle(row => row.TransactionId == "original");
    }

    [Fact]
    public async Task ImportWithHistoryAsync_CancelledDuringFetch_DoesNotAcceptReturnedRowsOrCoverage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ImportAsync(Window(Time, Time.AddHours(1)), timeout.Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var source = new Source(_ =>
        {
            cancellation.Cancel();
            return Window(Time.AddHours(1), Time.AddHours(2), Cash("cancelled", 20m) with { PostedAt = Time.AddHours(1) });
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new BrokerActivityImportService(_root)
            .ImportWithHistoryAsync(source, "account", ct: cancellation.Token).WaitAsync(timeout.Token));

        var restarted = await ImportAsync(Snapshot(), timeout.Token);
        restarted.CoveredIntervals.Should().Equal(new BrokerageActivityCoverageDto(Time, Time.AddHours(1)));
        restarted.Retained.CashTransactions.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportWithHistoryAsync_LegacyCheckpoint_RestoresCashWithoutInferringCoverageFromCursor()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ImportAsync(Snapshot(Cash("legacy", 10m)), timeout.Token);
        var path = Path.Combine(Directory.GetDirectories(_root).Single(), "checkpoint.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, timeout.Token))!.AsObject();
        node.Remove("coveredIntervals");
        node.Remove("coverageChecksum");
        await File.WriteAllTextAsync(path, node.ToJsonString(), timeout.Token);

        var restarted = await ImportAsync(Snapshot() with { CashTransactionsSupported = true }, timeout.Token);

        restarted.Retained.CashTransactions.Should().ContainSingle(row => row.TransactionId == "legacy");
        restarted.CoveredIntervals.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportWithHistoryAsync_WidenedIntervalOrDeletedEarlierDeposit_RefusesBeforeProviderFetch(bool deleteDeposit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ImportAsync(Window(Time, Time.AddHours(1),
            new BrokerageCashTransactionDto("deposit", "CSD", 100m, "USD", Time),
            Cash("latest", 10m) with { PostedAt = Time.AddMinutes(20) }), timeout.Token);
        var path = Path.Combine(Directory.GetDirectories(_root).Single(), "checkpoint.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, timeout.Token))!;
        if (deleteDeposit)
            node["activityHashes"]!.AsObject().Remove("deposit").Should().BeTrue();
        else
            node["coveredIntervals"]![0]!["fromInclusive"] = Time.AddDays(-1);
        await File.WriteAllTextAsync(path, node.ToJsonString(), timeout.Token);

        var source = new Source(_ => throw new InvalidOperationException("Provider should not be called."));
        await Assert.ThrowsAsync<InvalidDataException>(() => new BrokerActivityImportService(_root)
            .ImportWithHistoryAsync(source, "account", ct: timeout.Token).WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task CrashAfterActivityAcceptance_BeforeCheckpoint_RetriesWithoutDuplicateEvidence()
    {
        var failCheckpointOnce = true;
        var source = new Source(_ =>
        {
            if (failCheckpointOnce)
            {
                failCheckpointOnce = false;
                Directory.CreateDirectory(Path.Combine(Directory.GetDirectories(_root).Single(), "checkpoint.json"));
            }
            return Snapshot(Cash("accepted-before-crash", 10m));
        });
        await Assert.ThrowsAnyAsync<IOException>(() => new BrokerActivityImportService(_root).ImportAsync(source, "account"));
        var accountDirectory = Directory.GetDirectories(_root).Single();
        Directory.GetFiles(accountDirectory, "*.json").Should().ContainSingle();
        Directory.Delete(Path.Combine(accountDirectory, "checkpoint.json"));

        var replay = await new BrokerActivityImportService(_root).ImportAsync(source, "account");

        replay.CashTransactions.Should().ContainSingle(row => row.TransactionId == "accepted-before-crash");
        Directory.GetFiles(accountDirectory, "*.json").Should().HaveCount(2);
    }

    [Fact]
    public async Task SameIdChangedEconomics_FailsWithoutAdvancingCheckpoint()
    {
        await new BrokerActivityImportService(_root).ImportAsync(new Source(_ => Snapshot(Cash("a", 10m))), "account");
        var checkpoint = Path.Combine(Directory.GetDirectories(_root).Single(), "checkpoint.json");
        var before = await File.ReadAllTextAsync(checkpoint);

        await Assert.ThrowsAsync<InvalidDataException>(() => new BrokerActivityImportService(_root)
            .ImportAsync(new Source(_ => Snapshot(Cash("a", 11m))), "account"));

        (await File.ReadAllTextAsync(checkpoint)).Should().Be(before);
    }

    [Fact]
    public async Task IncompleteFetch_RetainsEvidenceWithoutMovingResumeWatermark()
    {
        await new BrokerActivityImportService(_root).ImportAsync(new Source(_ => Snapshot(Cash("a", 10m))), "account");
        var partial = Snapshot(Cash("b", 20m) with { PostedAt = Time.AddHours(1) });
        partial = partial with { Cursor = partial.Cursor! with { IsComplete = false } };
        await new BrokerActivityImportService(_root).ImportAsync(new Source(_ => partial), "account");
        DateTimeOffset? resumed = null;
        var final = await new BrokerActivityImportService(_root).ImportAsync(new Source(since =>
        {
            resumed = since;
            return Snapshot(Cash("b", 20m) with { PostedAt = Time.AddHours(1) });
        }), "account");

        resumed.Should().Be(Time.AddTicks(-1));
        final.CashTransactions.Should().HaveCount(2);
    }

    [Fact]
    public async Task ResponseAccountMismatch_RefusesBeforeAnyActivityAcceptance()
    {
        var wrong = Snapshot(Cash("a", 10m)) with { AccountId = "other" };
        await Assert.ThrowsAsync<InvalidDataException>(() => new BrokerActivityImportService(_root)
            .ImportAsync(new Source(_ => wrong), "account"));
        Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task AcceptedEvidenceTampering_FailsClosedOnRestart()
    {
        var source = new Source(_ => Snapshot(Cash("a", 10m)));
        await new BrokerActivityImportService(_root).ImportAsync(source, "account");
        var record = Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json")
            .Single(path => Path.GetFileName(path) != "checkpoint.json");
        var json = await File.ReadAllTextAsync(record);
        await File.WriteAllTextAsync(record, json.Replace("10", "11", StringComparison.Ordinal));

        await Assert.ThrowsAsync<InvalidDataException>(() => new BrokerActivityImportService(_root).ImportAsync(source, "account"));
    }

    [Fact]
    public async Task EmptyCompleteFetch_PreservesPreviousResumeWatermark()
    {
        await new BrokerActivityImportService(_root).ImportAsync(new Source(_ => Snapshot(Cash("a", 10m))), "account");
        await new BrokerActivityImportService(_root).ImportAsync(new Source(_ => Snapshot()), "account");
        DateTimeOffset? resumed = null;
        var snapshot = await new BrokerActivityImportService(_root).ImportAsync(new Source(since =>
        {
            resumed = since;
            return Snapshot();
        }), "account");
        resumed.Should().Be(Time.AddTicks(-1));
        snapshot.CashTransactions.Should().ContainSingle();
    }

    [Fact]
    public async Task UnsupportedFutureWatermark_RefusesWithoutCheckpoint()
    {
        var impossible = Snapshot(Cash("a", 10m));
        impossible = impossible with { Cursor = impossible.Cursor! with { HighWatermark = Time.AddDays(10) } };
        await Assert.ThrowsAsync<InvalidDataException>(() => new BrokerActivityImportService(_root)
            .ImportAsync(new Source(_ => impossible), "account"));
        Directory.GetFiles(Directory.GetDirectories(_root).Single(), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task CheckpointMissingRequiredIndex_FailsClosedBeforeProviderFetch()
    {
        await new BrokerActivityImportService(_root).ImportAsync(new Source(_ => Snapshot(Cash("a", 10m))), "account");
        var path = Path.Combine(Directory.GetDirectories(_root).Single(), "checkpoint.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        node.Remove("activityHashes");
        await File.WriteAllTextAsync(path, node.ToJsonString());
        var called = false;

        await Assert.ThrowsAsync<InvalidDataException>(() => new BrokerActivityImportService(_root).ImportAsync(new Source(_ =>
        {
            called = true;
            return Snapshot();
        }), "account"));

        called.Should().BeFalse();
    }

    private Task<BrokerActivityImportResult> ImportAsync(BrokerageActivitySnapshotDto snapshot, CancellationToken ct)
        => new BrokerActivityImportService(_root)
            .ImportWithHistoryAsync(new Source(_ => snapshot), snapshot.AccountId, snapshot.Coverage?.FromInclusive, ct)
            .WaitAsync(ct);

    private static BrokerageActivitySnapshotDto Window(
        DateTimeOffset from, DateTimeOffset until, params BrokerageCashTransactionDto[] cash)
        => Snapshot(cash) with { CashTransactionsSupported = true, Coverage = new(from, until) };

    private static BrokerageCashTransactionDto Cash(string id, decimal amount) => new(id, "DIV", amount, "USD", Time, "XYZ");
    private static BrokerageActivitySnapshotDto Snapshot(params BrokerageCashTransactionDto[] cash) => new(
        "synthetic", "account", Time.AddDays(1), [], [], cash,
        Cursor: new(cash.LastOrDefault()?.TransactionId, cash.Length == 0 ? null : cash.Max(row => row.PostedAt), 1, cash.Length, true));

    private sealed class Source(Func<DateTimeOffset?, BrokerageActivitySnapshotDto> fetch) : IBrokerageActivitySync
    {
        public string ProviderId => "synthetic";
        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(fetch(since));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
