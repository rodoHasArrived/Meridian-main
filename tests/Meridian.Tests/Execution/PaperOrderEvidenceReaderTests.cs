using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Operations;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>Paper order evidence stays exact while the retained history is read a fixed number of times.</summary>
public sealed class PaperOrderEvidenceReaderTests
{
    private const string OrderCaseType = "paper-order-intent";
    private const string HandoffCaseType = "paper-order-fill-handoff";
    private const string RunId = "run-1";
    private const string Version = "version-sha";
    private static readonly Guid AccountId = Guid.Parse("da6b82e6-2dd9-4733-8e77-a079e25be637");

    [Fact]
    public async Task ReadForRunAsync_ManyOrders_ReadsHistoryTwiceAndKeepsHandoffsWithTheirOrder()
    {
        var records = new List<OperationalCaseHistoryRecord>();
        for (var order = 0; order < 25; order++)
        {
            records.Add(Claim($"order-{order}", RunId));
            records.Add(Handoff($"order-{order}", $"receipt-{order}-a", AccountId));
            records.Add(Handoff($"order-{order}", $"receipt-{order}-other-account", Guid.NewGuid()));
        }
        records.Add(Handoff("order-3", "receipt-3-b", AccountId));
        records.Add(Handoff("order-of-another-run", "receipt-unrelated", AccountId));
        records.Add(Claim("order-of-another-run", "run-2"));
        var history = History(records);

        var evidence = await new PaperOrderEvidenceReader(history).ReadForRunAsync(RunId, AccountId, Version, CancellationToken.None);

        evidence.Select(static item => item.OrderId).Should().Equal(Enumerable.Range(0, 25).Select(static order => $"order-{order}"));
        evidence[3].Handoffs.Select(static handoff => handoff.ReceiptSha256).Should().Equal("receipt-3-a", "receipt-3-b");
        evidence[4].Handoffs.Select(static handoff => handoff.ReceiptSha256).Should().Equal("receipt-4-a");
        await history.Received(2).ReadAsync(Arg.Any<OperationalCaseHistoryQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReadForRunAsync_RunWithoutOrders_DoesNotReadHandoffs()
    {
        var history = History([Claim("order-of-another-run", "run-2")]);

        var evidence = await new PaperOrderEvidenceReader(history).ReadForRunAsync(RunId, AccountId, Version, CancellationToken.None);

        evidence.Should().BeEmpty();
        await history.Received(1).ReadAsync(Arg.Any<OperationalCaseHistoryQuery>(), Arg.Any<CancellationToken>());
    }

    private static IOperationalCaseHistoryStore History(IReadOnlyList<OperationalCaseHistoryRecord> records)
    {
        var history = Substitute.For<IOperationalCaseHistoryStore>();
        history.ReadAsync(Arg.Any<OperationalCaseHistoryQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.Arg<OperationalCaseHistoryQuery>();
            return ValueTask.FromResult<IReadOnlyList<OperationalCaseHistoryRecord>>(records
                .Where(record => (query.CaseType is null || record.CaseType == query.CaseType) &&
                    (query.CaseId is null || record.CaseId == query.CaseId))
                .ToArray());
        });
        return history;
    }

    private static OperationalCaseHistoryRecord Claim(string orderId, string runId)
        => Record($"intent:{orderId}", OrderCaseType, "IntentClaimed", $"claim-{orderId}", new()
        {
            ["orderId"] = orderId,
            ["intentId"] = Guid.NewGuid().ToString("D"),
            ["runId"] = runId,
            ["strategyVersionSha256"] = Version,
            ["fundAccountId"] = AccountId.ToString("D")
        });

    private static OperationalCaseHistoryRecord Handoff(string orderId, string receiptHash, Guid accountId)
        => Record(orderId, HandoffCaseType, "SimulatedFillAccepted", receiptHash, new()
        {
            ["financialAccountId"] = accountId.ToString("D"),
            ["fill"] = JsonSerializer.Serialize(new TradeExecutedEvent(Guid.NewGuid(), orderId, "TESTX", OrderSide.Buy,
                1m, 100m, 0m, 0m, 0m, DateTimeOffset.UnixEpoch, accountId.ToString("D")))
        });

    private static OperationalCaseHistoryRecord Record(
        string caseId, string caseType, string eventType, string hash, Dictionary<string, string> data)
        => new()
        {
            CaseId = caseId,
            CaseType = caseType,
            HistoryEventId = $"{eventType}:{hash}",
            EventType = eventType,
            Sequence = 1,
            RecordHashSha256 = hash,
            OccurredAtUtc = DateTimeOffset.UnixEpoch,
            PersistedAtUtc = DateTimeOffset.UnixEpoch,
            ActorId = "synthetic",
            Reason = "synthetic",
            CorrelationId = caseId,
            InputHashSha256 = hash,
            Data = data
        };
}
