using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class TradingBrokerageRecoveryEndpointTests
{
    [Fact]
    public async Task DecisionStudy_EconomicsRequiresRolloutGrantAndExplicitLink()
    {
        var input = new { economics = new { assumedSettledCash = 50 } };
        foreach (var enabled in new[] { true, false })
        {
            await using var h = await Harness.CreateAsync(study: true, economics: enabled);
            var response = await h.App.GetTestClient().PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
                new { fundAccountId = h.AccountId, assumptions = input, refresh = true });
            Assert.Equal(enabled ? HttpStatusCode.Conflict : HttpStatusCode.ServiceUnavailable, response.StatusCode);
            h.AssertNoBrokerIo();
        }
        await using var denied = await Harness.CreateAsync(study: true, economics: true, hasAccountGrant: false);
        var forbidden = await denied.App.GetTestClient().PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = denied.AccountId, assumptions = new { receiptId = Guid.NewGuid() } });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        denied.AssertNoBrokerIo();
    }

    [Fact]
    public async Task DecisionStudy_EconomicRefreshRetainsPrivateReceiptAndRelinkRevokesIt()
    {
        await using var h = await Harness.CreateAsync(study: true, linkedProvider: "robinhood", economics: true);
        var links = h.App.Services.GetRequiredService<BrokeragePortfolioSyncService>();
        var request = new BrokerageAccountLinkRequestDto("robinhood", LinkedExternalAccount);
        Assert.NotNull(await links.LinkAccountAsync(h.AccountId, request));
        using var client = h.App.GetTestClient();
        var input = new
        {
            economics = new
            {
                assumedSettledCash = 20000,
                credit = new
                {
                    principal = 1000,
                    quarterlyCoupon = 0.05m,
                    cashFraction = 0.5m,
                    cashFloor = 100,
                    firstNetFlow = -100,
                    secondNetFlow = 10,
                    offeredFee = 5
                }
            }
        };
        var response = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = h.AccountId, assumptions = input, refresh = true });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var portfolio = body.GetProperty("portfolio");
        Assert.Equal(10000, portfolio.GetProperty("usableCash").GetDecimal());
        Assert.Equal(4, portfolio.GetProperty("economics").GetProperty("amendments").GetArrayLength());
        Assert.False(body.TryGetProperty("review", out _));
        var read = new { fundAccountId = h.AccountId, assumptions = new { receiptId = body.GetProperty("receiptId").GetGuid() } };
        var reopened = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy, read);
        var saved = await reopened.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(saved.GetProperty("historical").GetBoolean());
        Assert.Equal(portfolio.GetRawText(), saved.GetProperty("portfolio").GetRawText());
        Assert.NotNull(await links.LinkAccountAsync(h.AccountId, request));
        var revoked = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy, read);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        h.AssertNoOrderMutation();
    }
}

