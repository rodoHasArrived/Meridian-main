using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Holds the grouped snapshot and event reads of the projection cache warm to the per-security
/// replay they replaced: same records, same order, and a command count that grows per group.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterPostgresWarmTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private static readonly DateTimeOffset From = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [SecurityMasterDatabaseFact]
    public async Task WarmSet_MatchesPerSecurityReplay()
    {
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var events = new PostgresSecurityMasterEventStore(fixture.Options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(fixture.Options);
        // Snapshot version and retained event count; a null snapshot has none.
        // The projection-only rows push the population past one group.
        (long? Snapshot, int Events)[] histories =
            [(null, 0), (null, 3), (2, 0), (2, 2), (1, 2), .. Enumerable.Repeat(((long?)null, 0), 252), (1, 2)];
        var records = histories.Select(_ => Record()).ToArray();
        await PersistAsync(store, records);
        foreach (var (record, history) in records.Zip(histories))
        {
            if (history.Snapshot is { } version)
                await snapshots.SaveAsync(new SecuritySnapshotRecord(record.SecurityId, version, From, Payload(record, version, "snapshot")));
            if (history.Events > 0)
            {
                await events.AppendAsync(record.SecurityId, 0, Enumerable.Range(1, history.Events).Select(number =>
                    new SecurityMasterEventEnvelope(null, record.SecurityId, number, "TermsAmended", From, "test", null, null,
                        Payload(record, number, "event"), JsonSerializer.SerializeToElement(new { }))).ToArray());
            }
        }

        // Stores without the batch capabilities keep the per-security replay.
        var scalarEvents = Substitute.For<ISecurityMasterEventStore>();
        scalarEvents.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => events.LoadAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        var scalarSnapshots = Substitute.For<ISecurityMasterSnapshotStore>();
        scalarSnapshots.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => snapshots.LoadAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));

        var expected = await WarmSetAsync(scalarEvents, scalarSnapshots);
        var (actual, replayReads) = await CountReplayReadsAsync(() => WarmSetAsync(events, snapshots));

        JsonSerializer.Serialize(actual).Should().Be(JsonSerializer.Serialize(expected));
        records[..5].Append(records[^1]).Select(record => actual.Single(item => item.SecurityId == record.SecurityId).DisplayName).Should().Equal(
            records[0].DisplayName, "event 3", "snapshot 2", "snapshot 2", "event 2", "event 2");
        actual.Should().HaveCount(258);
        replayReads.Should().Be(4, "two groups each read their snapshots once and their event tails once");

        Task<IReadOnlyList<SecurityProjectionRecord>> WarmSetAsync(ISecurityMasterEventStore eventStore, ISecurityMasterSnapshotStore snapshotStore)
            => new SecurityMasterProjectionService(store, new SecurityMasterProjectionCache(),
                new SecurityMasterAggregateRebuilder(eventStore, snapshotStore),
                NullLogger<SecurityMasterProjectionService>.Instance).BuildWarmSetAsync();
    }

    private static JsonElement Payload(SecurityProjectionRecord record, long version, string label)
        => JsonSerializer.SerializeToElement(record with { Version = version, DisplayName = $"{label} {version}" },
            SecurityMasterJsonContext.Default.SecurityProjectionRecord);

    private static SecurityProjectionRecord Record()
    {
        var id = Guid.NewGuid();
        var ticker = id.ToString("N").ToUpperInvariant();
        return new SecurityProjectionRecord(id, "Equity", SecurityStatusDto.Active, $"Synthetic {id:N}", "USD", "Ticker", ticker,
            JsonSerializer.SerializeToElement(new { displayName = $"Synthetic {id:N}", currency = "USD", countryOfRisk = "US" }),
            JsonSerializer.SerializeToElement(new { schemaVersion = 1, termsFormat = "flat", shareClass = "A" }),
            JsonSerializer.SerializeToElement(new { sourceSystem = "test", updatedBy = "test", asOf = From }),
            1, From, null, [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, From)], []);
    }

    private static async Task PersistAsync(PostgresSecurityMasterStore store, IEnumerable<SecurityProjectionRecord> records)
    {
        foreach (var record in records)
            await store.UpsertProjectionAsync(record);
    }

    private static async Task<(T Result, int Reads)> CountReplayReadsAsync<T>(Func<Task<T>> operation)
    {
        using var scope = new Activity("SecurityMaster.Warm").Start();
        var reads = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceId == scope.TraceId ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == scope.TraceId && activity.GetTagItem("db.query.text") is string sql
                    && (sql.Contains(".security_snapshots", StringComparison.Ordinal) || sql.Contains(".security_events", StringComparison.Ordinal)))
                    Interlocked.Increment(ref reads);
            }
        };
        ActivitySource.AddActivityListener(listener);
        var result = await operation();
        return (result, reads);
    }
}
