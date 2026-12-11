using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Meridian.Connectivity.Fix.Tests.FixTestMessages;

namespace Meridian.Connectivity.Fix.Tests;

public sealed class FixDropCopyJournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "meridian-fix-journal", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Restart_ReplaysJournalIntoAnIdenticalBook()
    {
        var options = Options(_dir);
        using (var engine = new FixDropCopyEngine(options, NullLogger.Instance))
        {
            engine.OnApplicationMessage(Trade("E1", seq: 2));
            engine.OnApplicationMessage(Trade("E2", orderId: "ORD-2", seq: 3));
            engine.OnApplicationMessage(Bust("E3", "E1", seq: 4));
            engine.OnApplicationMessage(Trade("E4", account: "OTHER", seq: 5)); // quarantined, still journaled
        }

        using var restarted = new FixDropCopyEngine(options, NullLogger.Instance);
        restarted.Replay().Should().Be(4);

        restarted.Book.GetFills(null, null).Select(f => f.FillId).Should().Equal("E2");
        restarted.Book.GetCounts().Quarantined.Should().Be(1);
        // A resend after restart is absorbed, not double counted.
        restarted.OnApplicationMessage(Trade("E2", orderId: "ORD-2", seq: 3));
        restarted.Book.GetFills(null, null).Should().ContainSingle();
    }

    [Fact]
    public void TornTail_IsDiscardedAndNextAppendStartsOnACleanLine()
    {
        var options = Options(_dir);
        using (var engine = new FixDropCopyEngine(options, NullLogger.Instance))
            engine.OnApplicationMessage(Trade("E1"));
        var path = Path.Combine(_dir, "journal", "execution-reports.jsonl");
        File.AppendAllText(path, "{\"receivedAtUtc\":\"2026-03-02T14:30:01+00:00\",\"raw\":\"8=FIX.4", Encoding.UTF8);

        using (var engine = new FixDropCopyEngine(options, NullLogger.Instance))
        {
            engine.Replay().Should().Be(1);
            engine.BuildStatus(FixDropCopySessionState.Stopped, null, null, null, null).JournalTornTailDiscarded.Should().BeTrue();
            engine.OnApplicationMessage(Trade("E2", orderId: "ORD-2", seq: 3));
        }

        using var again = new FixDropCopyEngine(options, NullLogger.Instance);
        again.Replay().Should().Be(2);
        again.Book.GetFills(null, null).Should().HaveCount(2);
    }

    [Fact]
    public void CorruptLineInsideJournal_FailsClosed()
    {
        var options = Options(_dir);
        using (var engine = new FixDropCopyEngine(options, NullLogger.Instance))
            engine.OnApplicationMessage(Trade("E1"));
        var path = Path.Combine(_dir, "journal", "execution-reports.jsonl");
        var good = File.ReadAllText(path);
        File.WriteAllText(path, "not json\n" + good);

        using var restarted = new FixDropCopyEngine(options, NullLogger.Instance);
        restarted.Invoking(e => e.Replay()).Should().Throw<InvalidDataException>();
        restarted.Fault.Should().NotBeNull();
        restarted.Invoking(e => e.OnApplicationMessage(Trade("E2"))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void JournalRetainsTheRawMessageVerbatim()
    {
        var options = Options(_dir);
        var trade = Trade("E1");
        using (var engine = new FixDropCopyEngine(options, NullLogger.Instance))
            engine.OnApplicationMessage(trade);

        var entries = new FixDropCopyJournal(Path.Combine(_dir, "journal", "execution-reports.jsonl")).ReadAll(out var torn);
        torn.Should().BeFalse();
        entries.Single().Raw.Should().Be(trade.ConstructString());
    }

    public void Dispose()
    {
        try
        { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }
}
