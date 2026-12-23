using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Xunit;

namespace Meridian.Ui.Tests.Services.PanelWorkspaces;

/// <summary>Synthetic responses only. Checks that a panel applies exactly the context it was given.</summary>
public sealed class PanelContentLoaderTests
{
    private const string BondId = "11111111-1111-4111-8111-111111111111";
    private const string AccountId = "22222222-2222-4222-8222-222222222222";
    private const string Definition = """
        {"securityId":"11111111-1111-4111-8111-111111111111","displayName":"Contoso 2031","assetClass":"Bond","typeName":"Corporate bond","currency":"USD","status":"Active",
         "issuerType":"Corporate","riskCountry":"US","version":3,"effectiveFrom":"2024-02-01T00:00:00Z","classification":{"assetFamily":"Credit"},"commonTerms":{"issuerName":"Contoso Ltd"},
         "economicTerms":{"schemaVersion":1,"couponRate":4.50,"schedule":[{"a":1},{"a":2}],"callable":false,"floor":{"capRate":null,"strike":2}},
         "identifiers":[{"kind":"Ticker","value":"OLD","isPrimary":true,"validTo":"2024-12-31T00:00:00Z"},{"kind":"Ticker","value":"CTSO","isPrimary":true}]}
        """;

    private static readonly DateOnly Today = new(2026, 1, 15);
    private static readonly PanelContextValue Bond = new() { Id = BondId, Label = "Contoso 2031" };
    private static readonly PanelContextValue Account = new() { Id = AccountId, Label = "Main" };
    private readonly Dictionary<string, (int Status, string Json)> _responses = [];
    private readonly List<string> _requests = [];

    private PanelContentLoader Loader => new((route, _) =>
    {
        _requests.Add(route);
        var match = _responses.Where(entry => route.Contains(entry.Key, StringComparison.Ordinal)).OrderByDescending(static entry => entry.Key.Length).Select(static entry => ((int, string)?)entry.Value).FirstOrDefault();
        var (status, json) = match ?? (500, string.Empty);
        return Task.FromResult(status == 200 ? ApiResponse<JsonNode>.Ok(JsonNode.Parse(json)!) : ApiResponse<JsonNode>.Fail("no", status));
    });

    private Task<PanelLoadResult> Load(string type, params (string Dimension, PanelContextValue Value)[] values)
        => Loader.LoadAsync(type, values.ToDictionary(static entry => entry.Dimension, static entry => entry.Value), null, Today);

    [Fact]
    public void EveryDesktopPanelInTheRegistry_HasALoader()
        => Loader.PanelTypes.Should().BeEquivalentTo(PanelWorkspaceCatalog.Current.Panels.Where(static panel => panel.Hosts.Contains(PanelWorkspaceCatalog.DesktopHost)).Select(static panel => panel.Id));

    [Fact]
    public async Task Terms_ListEveryRecordedTermAndNameTheirBasis()
    {
        _responses["economic-definition"] = (200, Definition);
        var content = (await Load("contract-terms", (PanelContextDimensions.Instrument, Bond))).Content!;
        content.Basis.Should().Be("Current terms");
        content.Facts.Should().Contain([new("Coupon rate", "4.50"), new("Schedule", "2 entries"), new("Callable", "No"), new("Floor: strike", "2"), new("Ticker", "CTSO")]);
        content.Facts.Should().NotContain(static fact => fact.Value == "OLD");
    }

    [Fact]
    public async Task HistoricalTerms_AskForTheEndOfThatDay_AndNeverFallBackToCurrent()
    {
        _responses["economic-definition"] = (200, Definition);
        _responses["terms-as-of"] = (404, string.Empty);
        var asOf = (PanelContextDimensions.AsOf, new PanelContextValue { Date = new(2023, 6, 30) });

        var absent = await Load("contract-terms", (PanelContextDimensions.Instrument, Bond), asOf);
        absent.Failure.Should().Be(PanelLoadFailure.None, "no terms by then is an answer, not a missing record");
        absent.Content!.Notes.Single().Should().Contain("had been recorded for this instrument by then");
        _requests.Single().Should().Contain("validAt=2023-06-30T23%3A59%3A59.999Z&knownAt=2023-06-30T23%3A59%3A59.999Z");

        _responses["terms-as-of"] = (501, string.Empty);
        (await Load("issuer-profile", (PanelContextDimensions.Instrument, Bond), asOf)).Message.Should().Contain("an as-of date cannot be applied");
        _requests.Should().NotContain(static route => route.Contains("economic-definition"));
    }

    [Fact]
    public async Task Prices_UseTheRecordsCurrentTicker_AndEndOnTheAsOfDate()
    {
        _responses["economic-definition"] = (200, Definition);
        _responses["/bars"] = (200, """{"bars":[{"start":"2025-06-27T00:00:00Z","high":101,"low":99,"close":100.5},{"start":"2025-06-30T00:00:00Z","high":103,"low":98,"close":102},{"start":"2025-07-01T00:00:00Z","high":900,"low":1,"close":900}],"totalBars":3,"filesProcessed":1,"totalFiles":1,"isPartial":false,"sources":["Synthetic"]}""");
        var content = (await Load("price-history", (PanelContextDimensions.Instrument, Bond), (PanelContextDimensions.AsOf, new() { Date = new(2025, 6, 30) }))).Content!;
        _requests[^1].Should().Contain("/CTSO/bars").And.Contain("to=2025-06-30");
        content.Facts.Should().Contain([new("Last close", "102.00"), new("High", "103.00"), new("Low", "98.00")]);
        content.Series!.Points.Should().HaveCount(2);
    }

