using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The paper fill store keeps a session's verified fills between appends. These tests hold it to the
/// durable files: any change it did not write itself must be seen and verified by the next append.
/// </summary>
public sealed class PaperSessionFillIndexTests : IDisposable
{
    private const string Session = "session-1";
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-fill-index-").FullName;

    private string ClaimsPath => Path.Combine(_root, Session, "fills.jsonl");
    private string AcknowledgementsPath => Path.Combine(_root, Session, "fills.applied.jsonl");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task RepeatedFill_IsRecognizedWithItsAcknowledgementAndAfterRestart()
    {
        var store = Store();
        var fill = Fill(1);

        (await store.TryAppendFillAsync(Session, fill)).Status.Should().Be(PaperSessionFillAppendStatus.Added);
        (await store.TryAppendFillAsync(Session, fill)).Status.Should().Be(PaperSessionFillAppendStatus.ExistingSame);
        await store.MarkFillAppliedAsync(Session, fill.FillId, fill.CanonicalHash);
        await store.MarkFillAppliedAsync(Session, fill.FillId, fill.CanonicalHash);

        foreach (var reader in new[] { store, Store() })
        {
            (await reader.TryAppendFillAsync(Session, fill)).Status.Should().Be(PaperSessionFillAppendStatus.ExistingSame);
            await reader.MarkFillAppliedAsync(Session, fill.FillId, fill.CanonicalHash);
        }
        File.ReadAllLines(ClaimsPath).Should().ContainSingle();
        File.ReadAllLines(AcknowledgementsPath).Should().ContainSingle();
        (await store.LoadFillRecordsAsync(Session)).Should().ContainSingle().Which.IsApplied.Should().BeTrue();
    }

    [Fact]
    public async Task FillWrittenByAnotherStoreInstance_IsSeenByTheNextAppend()
    {
        var first = Store();
        var second = Store();
        await first.TryAppendFillAsync(Session, Fill(1));
        await second.TryAppendFillAsync(Session, Fill(2));
        await second.MarkFillAppliedAsync(Session, Fill(2).FillId, Fill(2).CanonicalHash);

        var repeated = await first.TryAppendFillAsync(Session, Fill(2));

        repeated.Status.Should().Be(PaperSessionFillAppendStatus.ExistingSame);
        await first.MarkFillAppliedAsync(Session, Fill(2).FillId, Fill(2).CanonicalHash);
        File.ReadAllLines(AcknowledgementsPath).Should().ContainSingle("the other instance already acknowledged it");
        (await first.LoadFillRecordsAsync(Session)).Should().HaveCount(2);
    }

    [Fact]
    public async Task ClaimsChangedOutsideTheStore_AreVerifiedBeforeTheNextAppend()
    {
        var store = Store();
        await store.TryAppendFillAsync(Session, Fill(1));
        await store.TryAppendFillAsync(Session, Fill(2));
        var retained = await File.ReadAllTextAsync(ClaimsPath);
        var writtenAt = File.GetLastWriteTimeUtc(ClaimsPath);
        // Same length and write time: only the bytes give the edit away.
        await File.WriteAllTextAsync(ClaimsPath, retained.Replace("\"SYN\"", "\"SYX\"", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(ClaimsPath, writtenAt);

        var append = () => store.TryAppendFillAsync(Session, Fill(3));

        await append.Should().ThrowAsync<InvalidDataException>();
        await append.Should().ThrowAsync<InvalidDataException>("a rejected log must not become the verified state");
        File.ReadAllText(ClaimsPath).Should().NotContain(Fill(3).FillId.ToString("D"));
    }

    [Fact]
    public async Task AppendAfterUnterminatedRecord_KeepsBothFills()
    {
        var store = Store();
        await store.TryAppendFillAsync(Session, Fill(1));
        var whole = await File.ReadAllTextAsync(ClaimsPath);
        // A valid record without its line ending: the next append must not run into it.
        await File.WriteAllTextAsync(ClaimsPath, whole.TrimEnd('\r', '\n'));

        await store.TryAppendFillAsync(Session, Fill(2));
        (await store.TryAppendFillAsync(Session, Fill(2))).Status.Should().Be(PaperSessionFillAppendStatus.ExistingSame);

        (await Store().LoadFillRecordsAsync(Session)).Select(record => record.FillId)
            .Should().Equal(Fill(1).FillId, Fill(2).FillId);
        File.ReadAllLines(ClaimsPath).Should().HaveCount(2);
    }

    private JsonlFilePaperSessionStore Store() => new(_root, NullLogger<JsonlFilePaperSessionStore>.Instance);

    private static PaperSessionFillRecord Fill(int number) => PaperSessionFillRecord.CreateCanonical(new ExecutionReport
    {
        OrderId = $"order-{number}",
        ReportType = ExecutionReportType.Fill,
        Symbol = "SYN",
        Side = OrderSide.Buy,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = 1m,
        FilledQuantity = 1m,
        FillPrice = 100m + number,
        Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(number)
    });
}
