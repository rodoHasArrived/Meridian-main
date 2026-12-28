using System.Text.Json;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.Core.ReferenceData;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Infrastructure.Adapters.Schwab;
using Meridian.Infrastructure.Adapters.SnapTrade;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tools.FinancialConnectionCheck;

// Only constants, a validated target and local times may leave the process.
internal sealed record VerificationReceipt(string? Target, string Status, string? Scope,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt, int ExitCode);

internal static class ConnectionCheck
{
    internal static async Task<VerificationReceipt> RunAsync(string[] args, Func<string, string?> read,
        CancellationToken ct, Func<HttpMessageHandler>? transport = null)
    {
        var started = DateTimeOffset.UtcNow;
        string? target = null;
        VerificationReceipt Finish(string status, int code, string? scope = null)
            => new(target, status, scope, started, DateTimeOffset.UtcNow, code);

        if (args is not ["--read-only" or "--check-config", var name]
            || !VerificationTarget.Names.Contains(name, StringComparer.Ordinal))
            return Finish("invalid-invocation", 2);
        target = name;
        var offline = args[0] == "--check-config";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var settings = new VerificationTarget(name, read);
            string scope;
            if (settings.Provider == "ibkr")
            {
                var paper = settings.Environment == "paper";
                var options = new IBOptions("127.0.0.1", settings.Port, settings.ClientId, paper,
                    SubscribeDepth: false, TickByTick: false);
                await using var gateway = new IBBrokerageGateway(options, NullLogger<IBBrokerageGateway>.Instance);
                if (gateway.ExecutionMode != (paper ? ExecutionMode.Paper : ExecutionMode.Live))
                    return Finish("vendor-sdk-required", 2);
                if (offline)
                    return Finish("configuration-only", 0);
                await gateway.ConnectAsync(deadline.Token).ConfigureAwait(false);
                scope = await ReadTwsAsync(settings, gateway, deadline.Token).ConfigureAwait(false);
            }
            else
            {
                if (offline)
                    return Finish("configuration-only", 0);
                using var http = new VerificationTransport(settings, transport?.Invoke() ?? VerificationTransport.NewHandler());
                scope = settings.IsPlaid
                    ? await ReadPlaidAsync(settings, http, deadline.Token).ConfigureAwait(false)
                    : await ReadBrokerAsync(settings, http, deadline.Token).ConfigureAwait(false);
                Require(http.Complete);
            }

            deadline.Token.ThrowIfCancellationRequested();
            return Finish("read-verified", 0, scope);
        }
        catch (InvalidConfigurationException)
        {
            return Finish("invalid-configuration", 2);
        }
        catch (OperationCanceledException)
        {
            return Finish(ct.IsCancellationRequested ? "cancelled" : "timeout", 1);
        }
        catch (HttpRequestException)
        {
            return Finish("request-failed", 1);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException)
        {
            return Finish("unverified-response", 1);
        }
        catch (Exception)
        {
            // Even the type, message, inner exception or URL can contain private provider data.
            return Finish("verification-failed", 1);
        }
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidDataException();
    }

    internal static async Task<string> ReadTwsAsync(VerificationTarget target, IBBrokerageGateway gateway,
        CancellationToken ct)
    {
        // TWS delivers summary and position callbacks for the entire login. Require one verified
        // managed account before requesting either, and discard evidence if the session changed.
        var generation = gateway.ConnectionGeneration;
        bool MatchesSession() => gateway.IsConnected && gateway.SyncEnvironment == target.Environment
            && gateway.VerifiedDispatchAccountId == target.Account && generation == gateway.ConnectionGeneration;

        Require(MatchesSession());
        var snapshot = await gateway.GetPortfolioSnapshotAsync(target.Account, ct).ConfigureAwait(false);
        Require(MatchesSession());
        return VerifyPortfolio(target, snapshot);
    }

    private static async Task<string> ReadPlaidAsync(VerificationTarget target, VerificationTransport http,
        CancellationToken ct)
    {
        using var client = http.CreateClient("plaid");
        var plaid = new PlaidHttpClient(client);
        var credentials = new PlaidClientCredentials(target.Key, target.Secret,
            target.Environment == "production" ? PlaidEnvironmentDto.Production : PlaidEnvironmentDto.Sandbox);
        if (target.Provider == "plaid-investments")
        {
            var holdings = await plaid.ReadHoldingsAsync(credentials, target.Token, target.Item, target.Account, ct)
                .ConfigureAwait(false);
            Require(holdings.ItemId == target.Item && holdings.PlaidAccountId == target.Account);
            return "investment-holdings";
        }

        var accounts = target.Accounts.ToHashSet(StringComparer.Ordinal);
        var deposit = await plaid.VerifyDepositsAsync(credentials, target.Token, target.Item, accounts, ct)
            .ConfigureAwait(false);
        Require(deposit.Matches);
        if (target.Provider == "plaid-transactions")
        {
            // Verify a single page. Never record or advance the operator's synchronization cursor.
            var page = await plaid.SyncTransactionsAsync(credentials, target.Token, cursor: null, ct).ConfigureAwait(false);
            Require(!string.IsNullOrWhiteSpace(page.RequestId) && !string.IsNullOrWhiteSpace(page.NextCursor)
                && page.Added.Concat(page.Modified).All(row => accounts.Contains(row.PlaidAccountId))
                && page.Removed.All(row => accounts.Contains(row.PlaidAccountId))
                && !(deposit.ConsentExpiresAt <= DateTimeOffset.UtcNow));
            return "first-transaction-page";
        }

        var balances = await plaid.GetBalancesForItemAsync(credentials, target.Token, target.Item, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        Require(!(deposit.ConsentExpiresAt <= now) && balances.Count == accounts.Count
            && accounts.SetEquals(balances.Select(row => row.PlaidAccountId))
            && balances.All(row => row.AccountType == "depository" && row.Current.HasValue
                && CurrencyCodeCatalog.IsRecognized(row.Currency) && !(row.ItemConsentExpiresAt <= now)));
        return "deposit-balances";
    }

    private static async Task<string> ReadBrokerAsync(VerificationTarget target, VerificationTransport http,
        CancellationToken ct)
    {
        if (target.Provider == "alpaca")
        {
            var paper = target.Environment == "paper";
            var credentials = new AlpacaCredentialSnapshot(target.Key, target.Secret, target.Environment, paper);
            // Inject the exact credentials. The gateway must never pick up host trading settings.
            await using var gateway = new AlpacaBrokerageGateway(http, new AlpacaOptions(UseSandbox: paper),
                NullLogger<AlpacaBrokerageGateway>.Instance, credentials: credentials);
            return VerifyPortfolio(target, await gateway.GetPortfolioSnapshotAsync(target.Account, ct).ConfigureAwait(false));
        }

        if (target.Provider == "robinhood")
        {
            var origin = $"https://localhost:{target.Port}";
            var bridge = new RobinhoodReadOnlyBrokerageSyncAdapter(http,
                new RobinhoodReadOnlyBrokerageOptions(target.Token, origin + "/accounts",
                    origin + "/accounts/{accountId}/portfolio", string.Empty),
                NullLogger<RobinhoodReadOnlyBrokerageSyncAdapter>.Instance);
            var accounts = await bridge.GetAccountsAsync(ct).ConfigureAwait(false);
            var matches = accounts.Where(row => row.AccountId == target.Account).ToArray();
            Require(matches.Length == 1 && matches[0].ProviderId == target.Provider
                && CurrencyCodeCatalog.IsRecognized(matches[0].Currency));
            var snapshot = await bridge.GetPortfolioSnapshotAsync(target.Account, ct).ConfigureAwait(false);
            Require(snapshot.Account.Currency == matches[0].Currency && snapshot.CompletenessIssues is not { Count: > 0 });
            if (snapshot.AccountSnapshot is { } details)
                Require(details.ProviderId == target.Provider && details.AccountId == target.Account
                    && details.Currency == matches[0].Currency && details.ReportedCash == snapshot.Balance.ReportedCash
                    && details.ReportedEquity == snapshot.Balance.ReportedEquity);
            return VerifyPortfolio(target, snapshot);
        }

        using var client = http.CreateClient(target.Provider);
        using BrokerageSnapshotReader reader = target.Provider switch
        {
            "snaptrade" => new SnapTradeSnapshotReader(client, target.Account, target.Token),
            "schwab" => new SchwabSnapshotReader(client, target.Account, target.Token, "USD"),
            "ibkr-web" => new ClientPortalSnapshotReader(client, target.Account),
            _ => throw new InvalidConfigurationException()
        };
        return VerifyPortfolio(target, await reader.GetPortfolioSnapshotAsync(target.Account, ct).ConfigureAwait(false));
    }

    private static string VerifyPortfolio(VerificationTarget target, BrokeragePortfolioSnapshotDto snapshot)
    {
        var comparison = target.Provider is "snaptrade" or "schwab" or "ibkr-web";
        Require(snapshot.Account.ProviderId == target.Provider && snapshot.Account.AccountId == target.Account
            && (target.Provider == "robinhood" || snapshot.Account.Metadata?.GetValueOrDefault("environment") == target.Environment)
            // TWS positions carry average cost but no marks. They cannot certify a complete valuation.
            && snapshot.ComparisonOnly == comparison && (comparison || target.Provider == "ibkr" || snapshot.IsComplete)
            && (target.Provider != "robinhood" || snapshot.RetrievedAt >= DateTimeOffset.UtcNow.AddMinutes(-5))
            && snapshot.RetrievedAt != default && snapshot.RetrievedAt <= DateTimeOffset.UtcNow.AddMinutes(5)
            && snapshot.Balance.ReportedCash.HasValue && snapshot.Balance.ReportedEquity.HasValue
            && CurrencyCodeCatalog.IsRecognized(snapshot.Balance.ReportedCurrency)
            && snapshot.Account.Currency == snapshot.Balance.ReportedCurrency
            && snapshot.Positions.All(position => !string.IsNullOrWhiteSpace(position.Symbol)));
        // Comparison readers can omit buying power, costs and marks. Do not certify those fields.
        return "cash-equity-position-list";
    }
}