    [Fact]
    public async Task AMissingRecord_IsReportedAsStale()
    {
        _responses["economic-definition"] = (404, string.Empty);
        var result = await Load("contract-terms", (PanelContextDimensions.Instrument, Bond));
        result.Failure.Should().Be(PanelLoadFailure.StaleIdentity);
        result.StaleKey.Should().Be($"instrument:{BondId}");
    }

    [Theory]
    [InlineData(403, PanelLoadFailure.NotAuthorized)]
    [InlineData(0, PanelLoadFailure.Offline)]
    [InlineData(503, PanelLoadFailure.Failed)]
    public async Task ARefusalOrOutage_IsNeverShownAsEmpty(int status, PanelLoadFailure failure)
    {
        _responses["/api/risk/rules"] = (status, string.Empty);
        var result = await Load("risk-controls");
        result.Failure.Should().Be(failure);
        result.Content.Should().BeNull();
    }

    [Fact]
    public async Task AnUnrecognisedAnswer_IsReported()
    {
        _responses["/api/risk/rules"] = (200, """{"unexpected":true}""");
        (await Load("risk-controls")).Failure.Should().Be(PanelLoadFailure.Failed);
    }

    [Fact]
    public async Task Balances_OnAnAsOfDate_LeaveOutWhatWasRecordedLater()
    {
        static string Point(string date, string recorded, string cash) => $$"""{"accountId":"{{AccountId}}","asOfDate":"{{date}}","recordedAtUtc":"{{recorded}}","cashBalance":"{{cash}}","securitiesMarketValue":null,"currency":"USD","source":"Synthetic"}""";
        _responses["balance-history"] = (200, $$"""{"accountId":"{{AccountId}}","asOfUtc":"2026-01-15T00:00:00Z","isTruncated":false,"points":[{{Point("2025-06-29", "2025-06-30T01:00:00Z", "10.5")}},{{Point("2025-06-30", "2025-07-02T01:00:00Z", "99")}}]}""");
        var content = (await Load("account-balances", (PanelContextDimensions.Account, Account), (PanelContextDimensions.AsOf, new() { Date = new(2025, 6, 30) }))).Content!;
        content.Table!.Rows.Single().Cells.Should().Equal("2025-06-29", "10.50 USD", "Unavailable", "Synthetic", "2025-06-30 01:00");
    }

    [Fact]
    public async Task Balances_ForAnotherAccount_AreRefused()
    {
        _responses["balance-history"] = (200, $$"""{"accountId":"{{BondId}}","asOfUtc":"2026-01-15T00:00:00Z","isTruncated":false,"points":[]}""");
        (await Load("account-balances", (PanelContextDimensions.Account, Account))).Failure.Should().Be(PanelLoadFailure.Failed);
    }

    [Fact]
    public async Task Positions_WithoutASecurityMasterMatch_CannotBeSelected()
    {
        _responses["household"] = (200, $$"""
            {"providerId":"all","asOf":"2026-01-15T00:00:00Z","accounts":[{"fundAccountId":"{{AccountId}}","providerId":"alpaca","health":"Stale","syncedAt":"2026-01-12T09:30:00Z","warnings":[]}],"warnings":[],"positions":[
            {"fundAccountId":"{{AccountId}}","symbol":"CTSO","quantity":5,"marketPrice":1,"marketValue":5,"unrealizedPnl":0,"currency":"USD","security":{"securityId":"{{BondId}}","displayName":"Contoso 2031"} },
            {"fundAccountId":"{{AccountId}}","symbol":"XYZ","quantity":0.125,"marketPrice":1,"marketValue":5,"unrealizedPnl":0,"currency":"USD","security":null},
            {"fundAccountId":"{{BondId}}","symbol":"NOPE","quantity":1,"marketPrice":1,"marketValue":5,"unrealizedPnl":0,"currency":"USD","security":null}]}
            """);
        var content = (await Load("account-positions", (PanelContextDimensions.Account, Account))).Content!;
        content.Basis.Should().Be("Broker sync of 2026-01-12 09:30 UTC", "the time the answer was read is not the time of the sync");
        content.Notes.Should().ContainMatch("The Alpaca sync is stale.*");
        var rows = content.Table!.Rows;
        rows.Select(static row => row.Cells[1]).Should().Equal("5", "0.125");
        rows[0].Selection!.Value.Id.Should().Be(BondId);
        rows[1].Selection.Should().BeNull();
    }

    [Theory]
    [InlineData("TermsAmended", "Terms amended")]
    [InlineData("couponRate", "Coupon rate")]
    [InlineData("ISINCode", "ISIN code")]
    [InlineData("in_review", "In review")]
    public void Names_ReadAsWords(string value, string expected) => PanelContentLoader.Humanize(value).Should().Be(expected);
}
