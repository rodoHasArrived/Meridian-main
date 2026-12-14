using System.Net;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class RobinhoodReadOnlyBrokerageSyncAdapterTests
{
    [Fact]
    public async Task Scenario_ReadOnlyAggregator_ReturnsThreeRobinhoodAccounts()
    {
        var adapter = CreateAdapter(new Dictionary<string, string>
        {
            ["/accounts"] = """
                          [
                            {
                              "providerId": "robinhood",
                              "accountId": "rh-roth",
                              "displayName": "Robinhood Roth IRA",
                              "status": "active",
                              "currency": "USD",
                              "retrievedAt": "2026-05-07T12:00:00Z",
                              "metadata": { "accountKind": "RothIra" }
                            },
                            {
                              "providerId": "robinhood",
                              "accountId": "rh-trad",
                              "displayName": "Robinhood Traditional IRA",
                              "status": "active",
                              "currency": "USD",
                              "retrievedAt": "2026-05-07T12:00:00Z",
                              "metadata": { "accountKind": "TraditionalIra" }
                            },
                            {
                              "providerId": "robinhood",
                              "accountId": "rh-taxable",
                              "displayName": "Robinhood Brokerage",
                              "status": "active",
                              "currency": "USD",
                              "retrievedAt": "2026-05-07T12:00:00Z",
                              "metadata": { "accountKind": "TaxableBrokerage" }
                            }
                          ]
                          """
        });

        var accounts = await adapter.GetAccountsAsync();

        accounts.Should().HaveCount(3);
        accounts.Select(static account => account.AccountId).Should().Contain(["rh-roth", "rh-trad", "rh-taxable"]);
    }

    [Fact]
    public async Task Scenario_ReadOnlyAggregator_ReturnsPortfolioAndActivitySnapshots()
    {
        var adapter = CreateAdapter(new Dictionary<string, string>
        {
            ["/portfolio/rh-roth"] = """
                                    {
                                      "account": {
                                        "providerId": "robinhood",
                                        "accountId": "rh-roth",
                                        "displayName": "Robinhood Roth IRA",
                                        "status": "active",
                                        "currency": "USD",
                                        "retrievedAt": "2026-05-07T12:00:00Z"
                                      },
                                      "balance": {
                                        "cash": 1200,
                                        "equity": 18200,
                                        "buyingPower": 1200,
                                        "currency": "USD"
                                      },
                                      "positions": [
                                        {
                                          "symbol": "AAPL",
                                          "quantity": 10,
                                          "averageEntryPrice": 150,
                                          "marketPrice": 170,
                                          "marketValue": 1700,
                                          "unrealizedPnl": 200,
                                          "assetClass": "equity",
                                          "description": "Apple Inc.",
                                          "currency": "USD"
                                        }
                                      ],
                                      "retrievedAt": "2026-05-07T12:00:00Z"
                                    }
                                    """,
            ["/activity/rh-roth?since="] = """
                                           {
                                             "providerId": "robinhood",
                                             "accountId": "rh-roth",
                                             "retrievedAt": "2026-05-07T12:00:00Z",
                                             "orders": [],
                                             "fills": [],
                                             "cashTransactions": [
                                               {
                                                 "transactionId": "div-1",
                                                 "transactionType": "DIV",
                                                 "amount": 12.50,
                                                 "currency": "USD",
                                                 "postedAt": "2026-05-06T12:00:00Z",
                                                 "symbol": "AAPL",
                                                 "description": "Dividend"
                                               }
                                             ],
                                             "corporateActions": [
                                               {
                                                 "eventId": "corp-div-1",
                                                 "eventType": "Dividend",
                                                 "symbol": "AAPL",
                                                 "effectiveDate": "2026-05-07",
                                                 "exDate": "2026-05-05",
                                                 "amount": 0.24,
                                                 "currency": "USD",
                                                 "description": "AAPL dividend"
                                               }
                                             ]
                                           }
                                           """
        });

        var portfolio = await adapter.GetPortfolioSnapshotAsync("rh-roth");
        var activity = await adapter.GetActivitySnapshotAsync("rh-roth");

        portfolio.Account.AccountId.Should().Be("rh-roth");
        portfolio.Balance.Equity.Should().Be(18200m);
        portfolio.Positions.Should().ContainSingle(position => position.Symbol == "AAPL");
        activity.CashTransactions.Should().ContainSingle(transaction => transaction.TransactionType == "DIV");
        activity.CorporateActions.Should().NotBeNull().And.ContainSingle(action =>
            action.EventId == "corp-div-1" &&
            action.EventType == "Dividend" &&
            action.Amount == 0.24m);
    }

    // The portfolio shape cannot carry "unknown", so a figure the bridge leaves out would arrive as
    // zero. It must be named and the snapshot must not read as complete.
    [Fact]
    public async Task Scenario_BridgeOmitsBuyingPower_SnapshotIsIncompleteAndNamesTheMissingFigure()
    {
        var adapter = CreateAdapter(new Dictionary<string, string>
        {
            ["/portfolio/rh-roth"] = """
                {
                  "account": { "providerId": "robinhood", "accountId": "rh-roth", "displayName": "Roth", "status": "active", "currency": "USD", "retrievedAt": "2026-05-07T12:00:00Z" },
                  "balance": { "cash": 0, "equity": 18200, "currency": "USD" },
                  "positions": [],
                  "retrievedAt": "2026-05-07T12:00:00Z",
                  "isComplete": true
                }
                """
        });

        var portfolio = await adapter.GetPortfolioSnapshotAsync("rh-roth");

        portfolio.IsComplete.Should().BeFalse("the bridge claimed completeness without sending buying power");
        portfolio.CompletenessIssues.Should().Equal("Broker buying power was not reported; the figure is a placeholder, not a balance.");
        portfolio.Balance.Cash.Should().Be(0m, "a cash balance of zero that was sent is a reported zero");
        portfolio.Balance.Equity.Should().Be(18200m);
    }

    // A payload with no balance has always failed the sync, which keeps the last good balance. It
    // must not be turned into a zero balance on the way through.
    [Fact]
    public async Task Scenario_BridgeOmitsTheBalance_NoZeroBalanceIsInvented()
    {
        var adapter = CreateAdapter(new Dictionary<string, string>
        {
            ["/portfolio/rh-roth"] = """
                {
                  "account": { "providerId": "robinhood", "accountId": "rh-roth", "displayName": "Roth", "status": "active", "currency": "USD", "retrievedAt": "2026-05-07T12:00:00Z" },
                  "positions": [],
                  "retrievedAt": "2026-05-07T12:00:00Z"
                }
                """
        });

        var portfolio = await adapter.GetPortfolioSnapshotAsync("rh-roth");

        portfolio.Balance.Should().BeNull("the sync refuses a portfolio without a balance; a zero one would be accepted");
    }

    [Fact]
    public async Task Scenario_BridgeOmitsSeveralFigures_EachIsNamedAfterTheBridgesOwnIssues()
    {
        var adapter = CreateAdapter(new Dictionary<string, string>
        {
            ["/portfolio/rh-roth"] = """
                {
                  "account": { "providerId": "robinhood", "accountId": "rh-roth", "displayName": "Roth", "status": "active", "currency": "USD", "retrievedAt": "2026-05-07T12:00:00Z" },
                  "balance": { "equity": 18200, "currency": "  " },
                  "positions": [],
                  "retrievedAt": "2026-05-07T12:00:00Z",
                  "completenessIssues": ["Position prices are delayed."]
                }
                """
        });

        var portfolio = await adapter.GetPortfolioSnapshotAsync("rh-roth");

        portfolio.IsComplete.Should().BeFalse();
        portfolio.CompletenessIssues.Should().Equal(
            "Position prices are delayed.",
            "Broker cash was not reported; the figure is a placeholder, not a balance.",
            "Broker buying power was not reported; the figure is a placeholder, not a balance.",
            "Broker balance currency was not reported; the figure is a placeholder, not a balance.");
    }

    [Fact]
    public async Task Scenario_BridgeSendsEveryBalanceFigure_ItsCompletenessClaimIsKept()
    {
        var adapter = CreateAdapter(new Dictionary<string, string>
        {
            ["/portfolio/rh-roth"] = """
                {
                  "account": { "providerId": "robinhood", "accountId": "rh-roth", "displayName": "Roth", "status": "active", "currency": "USD", "retrievedAt": "2026-05-07T12:00:00Z" },
                  "balance": { "cash": 1200, "equity": 18200, "buyingPower": 1200, "currency": "USD" },
                  "positions": [],
                  "retrievedAt": "2026-05-07T12:00:00Z",
                  "isComplete": true
                }
                """
        });

        var portfolio = await adapter.GetPortfolioSnapshotAsync("rh-roth");

        portfolio.IsComplete.Should().BeTrue();
        portfolio.CompletenessIssues.Should().BeNull();
    }

    [Fact]
    public async Task Scenario_MissingOAuthToken_ReadOnlyAggregatorFailsWithoutCallingEndpoint()
    {
        var adapter = CreateAdapter(
            responses: new Dictionary<string, string>(),
            accessToken: "");

        var act = async () => await adapter.GetAccountsAsync();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*ROBINHOOD_BROKERAGE_ACCESS_TOKEN*");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Scenario_ProviderFailure_LogsStatusWithoutAccountEndpointOrErrorBody(HttpStatusCode statusCode)
    {
        const string accountId = "private-brokerage-account-17";
        const string accessToken = "fixture-sensitive-bearer-token";
        var responseBody = $"Provider rejected account {accountId} using bearer {accessToken}; confidential diagnostic.";
        var logger = new RecordingLogger<RobinhoodReadOnlyBrokerageSyncAdapter>();
        var adapter = CreateAdapter(
            new Dictionary<string, string> { [$"/portfolio/{accountId}"] = responseBody },
            accessToken,
            logger,
            statusCode);

        var act = () => adapter.GetPortfolioSnapshotAsync(accountId);

        var exception = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        exception.Message.Should().Be($"Robinhood read-only sync endpoint failed with status {(int)statusCode}.");
        var log = logger.Entries.Should().ContainSingle().Which;
        log.LogLevel.Should().Be(LogLevel.Warning);
        log.Exception.Should().BeNull();
        log.Message.Should().Be($"Robinhood read-only brokerage sync failed with status {(int)statusCode}.");
        var diagnostics = log.Message + exception;
        diagnostics.Should().NotContain(accountId)
            .And.NotContain(accessToken)
            .And.NotContain(responseBody)
            .And.NotContain("aggregator.example.test")
            .And.NotContain("/portfolio/");
    }

    private static RobinhoodReadOnlyBrokerageSyncAdapter CreateAdapter(
        IReadOnlyDictionary<string, string> responses,
        string accessToken = "test-token",
        ILogger<RobinhoodReadOnlyBrokerageSyncAdapter>? logger = null,
        HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        var options = new RobinhoodReadOnlyBrokerageOptions(
            AccessToken: accessToken,
            AccountsEndpoint: "https://aggregator.example.test/accounts",
            PortfolioEndpointTemplate: "https://aggregator.example.test/portfolio/{accountId}",
            ActivityEndpointTemplate: "https://aggregator.example.test/activity/{accountId}?since={since}");
        return new RobinhoodReadOnlyBrokerageSyncAdapter(
            new FixedHttpClientFactory(new FixedResponseHandler(responses, statusCode)),
            options,
            logger ?? NullLogger<RobinhoodReadOnlyBrokerageSyncAdapter>.Instance);
    }

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("https://aggregator.example.test")
        };
    }

    private sealed class FixedResponseHandler(
        IReadOnlyDictionary<string, string> responses,
        HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request.Headers.Authorization?.Scheme.Should().Be("Bearer");
            var key = request.RequestUri?.PathAndQuery ?? string.Empty;
            if (!responses.TryGetValue(key, out var json))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json)
            });
        }
    }
}
