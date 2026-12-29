using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Ui;

[Collection("Sequential")]
public sealed class BrokerFillLedgerPostingHostTests
{
    private const string Account = "44444444-4444-4444-4444-444444444444";

    [Theory]
    [InlineData("alpaca", true, true)]
    [InlineData("alpaca", true, true, "Postgres")]
    [InlineData("alpaca", false, false)]
    [InlineData("alpaca", false, true, "Postgres")]
    [InlineData("paper", true, false)]
    public async Task UiServer_ComposesTheLotBookForABrokerWhoseLotsHaveASource(string gateway, bool declared, bool composed, string store = "File")
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "broker-fill-host", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "appsettings.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
        {
            DataRoot = Path.Combine(root, "data"),
            DataSource = "Synthetic",
            Backfill = new { Enabled = false },
            Execution = new
            {
                Brokerage = new { Gateway = gateway, LiveExecutionEnabled = gateway != "paper" },
                TradeFillLedgerPosting = new
                {
                    Enabled = true,
                    Store = store,
                    AggregateId = "11111111-1111-1111-1111-111111111111",
                    PeriodId = "22222222-2222-2222-2222-222222222222",
                    LedgerBookId = "33333333-3333-3333-3333-333333333333",
                    ExpectedPeriodVersion = 0,
                    BrokerLots = declared
                        ? new
                        {
                            Accounts = new[]
                            {
                                new
                                {
                                    FinancialAccountId = Account,
                                    AsOf = "2026-12-01T00:00:00-05:00",
                                    Lots = new[] { new { Symbol = "AAPL", AcquiredAt = "2026-03-02T15:00:00Z", Quantity = 100, CostBasis = 21050.00m } }
                                }
                            }
                        }
                        : null
                }
            }
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        var names = new[] { "MERIDIAN_USE_INMEMORY_GOVERNANCE", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "MERIDIAN_LEDGER_CONNECTION_STRING" };
        var previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(names[0], "true");
            Environment.SetEnvironmentVariable(names[1], Environments.Development);
            Environment.SetEnvironmentVariable(names[2], Environments.Development);
            // The host is composed but not started, so nothing connects to this database.
            if (store == "Postgres")
                Environment.SetEnvironmentVariable(names[3], "Host=127.0.0.1;Port=1;Database=synthetic;Username=synthetic");
            await using var server = new UiServer(configPath, port: 0);
            var app = (WebApplication)typeof(UiServer).GetField("_app", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;

            var source = app.Services.GetService<ITradeFillLotEvidenceSource>();
            typeof(LedgerPostingConsumer).GetField("_lotEvidence", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(app.Services.GetRequiredService<LedgerPostingConsumer>()).Should().BeSameAs(source);
            if (!composed)
            {
                source.Should().BeNull();
                return;
            }

            // Reconciliation reads the same lots, for the ledger book they post to.
            var holdings = app.Services.GetRequiredService<IBrokerLotHoldingsSource>();
            holdings.Should().BeSameAs(source);
            // A ledger with books can also supply an account's opening lots; the file ledger cannot.
            source.Should().BeOfType<BrokerFillLotBook>().Which.LedgerOpeningSource.Should().Match(
                opening => (opening != null) == (store == "Postgres"));
            if (!declared)
                return;
            (await holdings.DeclaredAsOfAsync(Guid.Parse("33333333-3333-3333-3333-333333333333"), Account)).Should().NotBeNull();

            // The Postgres ledger refuses broker fills that carry no fund, entity and currency.
            source.Should().BeOfType<BrokerFillLotBook>().Which.LedgerScopeSource.Should().Match(
                scope => (scope != null) == (store == "Postgres"));

            // It also refuses a background caller that names no tenant.
            (typeof(LedgerPostingConsumer).GetField("_ownerTenant", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(app.Services.GetRequiredService<LedgerPostingConsumer>()) != null).Should().Be(store == "Postgres");
            if (store == "Postgres")
            {
                typeof(PaperFinancingPostingService).GetField("_ownerTenant", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(app.Services.GetRequiredService<PaperFinancingPostingService>()).Should().NotBeNull();
            }

            // Without the merge records a merged duplicate would hold every fill in the account.
            typeof(BrokerFillLotBook).GetField("_redirects", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(source).Should().NotBeNull();

            // Reaching the declaration's cutoff proves the account and instant bound from configuration.
            var covered = new TradeExecutedEvent(Guid.NewGuid(), "order", "AAPL", OrderSide.Sell, 1m, 200m, 0m, 0m, 0m,
                DateTimeOffset.Parse("2026-12-01T04:59:59Z", System.Globalization.CultureInfo.InvariantCulture), Account);
            await source.Should().BeOfType<BrokerFillLotBook>().Subject
                .Invoking(book => book.ResolveAsync(covered, Guid.NewGuid()))
                .Should().ThrowAsync<InvalidDataException>().WithMessage("*at or before the account's lot declaration*");
        }
        finally
        {
            foreach (var name in names)
                Environment.SetEnvironmentVariable(name, previous[name]);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