public sealed class ConnectedEconomicsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-14T10:00Z");
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly BrokeragePortfolioSnapshotDto Book = new(
        new("broker", "A", "Sample", "active", "USD", Now), new(100, 50, 0, "USD"),
        [new("ABC", -5, 10, 10, -50, 0, "us_equity", Currency: "USD")], Now,
        new("broker", "A", Now, "USD", "active", BrokerageMarginRegime.RegulationT, 100, 50, 0,
            SettledCash: 80, ExcessLiquidity: 50, TradingBlocked: false), IsComplete: true);

    private static StudyPortfolio Evaluate(EconomicInputs terms, BrokeragePortfolioSnapshotDto? book = null) =>
        BrokerDecisionStudy.Build(Account, "broker", "A", book ?? Book, Now, TimeSpan.FromSeconds(30),
            new(Economics: terms), null);

    private static readonly EconomicInputs Capital = new(Capital: new(60, 40, 30, 2, 50, 25, 20, 1, 20, 0.06m, 50, 2));

    [Fact]
    public void CashIsCappedAndBrokerLimitsAndRestrictionsAreEnforced()
    {
        var p = Evaluate(Capital with { AssumedSettledCash = 5000 });
        Assert.Equal(80m, p.UsableCash);
        Assert.Null(p.Result);
        Assert.Equal(-9m, p.Economics!.Allocations![2].Incremental);
        var detail = Book.AccountSnapshot!;
        foreach (var blocked in new[]
        {
            detail with { ExcessLiquidity = 49 }, detail with { ExcessLiquidity = null },
            detail with { TradingBlocked = true }, detail with { TransfersBlocked = true },
            detail with { SettledCash = null }, detail with { Gaps = BrokerageBalanceGaps.Cash },
            detail with { SourceAttributes = new Dictionary<string,string> { ["accountBlockReported"] = "False" } }
        })
        {
            var error = Record.Exception(() => Evaluate(Capital, Book with { AccountSnapshot = blocked }));
            Assert.True(error is ArgumentException or InvalidDataException);
        }
    }

    [Fact]
    public void BrokerMarkAndQuantityDriveTransferAndMissingPermissionBlocksChallenge()
    {
        var p = Evaluate(new(Collateral: new("ABC", 21, 0, 100, 10, 0, 0, 0.06m, 2, 100, 80, 1, "")));
        var result = p.Economics!;
        Assert.Equal(50m, result.Marks!.First!.Exposure);
        Assert.Equal(110m, result.Marks.Second!.Delivery);
        Assert.True(result.Marks.FundingChanged);
        Assert.Equal(30m, result.Responses![0].Borrowed);
        Assert.NotNull(result.Responses[1].Blocker);
    }

    [Fact]
    public void RedemptionUsesLongBookAndReconcilesRemainingCosts()
    {
        var terms = new EconomicInputs(Redemption: new(110, 5, 3, 20, 0.2m, 0.25m, "sale", "facility"));
        Assert.Throws<InvalidDataException>(() => Evaluate(terms));
        var book = Book with
        {
            Balance = Book.Balance with { Equity = 150 },
            AccountSnapshot = Book.AccountSnapshot! with { Equity = 150, SettledCash = 100 },
            Positions = [Book.Positions[0] with { Quantity = 5, MarketValue = 50 }]
        };
        var rows = Evaluate(terms, book).Economics!.Redemptions!;
        Assert.Equal(4m, rows[0].RemainingCosts!.Sum());
        Assert.Equal(36m, rows[0].RemainingNav);
        Assert.Equal(50m, rows[1].RemainingLiquidAssets);
    }

    [Theory]
    [InlineData("""{"economics":{"cash":1}}""")]
    [InlineData("""{"economics":{},"short":null}""")]
    [InlineData("""{"economics":{},"economics":{}}""")]
    public void RejectsForgedBalancesAndMixedOrDuplicateInputs(string json)
        => Assert.Throws<JsonException>(() => BrokerDecisionStudy.Parse(JsonSerializer.Deserialize<JsonElement>(json)));

    [Fact]
    public async Task ProtectedReceiptsRequireSameKeysScopeActorAndLink()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var keys = new DirectoryInfo(Path.Combine(root.FullName, "keys"));
            var store = new EconomicStudyReceipts(root.FullName, DataProtectionProvider.Create(keys));
            var owner = new ReviewOwner(Account, new("tenant", "company"), "user");
            var link = new WorkstationBrokerageSyncStatusDto(Account, "broker", "A", WorkstationBrokerageSyncHealth.Healthy,
                true, false, Now, Now, null, 1, 0, 0, 0, 0, [])
            { LinkId = Guid.NewGuid() };
            var id = await store.SaveAsync(owner, link, Evaluate(Capital), default);
            var restart = new EconomicStudyReceipts(root.FullName, DataProtectionProvider.Create(keys));
            Assert.NotNull(await restart.ReadAsync(owner, link, id, default));
            Assert.Null(await restart.ReadAsync(owner with { Actor = "other" }, link, id, default));
            Assert.Null(await restart.ReadAsync(owner with { Scope = new("other", "company") }, link, id, default));
            Assert.Null(await restart.ReadAsync(owner, link with { Environment = "other" }, id, default));
            var path = Directory.GetFiles(root.FullName, "*.bin", SearchOption.AllDirectories).Single();
            await File.WriteAllBytesAsync(path, [0, 1, 2]);
            Assert.Null(await restart.ReadAsync(owner, link, id, default));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
