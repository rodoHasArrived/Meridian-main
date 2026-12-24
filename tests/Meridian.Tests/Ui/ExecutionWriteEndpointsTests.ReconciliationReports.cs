using System.Net;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class ExecutionWriteEndpointsTests
{
    [Fact]
    public async Task ReconciliationReports_AreReadableOnlyWithinTheAccountScope()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ReconciliationReports_AreReadableOnlyWithinTheAccountScope));
        var owned = Guid.Parse("7f3b1f6e-93a5-4a5e-8b13-0f1b4f7a5c01");
        var foreign = Guid.Parse("7f3b1f6e-93a5-4a5e-8b13-0f1b4f7a5c02");
        var store = new JsonlReconciliationReportStore(artifacts.RootPath);
        foreach (var account in new[] { owned.ToString("D"), foreign.ToString("D"), "broker-account" })
        {
            await store.AppendAsync(new ReconciliationReport(account, "synthetic", [], ["XYZ"], [], [], DateTimeOffset.UtcNow)
            {
                AccountingBreaks = [new(BrokerAccountingBreakCategory.AmountMismatch, "Quantity:XYZ", 1m, 0.5m)]
            });
        }
        static string Path(object account) => UiApiRoutes.ExecutionAccountReconciliationReports
            .Replace("{accountId}", account.ToString(), StringComparison.Ordinal);
        void Register(IServiceCollection services)
        {
            RegisterFundAccountScope(services, owned, isAllowed: true);
            services.AddSingleton<IReconciliationReportStore>(store);
        }

        await using var reader = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewTrades);
        var client = reader.GetTestClient();
        var allowed = await client.GetAsync(Path(owned));
        var history = await ReadAsync<ReconciliationReportHistory>(allowed);

        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        history.Reports.Should().ContainSingle().Which.AccountId.Should().Be(owned.ToString("D"));
        history.Reports[0].AccountingBreaks.Should().ContainSingle(item => item.Reference == "Quantity:XYZ" && item.LocalAmount == 1m);
        (await client.GetAsync(Path(foreign))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(Path("broker-account"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(Path(owned) + "?limit=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await using var administrator = await CreateAppAsync(Register,
            currentUserPermissions: UserPermission.ViewTrades | UserPermission.AdminMaintenance);
        (await administrator.GetTestClient().GetAsync(Path("broker-account"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
