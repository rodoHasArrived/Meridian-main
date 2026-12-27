using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Serialization;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed class PaperSessionCostRatesTests
{
    private static readonly PaperTradingCostOptions BrokerSchedule = new()
    {
        CommissionKind = PaperCommissionKind.BasisPointsOfNotional,
        CommissionRate = 2m,
        CommissionMinimum = 0.5m,
        CommissionMaximum = 25m,
        FeePerOrder = 0.02m,
        FeeBasisPoints = 0.3m,
        SlippageBasisPoints = 4m,
    };

    [Fact]
    public async Task NewSession_RecordsTheHostsCostRatesAndKeepsThemAcrossARestartWithChangedConfig()
    {
        var path = Path.Combine(Path.GetTempPath(), "paper-cost-rates", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonlFilePaperSessionStore(path, NullLogger<JsonlFilePaperSessionStore>.Instance);
            string sessionId;
            await using (var service = new PaperSessionPersistenceService(
                NullLogger<PaperSessionPersistenceService>.Instance, store, costOptions: BrokerSchedule))
            {
                var summary = await service.CreateSessionAsync(new("cost-rates", "Cost rates", 25_000m));
                sessionId = summary.SessionId;

                summary.CostModelVersion.Should().Be(PaperTradingCostModel.CostModelVersion);
                summary.CostRates.Should().Be(new PaperCostRates("BasisPointsOfNotional", 2m, 0.5m, 25m, 0.02m, 0.3m, 4m));
            }

            // The host's schedule changes; the session keeps the rates its fills were charged at.
            await using var restarted = new PaperSessionPersistenceService(
                NullLogger<PaperSessionPersistenceService>.Instance, store,
                costOptions: new PaperTradingCostOptions { SlippageBasisPoints = 10m });
            await restarted.InitialiseAsync();

            restarted.GetSessions().Single(session => session.SessionId == sessionId).CostRates
                .Should().Be(PaperCostRates.From(BrokerSchedule));
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task WithoutConfiguredOptions_TheSessionRecordsTheDefaultsTheCostModelCharges()
    {
        await using var service = new PaperSessionPersistenceService(NullLogger<PaperSessionPersistenceService>.Instance);

        var summary = await service.CreateSessionAsync(new("defaults", null));

        summary.CostRates.Should().Be(new PaperCostRates("PerShare", 0.005m, 1m, null, 0m, 0m, 0m));
    }

    [Fact]
    public void SessionsSavedBeforeRatesWereRecorded_LoadWithUnknownRates_AndWriteNoRatesKey()
    {
        const string legacy = """
            {"sessionId":"PAPER-20261101-abcd1234","strategyId":"legacy","strategyName":null,"initialCash":100000,
             "createdAt":"2026-11-01T09:00:00+00:00","closedAt":null,"isActive":true,"symbols":[],
             "matchingModelVersion":"paper-match/1","costModelVersion":"paper-cost/1"}
            """;

        var record = JsonSerializer.Deserialize(legacy, ExecutionJsonContext.Default.PersistedSessionRecord)!;
        record.CostModelVersion.Should().Be("paper-cost/1");

        record.CostRates.Should().BeNull("an old session's rates are unknown, not today's configuration");
        JsonSerializer.Serialize(record, ExecutionJsonContext.Default.PersistedSessionRecord)
            .Should().NotContain("costRates");
    }
}
