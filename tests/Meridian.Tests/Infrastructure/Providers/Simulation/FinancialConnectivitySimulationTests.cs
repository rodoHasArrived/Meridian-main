using FluentAssertions;
using System.Text.Json.Nodes;
using Meridian.Application.Config.Credentials;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.OpenFigi;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Archival;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class FinancialConnectivitySimulationTests
{
    private static readonly DateTimeOffset Clock = new(2026, 3, 2, 15, 30, 0, TimeSpan.Zero);
    private const string ItemId = "synthetic-bank-item";
    private const string Balances = """
        {"item":{"item_id":"synthetic-bank-item"},"accounts":[
          {"account_id":"synthetic-usd","type":"depository","balances":{"current":100,"available":90,"iso_currency_code":"USD"}},
          {"account_id":"synthetic-eur","type":"depository","balances":{"current":50,"available":50,"iso_currency_code":"EUR"}}
        ]}
        """;
    private const string DebitPage = """
        {"added":[{"transaction_id":"synthetic-transfer","account_id":"synthetic-usd",
        "date":"2026-03-02","amount":25,"iso_currency_code":"USD","name":"Synthetic transfer","pending":false}],
        "modified":[],"removed":[],"next_cursor":"synthetic-page-2","has_more":true,"request_id":"synthetic-request-1"}
        """;
    private const string ReversalPage = """
        {"added":[{"transaction_id":"synthetic-reversal","account_id":"synthetic-usd",
        "date":"2026-03-03","amount":-25,"iso_currency_code":"USD","name":"Synthetic transfer reversal","pending":false}],
        "modified":[],"removed":[],"next_cursor":"synthetic-complete","has_more":false,"request_id":"synthetic-request-2"}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WireMock_BankBalances_DistinguishMissingCurrentFromZero(bool explicitZero)
    {
        var balances = JsonNode.Parse(Balances)!;
        var euro = balances["accounts"]![1]!["balances"]!.AsObject();
        euro["current"] = explicitZero ? 0m : (decimal?)null;
        euro["available"] = null;
        using var sim = new ProviderSimulation(new("plaid-bank-balance-availability-" + explicitZero, 1,
            "sandbox.plaid.com", [new("POST", "/accounts/balance/get", 200, balances.ToJsonString())], ClockUtc: Clock));
        using var web = sim.CreateClient();
        using var fixture = await BankFixture.CreateAsync(new PlaidHttpClient(web));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var sync = () => fixture.Service.SyncItemAsync(new PlaidSyncRequest(ItemId,
            SyncTransactions: false, SyncInvestments: false, SyncIdentity: false), deadline.Token);
        if (explicitZero)
        {
            (await sync()).BalanceSnapshotsRecorded.Should().Be(2);
            (await fixture.Accounts.GetBalanceHistoryAsync(fixture.EurAccount)).Should().ContainSingle()
                .Which.CashBalance.Should().Be(0m);
        }
        else
        {
            var result = await sync();
            result.BalanceSnapshotsRecorded.Should().Be(1);
            result.BalanceOutcomes.Should().Contain(new PlaidBalanceOutcomeDto(fixture.EurAccount, PlaidBalanceOutcomeStatusDto.MissingCurrentBalance));
            (await fixture.Accounts.GetBalanceHistoryAsync(fixture.UsdAccount)).Should().ContainSingle().Which.CashBalance.Should().Be(100m);
            (await fixture.Accounts.GetBalanceHistoryAsync(fixture.EurAccount)).Should().BeEmpty();
        }
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Theory]
    [InlineData("2027-03-01T00:00:00Z")]
    [InlineData(null)]
    public async Task WireMock_BankBalances_RetainTheConsentEndTheBankStates(string? stated)
    {
        var balances = JsonNode.Parse(Balances)!;
        balances["item"]!["consent_expiration_time"] = stated;
        using var sim = new ProviderSimulation(new("plaid-bank-consent-end-" + (stated is not null), 1,
            "sandbox.plaid.com", [new("POST", "/accounts/balance/get", 200, balances.ToJsonString())], ClockUtc: Clock));
        using var web = sim.CreateClient();
        using var fixture = await BankFixture.CreateAsync(new PlaidHttpClient(web));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await fixture.Service.SyncItemAsync(new PlaidSyncRequest(ItemId,
            SyncTransactions: false, SyncInvestments: false, SyncIdentity: false), deadline.Token);

        (await fixture.Service.ListItemsAsync(deadline.Token)).Should().ContainSingle()
            .Which.ConsentExpiresAt.Should().Be(stated is null ? null : DateTimeOffset.Parse(stated, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task WireMock_BankTransferReversal_MultiPageFeedRetainsCurrencyAndDistinctFinancialEvents()
    {
        using var sim = new ProviderSimulation(new("plaid-transfer-reversal", 1, "sandbox.plaid.com", [
            new("POST", "/accounts/balance/get", 200, Balances, RequestJsonSubset: """{"access_token":"synthetic-token"}"""),
            new("POST", "/transactions/sync", 200, DebitPage, RequestJsonSubset: """{"count":500}"""),
            new("POST", "/transactions/sync", 200, ReversalPage, RequestJsonSubset: """{"cursor":"synthetic-page-2"}""")
        ], ClockUtc: new DateTimeOffset(2026, 3, 3, 15, 30, 0, TimeSpan.Zero)));
        using var web = sim.CreateClient();
        using var fixture = await BankFixture.CreateAsync(new PlaidHttpClient(web));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await fixture.Service.SyncItemAsync(new PlaidSyncRequest(ItemId,
            SyncInvestments: false, SyncIdentity: false, RequestedBy: "synthetic-reviewer"), deadline.Token);

        result.BalanceSnapshotsRecorded.Should().Be(2);
        result.BankStatementLinesIngested.Should().Be(2);
        var usd = (await fixture.Accounts.GetBalanceHistoryAsync(fixture.UsdAccount)).Should().ContainSingle().Subject;
        var eur = (await fixture.Accounts.GetBalanceHistoryAsync(fixture.EurAccount)).Should().ContainSingle().Subject;
        usd.Currency.Should().Be("USD");
        usd.CashBalance.Should().Be(100m);
        eur.Currency.Should().Be("EUR");
        eur.CashBalance.Should().Be(50m);
        var lines = await fixture.Accounts.GetBankStatementLinesAsync(fixture.UsdAccount);
        lines.Should().HaveCount(2);
        lines.Single(x => x.Reference == "synthetic-transfer").Amount.Should().Be(-25m);
        lines.Single(x => x.Reference == "synthetic-reversal").Amount.Should().Be(25m);
        lines.Sum(x => x.Amount).Should().Be(0m, "the reversed transfer conserves cash within USD");
        lines.Should().OnlyContain(x => x.Currency == "USD" && x.IsTransactionFeed == true && x.ClosingBalance == null);
        (await fixture.Repository.GetItemAsync(ItemId))!.TransactionsCursor.Should().Be("synthetic-complete");

        // Reopen the actual file-backed account and connector stores: these assertions are not
        // merely over the adapter's in-memory return values.
        var reopened = new InMemoryFundAccountService(fixture.AccountPath);
        (await reopened.GetBankStatementLinesAsync(fixture.UsdAccount)).Select(x => x.LineId)
            .Should().BeEquivalentTo(lines.Select(x => x.LineId));
        (await new FilePlaidConnectionRepository(fixture.Root, new AtomicFileWriterAdapter()).GetItemAsync(ItemId))!
            .TransactionsSyncIncomplete.Should().BeFalse();
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Theory]
    [InlineData("available-without-current")]
    [InlineData("omitted-account")]
    [InlineData("duplicate-account")]
    [InlineData("currency-mismatch")]
    [InlineData("missing-currency")]
    public async Task WireMock_BankBalancePopulationDefect_IsolatesInvalidAccountAcrossRestart(string defect)
    {
        var payload = JsonNode.Parse(Balances)!;
        var accounts = payload["accounts"]!.AsArray();
        switch (defect)
        {
            case "available-without-current":
                accounts[1]!["balances"]!["current"] = null;
                break;
            case "omitted-account":
                accounts.RemoveAt(1);
                break;
            case "duplicate-account":
                accounts.Add(accounts[1]!.DeepClone());
                break;
            case "currency-mismatch":
                accounts[1]!["balances"]!["iso_currency_code"] = "USD";
                break;
            case "missing-currency":
                // Missing USD must fail even though the linked account happens to use USD.
                accounts[0]!["balances"]!.AsObject().Remove("iso_currency_code");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }

        using var sim = new ProviderSimulation(new("plaid-balance-population-" + defect, 1,
            "sandbox.plaid.com", [new("POST", "/accounts/balance/get", 200, payload.ToJsonString(),
                RequestJsonSubset: """{"client_id":"synthetic-client","secret":"synthetic-secret","access_token":"synthetic-token"}""")],
            ClockUtc: Clock));
        using var web = sim.CreateClient();
        using var fixture = await BankFixture.CreateAsync(new PlaidHttpClient(web));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var sync = () => fixture.Service.SyncItemAsync(new PlaidSyncRequest(ItemId,
            SyncTransactions: false, SyncInvestments: false, SyncIdentity: false), deadline.Token);

        var result = await sync();
        var invalid = defect == "missing-currency" ? fixture.UsdAccount : fixture.EurAccount;
        var valid = defect == "missing-currency" ? fixture.EurAccount : fixture.UsdAccount;
        var expectedStatus = defect switch
        {
            "available-without-current" => PlaidBalanceOutcomeStatusDto.MissingCurrentBalance,
            "omitted-account" => PlaidBalanceOutcomeStatusDto.NoObservation,
            "duplicate-account" => PlaidBalanceOutcomeStatusDto.DuplicateObservation,
            "currency-mismatch" => PlaidBalanceOutcomeStatusDto.CurrencyMismatch,
            "missing-currency" => PlaidBalanceOutcomeStatusDto.MissingOrUnsupportedCurrency,
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        result.BalanceSnapshotsRecorded.Should().Be(1);
        result.BalanceOutcomes.Should().BeEquivalentTo(new PlaidBalanceOutcomeDto[]
        {
            new(invalid, expectedStatus),
            new(valid, PlaidBalanceOutcomeStatusDto.Recorded)
        });
        var reopened = new InMemoryFundAccountService(fixture.AccountPath);
        foreach (var store in new[] { fixture.Accounts, reopened })
        {
            (await store.GetBalanceHistoryAsync(invalid)).Should().BeEmpty();
            var retained = (await store.GetBalanceHistoryAsync(valid)).Should().ContainSingle().Subject;
            retained.CashBalance.Should().Be(valid == fixture.UsdAccount ? 100m : 50m);
            retained.Currency.Should().Be(valid == fixture.UsdAccount ? "USD" : "EUR");
        }
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WireMock_BankLaterPageFailure_DoesNotAdvanceCursorOrPersistPartialTransactions(bool malformed)
    {
        using var sim = new ProviderSimulation(new("plaid-interrupted-pages-" + malformed, 1, "sandbox.plaid.com", [
            new("POST", "/transactions/sync", 200, DebitPage),
            new("POST", "/transactions/sync", malformed ? 200 : 503,
                malformed ? """{"added":[],"next_cursor":"synthetic-complete","has_more":false}""" : "{}",
                RequestJsonSubset: """{"cursor":"synthetic-page-2"}""")
        ], ClockUtc: Clock));
        using var web = sim.CreateClient();
        using var fixture = await BankFixture.CreateAsync(new PlaidHttpClient(web));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var sync = () => fixture.Service.SyncItemAsync(new PlaidSyncRequest(ItemId,
            SyncBalances: false, SyncInvestments: false, SyncIdentity: false), deadline.Token);
        if (malformed)
            await sync.Should().ThrowAsync<InvalidDataException>();
        else
            await sync.Should().ThrowAsync<HttpRequestException>();
        (await fixture.Accounts.GetBankStatementLinesAsync(fixture.UsdAccount)).Should().BeEmpty();
        var item = await fixture.Repository.GetItemAsync(ItemId);
        item!.TransactionsCursor.Should().BeNull();
        item.TransactionsSyncIncomplete.Should().BeTrue();
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Fact]
    public async Task WireMock_OpenFigiBondIdentity_KeepsCompetingCandidatesWithoutAnEquityDefault()
    {
        const string body = """
            [{"data":[
              {"figi":"SYNTHETIC-BOND-1","marketSector":"Govt","securityType":"US GOVERNMENT","ticker":"ZZGOV"},
              {"figi":"SYNTHETIC-BOND-2","marketSector":"Corp","securityType":"CORP BOND","ticker":"ZZCORP"},
              {"figi":"SYNTHETIC-EQUITY","marketSector":"Equity","securityType":"Common Stock","ticker":"ZZEQ"}
            ]}]
            """;
        using var sim = new ProviderSimulation(new("openfigi-bond-ambiguity", 1, "api.openfigi.com", [
            new("POST", "/v3/mapping", 200, body, HeaderName: "X-OPENFIGI-APIKEY", HeaderValue: "synthetic-key",
                RequestJsonSubset: """[{"idType":"ID_ISIN","idValue":"US0000000001"}]""")
        ], ClockUtc: Clock));
        using var web = sim.CreateClient();
        using var provider = new OpenFigiClient("synthetic-key", web);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await provider.LookupBondIdentifierAsync("US0000000001", "ISIN", ct: deadline.Token);
        result.IsAmbiguous.Should().BeTrue();
        result.Resolved.Should().BeNull();
        result.Candidates.Select(x => x.Figi).Should().BeEquivalentTo("SYNTHETIC-BOND-1", "SYNTHETIC-BOND-2");
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    private sealed class BankFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "meridian-oss01-bank", Guid.NewGuid().ToString("N"));
        public string AccountPath => Path.Combine(Root, "accounts.json");
        public InMemoryFundAccountService Accounts { get; private set; } = null!;
        public FilePlaidConnectionRepository Repository { get; private set; } = null!;
        public PlaidWorkstationService Service { get; private set; } = null!;
        public Guid UsdAccount { get; private set; }
        public Guid EurAccount { get; private set; }

        public static async Task<BankFixture> CreateAsync(IPlaidClient client)
        {
            var fixture = new BankFixture();
            try
            {
                Directory.CreateDirectory(fixture.Root);
                var credentials = new FileProviderCredentialStore(fixture.Root);
                var key = FilePlaidConnectionRepository.BuildAccessTokenKey(ItemId);
                await credentials.SaveAsync(new ProviderCredentialSaveRequest("plaid", new Dictionary<string, string?>
                { ["ClientId"] = "synthetic-client", ["Secret"] = "synthetic-secret", [key] = "synthetic-token" },
                    Environment: "sandbox", Actor: "synthetic-reviewer"));
                fixture.Accounts = new InMemoryFundAccountService(fixture.AccountPath);
                fixture.Repository = new FilePlaidConnectionRepository(fixture.Root, new AtomicFileWriterAdapter());
                var entity = Guid.Parse("00000000-0000-0000-0000-000000000702");
                var usdAccountId = Guid.Parse("00000000-0000-0000-0000-000000000703");
                var eurAccountId = Guid.Parse("00000000-0000-0000-0000-000000000704");
                var usd = await fixture.Accounts.CreateAccountAsync(new CreateAccountRequest(usdAccountId,
                    AccountTypeDto.Bank, "SYNTHETIC-USD", "Synthetic USD", "USD", Clock, "synthetic-reviewer", EntityId: entity));
                var eur = await fixture.Accounts.CreateAccountAsync(new CreateAccountRequest(eurAccountId,
                    AccountTypeDto.Bank, "SYNTHETIC-EUR", "Synthetic EUR", "EUR", Clock, "synthetic-reviewer", EntityId: entity));
                fixture.UsdAccount = usd.AccountId;
                fixture.EurAccount = eur.AccountId;
                await fixture.Repository.UpsertItemAsync(new PlaidItemDto(ItemId, "synthetic-institution", "Synthetic bank",
                    PlaidEnvironmentDto.Sandbox, PlaidItemStatusDto.Linked, key, null, Clock, null, null, null, null, null), [
                    new("synthetic-usd", ItemId, "Synthetic USD", null, null, "depository", "checking", null, usd.AccountId, entity, null),
                    new("synthetic-eur", ItemId, "Synthetic EUR", null, null, "depository", "checking", null, eur.AccountId, entity, null)
                ]);
                fixture.Service = new PlaidWorkstationService(client, fixture.Repository, credentials, PlaidOptions.Default,
                    NullLogger<PlaidWorkstationService>.Instance, fixture.Accounts);
                return fixture;
            }
            catch { fixture.Dispose(); throw; }
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
