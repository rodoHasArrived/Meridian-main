using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>The board against the shipped host's own services, so a source that cannot be built there is noticed.</summary>
[Trait("Category", "Integration")]
public sealed class AutomationBoardHostTests(EndpointTestFixture fixture) : IClassFixture<EndpointTestFixture>
{
    [Fact]
    public async Task EverySourceIsNamedAndTheHostsOwnStoresCanBeRead()
    {
        using var client = fixture.CreatePermittedClient(UserPermission.AdminMaintenance, UserPermission.ViewHistoricalData, UserPermission.ViewReporting,
            UserPermission.ViewSecurityMaster, UserPermission.ViewStrategies, UserPermission.ViewTrades, UserPermission.ViewLedgerReports);
        var board = await client.GetFromJsonAsync<AutomationBoardDto>("/api/diagnostics/automation", new JsonSerializerOptions(JsonSerializerDefaults.Web));

        board!.Sources.Select(source => source.Id).Should().Equal("backfills", "reports", "statements", "maintenance", "recurring-journals",
            "monthly-journals", "valuations", "bond-studies", "discovery", "provider-ledger");
        board.Sources.Should().NotContain(source => source.State == AutomationSourceStateDto.NotPermitted);
        // Recurring journals need an administrator to set up their store first, so a new host reports them as unread.
        board.Sources.Where(source => source.State == AutomationSourceStateDto.Unavailable).Select(source => source.Id)
            .Should().BeSubsetOf(["recurring-journals", "bond-studies"]);
        board.Sources.Where(source => source.State == AutomationSourceStateDto.Unavailable).Should().OnlyContain(source => source.ScheduleCount == null && source.Detail != null);
    }
}
