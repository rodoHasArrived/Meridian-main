using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Events;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Execution.Enhancements;

public sealed partial class EventDrivenDecouplingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedAcknowledgement_SurvivesCompactionAndSnapshotOnlyAcceptance(bool snapshotOnly)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-receipt-tests", Guid.NewGuid().ToString("N"));
        var account = Guid.NewGuid();
        var view = new TradeFillAcknowledgementView();
        var options = new TradeFillPostingStoreOptions(root, TestPostingContext) { CompactionRecordThreshold = 1 };
        var evt = MakeBuyEvent("ABC") with
        {
            FinancialAccountId = account.ToString("D"),
            Commission = 1.5m,
            RunId = "run",
            StrategyId = "strategy",
            AccountingRunId = "run"
        };
        evt = evt with
        {
            Origin = new("local-paper:gateway", evt.OrderId, Guid.NewGuid(), account,
            "run", "strategy", null, Sha256Digest.ComputeUtf8("synthetic-report"), 1.5m, 0m)
        };
        var journal = Guid.NewGuid();
        try
        {
            (await view.ReadAsync(account, TestPostingContext.LedgerBookId, [evt.FillId])).Should().BeNull();
            Directory.Exists(root).Should().BeFalse();
            await using (var writer = new WalTradeFillPostingStore(snapshotOnly
                ? options with { WalAppendOverride = (_, _, _) => throw new IOException("synthetic WAL unavailable") }
                : options, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view })
            {
                await writer.AcceptAsync(evt);
                var current = await view.ReadAsync(account, TestPostingContext.LedgerBookId, [evt.FillId]);
                current!.Pending.Should().ContainSingle().Which.TradeEvent.Origin!.ReportedCommission.Should().Be(1.5m);
                current.Acknowledged.Should().BeEmpty();
                await writer.MarkPostedWithEvidenceAsync(evt.FillId, [new(journal, "execution.trade-commission", "synthetic-key")]);
                (await view.ReadAsync(account, TestPostingContext.LedgerBookId, [evt.FillId]))!.Pending.Should().BeEmpty();
            }
            (await view.ReadAsync(account, TestPostingContext.LedgerBookId, [evt.FillId])).Should().BeNull();
            await using var reopened = new WalTradeFillPostingStore(options, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view };
            (await reopened.LoadPendingAsync()).Should().BeEmpty();
            var evidence = await view.ReadAsync(account, TestPostingContext.LedgerBookId, [evt.FillId]);
            var ack = evidence!.Acknowledged.Should().ContainSingle().Which;
            ack.Origin.Should().Be(evt.Origin);
            ack.Components.Should().ContainSingle().Which.JournalId.Should().Be(journal);
            ack.Origin.ReportedCommission.Should().Be(1.50m);
            (await view.ReadAsync(Guid.NewGuid(), TestPostingContext.LedgerBookId, [evt.FillId]))!.Acknowledged.Should().BeEmpty();
            (await view.ReadAsync(account, Guid.NewGuid(), [evt.FillId])).Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ScopedAcknowledgement_LegacyPendingReplayDoesNotInventOrigin()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-receipt-tests", Guid.NewGuid().ToString("N"));
        var account = Guid.NewGuid();
        var view = new TradeFillAcknowledgementView();
        var evt = MakeBuyEvent("ABC") with
        {
            FinancialAccountId = account.ToString("D"),
            RunId = "run",
            StrategyId = "strategy",
            AccountingRunId = "run"
        };
        try
        {
            await using var writer = new WalTradeFillPostingStore(new(root, TestPostingContext),
                NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view };
            await writer.AcceptAsync(evt);
            await writer.AcceptAsync(evt with
            {
                Origin = new("local-paper:gateway", evt.OrderId, Guid.NewGuid(),
                account, "run", "strategy", null, Sha256Digest.ComputeUtf8("report"), 0m, 0m)
            });
            (await writer.LoadPendingAsync()).Should().ContainSingle().Which.TradeEvent.Origin.Should().BeNull();
            await writer.MarkPostedWithEvidenceAsync(evt.FillId, [new(Guid.NewGuid(), "trade", "key")]);
            (await view.ReadAsync(account, TestPostingContext.LedgerBookId, [evt.FillId]))!.Acknowledged.Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
    [Fact]
    public async Task ScopedAcknowledgement_WalCommitRecoversWhenAckSnapshotAndSidecarFail()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-receipt-tests", Guid.NewGuid().ToString("N"));
        var account = Guid.NewGuid();
        var view = new TradeFillAcknowledgementView();
        var evt = MakeBuyEvent("ABC") with
        {
            FinancialAccountId = account.ToString("D"),
            RunId = "run",
            StrategyId = "strategy",
            AccountingRunId = "run"
        };
        evt = evt with
        {
            Origin = new("local-paper:gateway", evt.OrderId, Guid.NewGuid(), account,
            "run", "strategy", null, Sha256Digest.ComputeUtf8("report"), 0m, 0m)
        };
        var options = new TradeFillPostingStoreOptions(root, TestPostingContext);
        var ackBlocked = false;
        var obstacle = Path.Combine(options.ScopeDirectory, $"ack-{evt.FillId:N}.json");
        try
        {
            await using (var writer = new WalTradeFillPostingStore(options with
            {
                SnapshotWriteOverride = (json, ct) => ackBlocked
                    ? throw new IOException("synthetic ACK snapshot unavailable")
                    : AtomicFileWriter.WriteAsync(options.SnapshotPath, json, ct)
            }, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view })
            {
                await writer.AcceptAsync(evt);
                Directory.CreateDirectory(obstacle);
                ackBlocked = true;
                await writer.MarkPostedWithEvidenceAsync(evt.FillId, [new(Guid.NewGuid(), "trade", "key")]);
            }
            Directory.Delete(obstacle);
            await using var reopened = new WalTradeFillPostingStore(options, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view };
            (await reopened.LoadPendingAsync()).Should().BeEmpty();
            (await view.ReadAsync(account, TestPostingContext.LedgerBookId, [evt.FillId]))!.Acknowledged
                .Should().ContainSingle().Which.Origin.Should().Be(evt.Origin);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

}
