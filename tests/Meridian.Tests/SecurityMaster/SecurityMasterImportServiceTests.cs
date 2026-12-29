using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityMasterImportServiceTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ImportAsync_DuringUnrelatedCreationAndResolution_ReportsOnlyIdsOpenedByAcceptedRows(
        bool colliding, int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var firstSecurityId = Guid.NewGuid();
        var secondSecurityId = Guid.NewGuid();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        // Post-commit conflict recording reads the effective durable row, so model the
        // store's write/read lifecycle instead of returning an unpersisted prepared candidate.
        var persisted = new ConcurrentDictionary<Guid, SecurityProjectionRecord>();
        store.UpsertProjectionAsync(Arg.Any<SecurityProjectionRecord>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var projection = call.Arg<SecurityProjectionRecord>();
                if (projection.SecurityId == secondSecurityId)
                {
                    paused.SetResult();
                    return PersistAfterResumeAsync(projection);
                }

                persisted[projection.SecurityId] = projection;
                return Task.CompletedTask;
            });
        store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<SecurityProjectionRecord?>(persisted.TryGetValue(call.Arg<Guid>(), out var projection)
                ? projection
                : null));
        async Task PersistAfterResumeAsync(SecurityProjectionRecord projection)
        {
            await resume.Task.WaitAsync(ct);
            persisted[projection.SecurityId] = projection;
        }

        store.FindIdentifierCandidatesAsync(
                Arg.Any<IReadOnlyList<SecurityIdentifierDto>>(),
                Arg.Any<IReadOnlyCollection<Guid>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => persisted.Values.Where(row =>
                !call.ArgAt<IReadOnlyCollection<Guid>>(1).Contains(row.SecurityId)).ToArray());
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(_ => persisted.Values.ToArray());
        var conflictService = new SecurityMasterConflictService(store, NullLogger<SecurityMasterConflictService>.Instance);

        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        using var securityMasterService = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            rebuilder,
            new SecurityMasterOptions
            {
                SnapshotIntervalVersions = 50
            },
            NullLogger<SecurityMasterService>.Instance,
            conflictService);

        var importService = new SecurityMasterImportService(
            securityMasterService,
            new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance,
            conflictService);

        const string unrelatedIsin = "US0378331005";
        await securityMasterService.CreateAsync(CreateRequest(Guid.NewGuid(), "AAA", unrelatedIsin, "other"), ct);
        await securityMasterService.CreateAsync(CreateRequest(Guid.NewGuid(), "BBB", unrelatedIsin, "other"), ct);
        var before = await conflictService.GetOpenConflictsAsync(ct);
        var original = before.Single();

        var fileContent = JsonSerializer.Serialize(new[]
        {
            CreateRequest(firstSecurityId, "IMPA", "US0000000001", "polygon"),
            CreateRequest(secondSecurityId, "IMPB", colliding ? "US0000000001" : "US5949181045", "alpaca")
        });

        var import = importService.ImportAsync(fileContent, ".json", "test.operator", ct: ct);
        await paused.Task.WaitAsync(ct);
        try
        {
            // The repair must leave the original ISIN unambiguous across all owners.
            // Meanwhile, three claims on a separate ISIN open three unrelated pairs.
            const string concurrentIsin = "US0231351067";
            var retired = Guid.Parse(original.ValueB);
            persisted[retired] = persisted[retired] with { Status = SecurityStatusDto.Inactive, EffectiveTo = DateTimeOffset.UtcNow };
            await Task.WhenAll(
                securityMasterService.CreateAsync(CreateRequest(Guid.NewGuid(), "CCC", concurrentIsin, "other"), ct),
                securityMasterService.CreateAsync(CreateRequest(Guid.NewGuid(), "DDD", concurrentIsin, "other"), ct),
                securityMasterService.CreateAsync(CreateRequest(Guid.NewGuid(), "EEE", concurrentIsin, "other"), ct),
                conflictService.ResolveAsync(new ResolveConflictRequest(original.ConflictId, "AcceptA", "other"), ct));
        }
        finally
        {
            resume.TrySetResult();
        }

        var result = await import;
        await store.Received(3).LoadAllAsync(Arg.Any<CancellationToken>()); // Initial snapshot and both refreshes.
        var after = await conflictService.GetOpenConflictsAsync(ct);
        // Three unrelated opens and one repair bias the old global delta by +2.
        (after.Count - before.Count).Should().Be(expectedCount + 2);
        var expected = after.Where(c => c.ValueA == secondSecurityId.ToString() || c.ValueB == secondSecurityId.ToString())
            .Select(c => c.ConflictId).ToArray();
        expected.Should().HaveCount(expectedCount);
        result.Imported.Should().Be(2);
        result.ConflictsDetected.Should().Be(expectedCount);
        result.Rows.Select(row => row.SecurityId!.Value).Should().Equal(firstSecurityId, secondSecurityId);
        result.Rows[0].ConflictIds.Should().BeEmpty();
        result.Rows[1].ConflictIds.Should().Equal(expected);
        importService.GetSnapshot().LastCompleted!.ConflictsDetected.Should().Be(expectedCount);

        var replay = await conflictService.RecordAndCollectConflictIdsAsync(persisted[secondSecurityId], ct);
        replay.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportAsync_WhenPostCommitRecordingFails_KeepsAcceptedRowsAndKnownIds()
    {
        var events = Substitute.For<ISecurityMasterEventStore>();
        var snapshots = Substitute.For<ISecurityMasterSnapshotStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        SecurityProjectionRecord? persisted = null;
        store.UpsertProjectionAsync(Arg.Any<SecurityProjectionRecord>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                persisted = call.Arg<SecurityProjectionRecord>();
                return Task.CompletedTask;
            });
        store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => persisted);
        var conflicts = Substitute.For<ISecurityMasterConflictService, IIdentifierConflictRecorder>();
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        ((IIdentifierConflictRecorder)conflicts)
            .RecordAndCollectConflictIdsAsync(Arg.Any<SecurityProjectionRecord>(), Arg.Any<CancellationToken>())
            .Returns(_ => ids, _ => throw new IOException("conflict store unavailable"));
        using var writer = new SecurityMasterService(events, snapshots, store,
            new SecurityMasterAggregateRebuilder(events, snapshots), new SecurityMasterOptions(),
            NullLogger<SecurityMasterService>.Instance, conflicts);
        var importer = new SecurityMasterImportService(writer, new SecurityMasterCsvParser(),
            NullLogger<SecurityMasterImportService>.Instance);
        var input = JsonSerializer.Serialize(new[]
        {
            CreateRequest(Guid.NewGuid(), "IMPA", "US0000000001", "polygon"),
            CreateRequest(Guid.NewGuid(), "IMPB", "US5949181045", "alpaca")
        });

        var result = await importer.ImportAsync(input, ".json", "test.operator", ct: CancellationToken.None);

        result.Rows[0].ConflictIds.Should().Equal(ids);
        result.Rows[1].ConflictIds.Should().BeNull();
        result.ConflictsDetected.Should().BeNull();
        result.Errors.Should().BeEmpty();
        var completed = importer.GetSnapshot().LastCompleted!;
        (completed.Imported, completed.Skipped, completed.Failed).Should().Be((2, 0, 0));
        completed.ConflictsDetected.Should().BeNull();
    }

    private static CreateSecurityRequest CreateRequest(Guid securityId, string ticker, string isin, string provider)
        => new(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new
            {
                displayName = $"Imported {ticker}",
                currency = "USD"
            }),
            JsonSerializer.SerializeToElement(new
            {
                shareClass = "Common"
            }),
            new[]
            {
                new SecurityIdentifierDto(
                    Kind: SecurityIdentifierKind.Ticker,
                    Value: ticker,
                    IsPrimary: true,
                    ValidFrom: DateTimeOffset.UtcNow.AddDays(-1),
                    ValidTo: null,
                    Provider: provider),
                new SecurityIdentifierDto(
                    Kind: SecurityIdentifierKind.Isin,
                    Value: isin,
                    IsPrimary: false,
                    ValidFrom: DateTimeOffset.UtcNow.AddDays(-1),
                    ValidTo: null,
                    Provider: provider)
            },
            DateTimeOffset.UtcNow,
            "import-test",
            "codex",
            null,
            "bulk import");
}
