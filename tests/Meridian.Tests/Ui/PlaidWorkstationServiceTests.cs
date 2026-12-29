using Meridian.Storage.Archival;
using System.Net;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Core.IO;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using Meridian.FinancialOperations.Banking;
using Meridian.Application.Config.Credentials;
using Meridian.DataIntegration.Credentials;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.Banking;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>Protects bank evidence during incomplete balance delivery, transaction recovery, and consent failures.</summary>
public sealed partial class PlaidWorkstationServiceTests
{
    [Fact]
    public async Task ExchangePublicToken_StoresAccessTokenOnlyInEncryptedCredentialStore()
    {
        var fixture = await PlaidFixture.CreateAsync();

        var result = await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token",
            "ins_1",
            "Plaid Test Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Operating Cash", null, "123456789", "depository", "checking")],
            "operator"));

        result.Item.ItemId.Should().Be("item-1");
        result.Accounts.Should().ContainSingle(account => account.Mask == "6789");
        (await fixture.Repository.ListItemsAsync()).Should().ContainSingle(item => item.AccessTokenKey == "AccessToken:item-1");
        var vaultText = await File.ReadAllTextAsync(fixture.CredentialStore.VaultPath);
        vaultText.Should().NotContain("access-token-1");
        var repoText = await File.ReadAllTextAsync(Path.Combine(fixture.Root, "data", "plaid", "connections.json"));
        repoText.Should().NotContain("access-token-1");
    }

    [Fact]
    public async Task SyncItem_RecordsPlaidBalancesAndTransactionsAsFundAccountEvidence()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var account = await fixture.FundAccounts.CreateAccountAsync(new CreateAccountRequest(
            Guid.NewGuid(),
            AccountTypeDto.Bank,
            "BANK-PLAID",
            "Plaid operating account",
            "USD",
            DateTimeOffset.UtcNow,
            "test",
            BankDetails: new BankAccountDetailsDto(null, "Plaid Test Bank", null, null, null, null, null, null, null, null, null)));
        await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token",
            "ins_1",
            "Plaid Test Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Operating Cash", null, "6789", "depository", "checking", MeridianAccountId: account.AccountId)],
            "operator"));

        var result = await fixture.Service.SyncItemAsync(new PlaidSyncRequest("item-1", RequestedBy: "operator"));

        result.BalanceSnapshotsRecorded.Should().Be(1);
        result.BankStatementLinesIngested.Should().Be(2);
        var balances = await fixture.FundAccounts.GetBalanceHistoryAsync(account.AccountId);
        balances.Should().ContainSingle(snapshot => snapshot.Source == "PlaidTestDepositV1" && snapshot.CashBalance == 1250.25m);
        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(account.AccountId);
        lines.Should().HaveCount(2);
        lines.Should().Contain(line => line.Reference == "txn-1" && line.Amount == -25.10m);
        lines.Should().Contain(line => line.Reference == "txn-2" && line.Amount == 100.00m);
    }

    [Theory]
    [InlineData("depository", "USD", null, "0", "Recorded", "0")]
    [InlineData("depository", "usd", null, "-25.25", "Recorded", "-25.25")]
    [InlineData("depository", "USD", null, "null", "MissingCurrentBalance", null)]
    [InlineData("depository", null, null, "10", "MissingOrUnsupportedCurrency", null)]
    [InlineData("depository", null, "BTC", "10", "MissingOrUnsupportedCurrency", null)]
    [InlineData("depository", "USD", "BTC", "10", "MissingOrUnsupportedCurrency", null)]
    [InlineData("depository", "USd", null, "250", "MissingOrUnsupportedCurrency", null)]
    [InlineData("depository", "GBp", null, "250", "MissingOrUnsupportedCurrency", null)]
    [InlineData("depository", "EUR", null, "10", "CurrencyMismatch", null)]
    [InlineData("credit", "USD", null, "10", "UnsupportedAccountType", null)]
    [InlineData("investment", "USD", null, "10", "UnsupportedAccountType", null)]
    [InlineData(null, "USD", null, "10", "UnsupportedAccountType", null)]
    [InlineData("depository", "USD", null, "1.1234567", "UnrepresentableBalance", null)]
    public async Task SyncEndpoint_BankReportsIncompleteOrNoncashBalance_ReturnsOutcomeAndPreservesFundCash(
        string? accountType, string? currency, string? unofficialCurrency, string current, string expectedStatus, string? expectedCash)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = await PlaidFixture.CreateAsync();
        try
        {
            var accountId = await LinkBankAccountAsync(fixture);
            await fixture.FundAccounts.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                accountId, new DateOnly(2026, 5, 31), "USD", 123.45m, "BankStatement"), timeout.Token);
            var wireResponse = $$"""
                {"accounts":[{"account_id":"plaid-account-1","type":{{JsonSerializer.Serialize(accountType)}},
                  "balances":{"available":500,"current":{{current}},"iso_currency_code":{{JsonSerializer.Serialize(currency)}},
                  "unofficial_currency_code":{{JsonSerializer.Serialize(unofficialCurrency)}} }
                 }],"item":{"item_id":"item-1"},"request_id":"balance-test"}
                """;
            using var vendorHttp = new HttpClient(new BalanceResponseHandler(wireResponse));
            var service = new PlaidWorkstationService(new PlaidHttpClient(vendorHttp), fixture.Repository,
                fixture.CredentialStore, PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, fixture.FundAccounts);
            await using var app = await CreateEndpointAppAsync(fixture, true, service);
            using var workstationHttp = app.GetTestClient();
            using var response = await workstationHttp.PostAsync(UiApiRoutes.PlaidItemSync.Replace("{itemId}", "item-1"),
                new StringContent("""{"syncBalances":true,"syncTransactions":false,"syncInvestments":false,"syncIdentity":false}""",
                    Encoding.UTF8, "application/json"), timeout.Token);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var payload = await response.Content.ReadAsStringAsync(timeout.Token);
            using var json = JsonDocument.Parse(payload);
            var outcome = json.RootElement.GetProperty("balanceOutcomes").EnumerateArray().Should().ContainSingle().Which;
            outcome.GetProperty("meridianAccountId").GetGuid().Should().Be(accountId);
            outcome.GetProperty("status").GetString().Should().Be(expectedStatus);
            payload.Should().NotContain("plaid-account-1").And.NotContain("access-token-1");
            var history = await fixture.FundAccounts.GetBalanceHistoryAsync(accountId, ct: timeout.Token);
            if (expectedCash is null)
            {
                json.RootElement.GetProperty("balanceSnapshotsRecorded").GetInt32().Should().Be(0);
                history.Should().ContainSingle().Which.CashBalance.Should().Be(123.45m);
            }
            else
            {
                json.RootElement.GetProperty("balanceSnapshotsRecorded").GetInt32().Should().Be(1);
                var snapshot = history.Should().ContainSingle(row => row.Source == "PlaidTestDepositV1").Which;
                snapshot.Currency.Should().Be("USD");
                snapshot.CashBalance.Should().Be(decimal.Parse(expectedCash, System.Globalization.CultureInfo.InvariantCulture));
            }
            var item = (await fixture.Repository.GetItemAsync("item-1", timeout.Token))!;
            item.TransactionsCursor.Should().BeNull();
            item.LastSyncedAt.HasValue.Should().Be(expectedCash is not null);
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    private sealed class BalanceResponseHandler(string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.AbsolutePath.Should().Be("/accounts/balance/get");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ITEM-1")]
    [InlineData("other-item")]
    public async Task SyncItem_BalanceResponseDoesNotIdentifyTheRequestedItem_RejectsTheEntireResponse(string? itemId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = await PlaidFixture.CreateAsync();
        try
        {
            var target = await LinkBankAccountAsync(fixture);
            var payload = $$$"""
                {"accounts":[{"account_id":"plaid-account-1","type":"depository",
                  "balances":{"current":100,"iso_currency_code":"USD"}}],
                 "item":{"item_id":{{{JsonSerializer.Serialize(itemId)}}} },"request_id":"balance-test"}
                """;
            using var vendorHttp = new HttpClient(new BalanceResponseHandler(payload));
            var service = new PlaidWorkstationService(new PlaidHttpClient(vendorHttp), fixture.Repository, fixture.CredentialStore,
                PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, fixture.FundAccounts);

            var sync = () => service.SyncItemAsync(new PlaidSyncRequest("item-1", SyncTransactions: false,
                SyncInvestments: false, SyncIdentity: false), timeout.Token);

            await sync.Should().ThrowAsync<InvalidDataException>().WithMessage("*requested item*");
            (await fixture.FundAccounts.GetBalanceHistoryAsync(target, ct: timeout.Token)).Should().BeEmpty();
            (await fixture.Repository.GetItemAsync("item-1", timeout.Token))!.LastSyncedAt.Should().BeNull();
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Theory]
    [InlineData("1e-29")]
    [InlineData("\"1,20\"")]
    public async Task SyncItem_InvalidWireBalanceCannotBecomeFundCash(string current)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = await PlaidFixture.CreateAsync();
        try
        {
            var target = await LinkBankAccountAsync(fixture);
            var payload = $$$"""
                {"accounts":[{"account_id":"plaid-account-1","type":"depository",
                  "balances":{"current":{{{current}}},"iso_currency_code":"USD"}}],
                 "item":{"item_id":"item-1" },"request_id":"balance-test"}
                """;
            using var vendorHttp = new HttpClient(new BalanceResponseHandler(payload));
            var service = new PlaidWorkstationService(new PlaidHttpClient(vendorHttp), fixture.Repository, fixture.CredentialStore,
                PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, fixture.FundAccounts);

            var sync = () => service.SyncItemAsync(new PlaidSyncRequest("item-1", SyncTransactions: false,
                SyncInvestments: false, SyncIdentity: false), timeout.Token);

            await sync.Should().ThrowAsync<InvalidDataException>().WithMessage("*exact decimal*");
            (await fixture.FundAccounts.GetBalanceHistoryAsync(target, ct: timeout.Token)).Should().BeEmpty();
            (await fixture.Repository.GetItemAsync("item-1", timeout.Token))!.LastSyncedAt.Should().BeNull();
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task SyncItem_SeveralBankAccounts_RecordsOnlyTheUnambiguousObservation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fixture = await PlaidFixture.CreateAsync();
        try
        {
            async Task<Guid> CreateBankAsync(string code) => (await fixture.FundAccounts.CreateAccountAsync(
                new CreateAccountRequest(Guid.NewGuid(), AccountTypeDto.Bank, code, code, "USD", DateTimeOffset.UtcNow,
                    "test", EntityId: fixture.EntityId,
                    BankDetails: new BankAccountDetailsDto(null, "Test Bank", null, null, null, null, null, null, null, null, null)),
                timeout.Token)).AccountId;

            var good = await CreateBankAsync("OPERATING");
            var missing = await CreateBankAsync("RESERVE");
            var duplicate = await CreateBankAsync("CUSTODY-CASH");
            var ambiguous = await CreateBankAsync("CONTROL");
            var wrongEntity = await CreateBankAsync("ESCROW");
            var competing = await CreateBankAsync("SWEEP");
            var competingEnvironment = await CreateBankAsync("FX-CASH");
            var linked = await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
                "public-sandbox-token", "ins_1", "Test Bank",
                [Link("good", good), Link("RESERVE", missing), Link("duplicate", duplicate), Link("first", ambiguous),
                    Link("second", ambiguous), Link("escrow", wrongEntity) with { EntityId = Guid.NewGuid() },
                    Link("sweep", competing), Link("fx", competingEnvironment)], "operator"), timeout.Token);
            await fixture.Repository.UpsertItemAsync(linked.Item with { ItemId = "competing-item" },
                [linked.Accounts.Single(account => account.MeridianAccountId == competing) with
                {
                    ItemId = "competing-item",
                    PlaidAccountId = "competing-sweep"
                }], timeout.Token);
            await fixture.Repository.UpsertItemAsync(linked.Item with
            {
                ItemId = "production-item",
                Environment = PlaidEnvironmentDto.Production
            }, [linked.Accounts.Single(account => account.MeridianAccountId == competingEnvironment) with
            {
                ItemId = "production-item"
            }], timeout.Token);
            await fixture.Repository.UpsertItemAsync(linked.Item with { ItemId = "revoked-item", Status = PlaidItemStatusDto.Revoked },
                [linked.Accounts.Single(account => account.MeridianAccountId == good) with { ItemId = "revoked-item" }], timeout.Token);

            var wireResponse = JsonSerializer.Serialize(new
            {
                item = new { item_id = "item-1" },
                accounts = new[] { "good", "reserve", "duplicate", "duplicate", "first", "escrow", "unlinked", "sweep", "fx" }
                    .Select((accountId, index) => new
                    {
                        account_id = accountId,
                        type = "depository",
                        balances = new { current = 75.25m + index, iso_currency_code = "USD" }
                    })
            });
            using var vendorHttp = new HttpClient(new BalanceResponseHandler(wireResponse));
            var service = new PlaidWorkstationService(new PlaidHttpClient(vendorHttp), fixture.Repository, fixture.CredentialStore,
                PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, fixture.FundAccounts);

            var result = await service.SyncItemAsync(new PlaidSyncRequest("item-1", SyncTransactions: false,
                SyncInvestments: false, SyncIdentity: false), timeout.Token);

            result.BalanceSnapshotsRecorded.Should().Be(1);
            result.BalanceOutcomes.Should().BeEquivalentTo(new PlaidBalanceOutcomeDto[]
            {
                new(good, PlaidBalanceOutcomeStatusDto.Recorded),
                new(missing, PlaidBalanceOutcomeStatusDto.NoObservation),
                new(duplicate, PlaidBalanceOutcomeStatusDto.DuplicateObservation),
                new(ambiguous, PlaidBalanceOutcomeStatusDto.AmbiguousMapping),
                new(wrongEntity, PlaidBalanceOutcomeStatusDto.AccountUnavailable),
                new(competing, PlaidBalanceOutcomeStatusDto.AmbiguousMapping),
                new(competingEnvironment, PlaidBalanceOutcomeStatusDto.AmbiguousMapping)
            });
            result.Warnings.Should().ContainSingle(warning => warning.Contains("balance outcomes"));
            (await fixture.FundAccounts.GetBalanceHistoryAsync(good, ct: timeout.Token)).Should().ContainSingle()
                .Which.CashBalance.Should().Be(75.25m);
            foreach (var accountId in new[] { missing, duplicate, ambiguous, wrongEntity, competing, competingEnvironment })
                (await fixture.FundAccounts.GetBalanceHistoryAsync(accountId, ct: timeout.Token)).Should().BeEmpty();

            PlaidAccountLinkRequest Link(string id, Guid target) => new(id, id, null, null, "depository", "checking",
                MeridianAccountId: target, EntityId: fixture.EntityId);
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task SyncItem_IncrementalDeltasAndModifiedTransactions_StayAdditiveAndAdvanceTheCursor()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var account = await fixture.FundAccounts.CreateAccountAsync(new CreateAccountRequest(
            Guid.NewGuid(), AccountTypeDto.Bank, "BANK-PLAID", "Plaid operating account", "USD", DateTimeOffset.UtcNow, "test",
            BankDetails: new BankAccountDetailsDto(null, "Plaid Test Bank", null, null, null, null, null, null, null, null, null)));
        await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token", "ins_1", "Plaid Test Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Operating Cash", null, "6789", "depository", "checking", MeridianAccountId: account.AccountId)],
            "operator"));
        await fixture.Service.SyncItemAsync(new PlaidSyncRequest("item-1", RequestedBy: "operator"));

        // Same value date as the first delta, one new transaction, and txn-1 re-delivered with a corrected amount.
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("cursor-3", false,
            [new PlaidTransactionDto("txn-3", "plaid-account-1", new DateOnly(2026, 5, 31), null, 10.00m, "USD", "Lunch", "Lunch", "Food", "in store", false, "place")],
            [new PlaidTransactionDto("txn-1", "plaid-account-1", new DateOnly(2026, 5, 31), null, 27.10m, "USD", "Coffee", "Coffee", "Food", "in store", false, "place")],
            [], "req-txn-2");

        var result = await fixture.Service.SyncItemAsync(new PlaidSyncRequest("item-1", RequestedBy: "operator"));

        result.BankStatementLinesIngested.Should().Be(2);
        var item = (await fixture.Service.ListItemsAsync()).Single();
        item.TransactionsCursor.Should().Be("cursor-3");
        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(account.AccountId);
        lines.Should().HaveCount(3);
        lines.Should().ContainSingle(line => line.Reference == "txn-1").Which.Amount.Should().Be(-27.10m);
        var authoritative = BankStatementClosingBalanceAuthority.SelectAuthoritativeLines(lines);
        authoritative.Should().NotBeNull("two incremental deltas on one day must not read as competing statements");
        authoritative!.Sum(line => line.Amount).Should().Be(62.90m);
    }

    [Fact]
    public async Task SyncItem_InterruptedSecondPage_RestartsFromLastCompletedUpdateWithoutDuplicates()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);
        await fixture.Service.SyncItemAsync(request, timeout.Token);
        var firstPage = new PlaidTransactionsSyncResult(
            "page-1", true, [BankTransaction("fee", 2.75m)], [], [], "req-first");
        fixture.Client.TransactionPage = cursor => cursor == "cursor-2"
            ? firstPage
            : throw new HttpRequestException("Synthetic interruption before the terminal page.");

        var interrupted = () => fixture.Service.SyncItemAsync(request, timeout.Token);

        await interrupted.Should().ThrowAsync<HttpRequestException>();
        var reopened = new FilePlaidConnectionRepository(Path.Combine(fixture.Root, "data"), new AtomicFileWriterAdapter());
        var checkpoint = await reopened.GetItemAsync("item-1", timeout.Token);
        checkpoint!.TransactionsCursor.Should().Be("cursor-2");
        checkpoint.TransactionsSyncIncomplete.Should().BeTrue();
        (await fixture.FundAccounts.GetBankStatementLinesAsync(accountId)).Should().HaveCount(2);

        fixture.Client.TransactionPage = cursor => cursor switch
        {
            "cursor-2" => firstPage,
            "page-1" => new PlaidTransactionsSyncResult("terminal", false, [],
                [BankTransaction("txn-1", 26.25m)], ["txn-2"], "req-last")
            {
                Removed = [new PlaidRemovedTransactionDto("txn-2", "plaid-account-1")]
            },
            _ => throw new InvalidOperationException("Unexpected cursor")
        };
        await fixture.Service.SyncItemAsync(request, timeout.Token);

        fixture.Client.RequestedCursors.Should().Equal((string?)null, "cursor-2", "page-1", "cursor-2", "page-1");
        var completed = await fixture.Repository.GetItemAsync("item-1", timeout.Token);
        completed!.TransactionsCursor.Should().Be("terminal");
        completed.TransactionsSyncIncomplete.Should().BeFalse();
        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(accountId);
        lines.Should().HaveCount(2);
        lines.Should().NotContain(line => line.Reference == "txn-2");
        lines.Single(line => line.Reference == "fee").Amount.Should().Be(-2.75m);
        lines.Single(line => line.Reference == "txn-1").Amount.Should().Be(-26.25m);
        lines.Sum(line => line.Amount).Should().Be(-29m);
        fixture.Client.AuthorizeCalls.Should().Be(0);
        fixture.Client.CreateCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("missing-continuation")]
    [InlineData("repeated-continuation")]
    [InlineData("legacy-unscoped-removal")]
    [InlineData("missing-id")]
    [InlineData("missing-currency")]
    [InlineData("amount-precision")]
    public async Task SyncItem_MalformedIncrementalPage_PreservesCheckpointAndCurrentEvidence(string defect)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);
        await fixture.Service.SyncItemAsync(request, timeout.Token);
        var valid = BankTransaction("new", 10m);
        var page = new PlaidTransactionsSyncResult("end", false, [valid], [], [], "req-delta");
        fixture.Client.NextSync = defect switch
        {
            "missing-continuation" => page with { HasMore = true, NextCursor = null },
            "repeated-continuation" => page with { HasMore = true, NextCursor = "cursor-2" },
            "legacy-unscoped-removal" => page with { RemovedTransactionIds = ["txn-1"] },
            "missing-id" => page with { Added = [valid with { TransactionId = "" }] },
            "missing-currency" => page with { Added = [valid with { Currency = "" }] },
            "amount-precision" => page with { Added = [valid with { Amount = 0.0000001m }] },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        var sync = () => fixture.Service.SyncItemAsync(request, timeout.Token);

        await sync.Should().ThrowAsync<InvalidDataException>();
        var item = await fixture.Repository.GetItemAsync("item-1", timeout.Token);
        item!.TransactionsCursor.Should().Be("cursor-2");
        item.TransactionsSyncIncomplete.Should().BeTrue();
        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(accountId);
        lines.Select(line => line.Reference).Should().BeEquivalentTo("txn-1", "txn-2");
        (await fixture.Repository.GetPendingTransactionsAsync("item-1", timeout.Token)).Should().BeNull();

        fixture.Client.NextSync = page;
        await fixture.Service.SyncItemAsync(request, timeout.Token);
        (await fixture.FundAccounts.GetBankStatementLinesAsync(accountId))
            .Should().ContainSingle(line => line.Reference == "new").Which.Amount.Should().Be(-10m);
        (await fixture.Repository.GetItemAsync("item-1", timeout.Token))!.TransactionsCursor.Should().Be("end");
    }

    [Fact]
    public async Task SyncItem_TransactionOutsideLinkedAccounts_RefusesEntireWindow()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("end", false,
            [BankTransaction("linked", 10m), BankTransaction("unlinked", 5m, "different-account")], [], [], "req-links");
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);

        var sync = () => fixture.Service.SyncItemAsync(request, timeout.Token);

        await sync.Should().ThrowAsync<InvalidOperationException>();
        (await fixture.FundAccounts.GetBankStatementLinesAsync(accountId)).Should().BeEmpty();
        var item = await fixture.Repository.GetItemAsync("item-1", timeout.Token);
        item!.TransactionsCursor.Should().BeNull();
        item.TransactionsSyncIncomplete.Should().BeTrue();
    }

    [Fact]
    public async Task SyncItem_RemovedTransaction_RetractsOnlyItsFeedEvidenceAndPreservesTheStatement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);
        await fixture.Service.SyncItemAsync(request, timeout.Token);
        var batchId = Guid.NewGuid();
        var statementLineId = Guid.NewGuid();
        var asOf = new DateOnly(2026, 5, 31);
        await fixture.FundAccounts.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, accountId, asOf, "Bank", null,
            [new BankStatementLineDto(statementLineId, batchId, accountId, asOf, asOf,
                -25.10m, "USD", "debit", "Confirmed on bank statement", "txn-1", 975m)], "controller"), timeout.Token);
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("after-removal", false, [], [], ["txn-1"], "req-remove")
        {
            Removed = [new PlaidRemovedTransactionDto("txn-1", "plaid-account-1")]
        };

        await fixture.Service.SyncItemAsync(request, timeout.Token);

        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(accountId);
        lines.Should().HaveCount(2);
        lines.Single(line => line.Reference == "txn-1").LineId.Should().Be(statementLineId);
        lines.Single(line => line.Reference == "txn-2").Amount.Should().Be(100m);
        BankStatementClosingBalanceAuthority.SelectClosingBalance(lines, "USD").Should().Be(975m);
        var item = await fixture.Repository.GetItemAsync("item-1", timeout.Token);
        item!.TransactionsCursor.Should().Be("after-removal");
        item.TransactionsSyncIncomplete.Should().BeFalse();
    }

    [Fact]
    public async Task SyncItem_RemovalForAnotherLinkedAccount_CannotRetractTheOriginalAccountsLine()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var firstAccount = await LinkBankAccountAsync(fixture);
        var secondAccount = await fixture.FundAccounts.CreateAccountAsync(new CreateAccountRequest(
            Guid.NewGuid(), AccountTypeDto.Bank, "BANK-RESERVE", "Reserve cash", "USD", DateTimeOffset.UtcNow, "test",
            BankDetails: new BankAccountDetailsDto(null, "Plaid Test Bank", null, null, null, null, null, null, null, null, null)));
        var linked = (await fixture.Repository.ListAccountsAsync("item-1", timeout.Token)).Single();
        await fixture.Repository.UpdateAccountsAsync("item-1", [linked with
        {
            PlaidAccountId = "reserve-account",
            MeridianAccountId = secondAccount.AccountId
        }], timeout.Token);
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("initial", false,
            [BankTransaction("txn-1", 25.10m), BankTransaction("txn-1", 8m, "reserve-account")], [], [], "req-both");
        await fixture.Service.SyncItemAsync(request, timeout.Token);
        (await fixture.FundAccounts.GetBankStatementLinesAsync(secondAccount.AccountId)).Should()
            .ContainSingle().Which.Amount.Should().Be(-8m);
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("end", false, [], [], ["txn-1"], "req-remove")
        {
            Removed = [new PlaidRemovedTransactionDto("txn-1", "reserve-account")]
        };

        await fixture.Service.SyncItemAsync(request, timeout.Token);

        var retained = await fixture.FundAccounts.GetBankStatementLinesAsync(firstAccount);
        retained.Should().ContainSingle();
        retained.Single(line => line.Reference == "txn-1").Amount.Should().Be(-25.10m);
        (await fixture.FundAccounts.GetBankStatementLinesAsync(secondAccount.AccountId)).Should().BeEmpty();
    }

    [Fact]
    public async Task SyncItem_CheckpointWriteFailsAfterBankIngestion_ResumesRetainedWindowWithoutAnotherProviderCall()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync(persistFundAccounts: true);
        var accountId = await LinkBankAccountAsync(fixture);
        var dataRoot = Path.Combine(fixture.Root, "data");
        var writer = Substitute.For<IAtomicFileWriter>();
        var durableWriter = new AtomicFileWriterAdapter();
        writer.WriteAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var path = call.Arg<string>();
            var bytes = call.Arg<byte[]>();
            if (Path.GetFileName(path) == "connections.json")
            {
                using var document = JsonDocument.Parse(bytes);
                var item = document.RootElement.GetProperty("items").GetProperty("item-1");
                if (item.GetProperty("transactionsCursor").GetString() == "cursor-2")
                    throw new IOException("Synthetic failure while committing the item checkpoint.");
            }
            return durableWriter.WriteAsync(path, bytes, call.Arg<CancellationToken>());
        });
        writer.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            durableWriter.WriteAsync(call.ArgAt<string>(0), call.ArgAt<string>(1), call.Arg<CancellationToken>()));
        var failing = new PlaidWorkstationService(fixture.Client, new FilePlaidConnectionRepository(dataRoot, writer),
            fixture.CredentialStore, PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, fixture.FundAccounts);
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);

        var sync = () => failing.SyncItemAsync(request, timeout.Token);

        await sync.Should().ThrowAsync<IOException>();
        var interrupted = await fixture.Repository.GetItemAsync("item-1", timeout.Token);
        interrupted!.TransactionsCursor.Should().BeNull();
        interrupted.TransactionsSyncIncomplete.Should().BeTrue();
        (await fixture.FundAccounts.GetBankStatementLinesAsync(accountId)).Should().HaveCount(2);

        fixture.Client.TransactionPage = _ => throw new InvalidOperationException("A retained window must replay offline.");
        var restartedAccounts = new InMemoryFundAccountService(Path.Combine(dataRoot, "fund-accounts.json"));
        var restarted = new PlaidWorkstationService(fixture.Client,
            new FilePlaidConnectionRepository(dataRoot, durableWriter), fixture.CredentialStore,
            PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, restartedAccounts);
        await restarted.SyncItemAsync(request, timeout.Token);

        fixture.Client.RequestedCursors.Should().ContainSingle();
        var lines = await restartedAccounts.GetBankStatementLinesAsync(accountId);
        lines.Should().HaveCount(2);
        lines.Sum(line => line.Amount).Should().Be(74.90m);
        var completed = await fixture.Repository.GetItemAsync("item-1", timeout.Token);
        completed!.TransactionsCursor.Should().Be("cursor-2");
        completed.TransactionsSyncIncomplete.Should().BeFalse();
    }

    [Fact]
    public async Task SyncItem_PendingCardChargeReplacedByPostedTransaction_EntersBookedCashFlowOnlyOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("pending", false,
            [BankTransaction("card-authorization", 20m) with { Pending = true }], [], [], "req-auth");

        var pending = await fixture.Service.SyncItemAsync(request, timeout.Token);

        pending.BankStatementLinesIngested.Should().Be(0);
        (await fixture.FundAccounts.GetBankStatementLinesAsync(accountId)).Should().BeEmpty();
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("posted", false,
            [BankTransaction("settled-charge", 24m) with { Date = new DateOnly(2026, 6, 1), AuthorizedDate = new DateOnly(2026, 5, 30) }], [], ["card-authorization"], "req-posted")
        {
            Removed = [new PlaidRemovedTransactionDto("card-authorization", "plaid-account-1")]
        };

        await fixture.Service.SyncItemAsync(request, timeout.Token);

        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(accountId);
        var booked = BankStatementClosingBalanceAuthority.SelectAuthoritativeLines(lines)!.Should().ContainSingle().Which;
        booked.Reference.Should().Be("settled-charge");
        booked.Amount.Should().Be(-24m);
        booked.ValueDate.Should().Be(new DateOnly(2026, 6, 1));
        booked.ClosingBalance.Should().BeNull();
    }

    [Fact]
    public async Task SyncItem_InitialItemStillPreparing_RetainsIncompleteStatusUntilAnUpdateArrives()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var request = new PlaidSyncRequest("item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false);
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("", false, [], [], [], "req-not-ready");

        var sync = () => fixture.Service.SyncItemAsync(request, timeout.Token);

        await sync.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not ready*");
        var item = await fixture.Repository.GetItemAsync("item-1", timeout.Token);
        item!.TransactionsCursor.Should().BeNull();
        item.TransactionsSyncIncomplete.Should().BeTrue();
        (await fixture.FundAccounts.GetBankStatementLinesAsync(accountId)).Should().BeEmpty();

        fixture.Client.NextSync = null;
        await fixture.Service.SyncItemAsync(request, timeout.Token);

        (await fixture.Repository.GetItemAsync("item-1", timeout.Token))!.TransactionsSyncIncomplete.Should().BeFalse();
        (await fixture.FundAccounts.GetBankStatementLinesAsync(accountId)).Should().HaveCount(2);
    }

    [Fact]
    public async Task SyncItem_FirstCorrectionAfterUpgrade_ReplacesLegacyPlaidLineWithoutDuplicatingCashFlow()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        var batchId = Guid.NewGuid();
        var date = new DateOnly(2026, 5, 31);
        // A retained pre-upgrade MD5-based line id for the exact source identity "plaid-bank-line:txn-1".
        var legacyLineId = Guid.Parse("5d28c62f-8bb7-c575-9b7e-ec168ea31c9c");
        await fixture.FundAccounts.IngestBankStatementAsync(new IngestBankStatementRequest(batchId, accountId,
            date, "Plaid", "Plaid transactions/sync import",
            [new BankStatementLineDto(legacyLineId, batchId, accountId, date, date, -25.10m, "USD", "debit",
                "Coffee", "txn-1", null)], "operator", IsBackfill: true, IsTransactionFeed: true), timeout.Token);
        await fixture.Repository.UpdateTransactionsCursorAsync("item-1", "pre-upgrade", DateTimeOffset.UtcNow, timeout.Token);
        fixture.Client.NextSync = new PlaidTransactionsSyncResult("corrected", false, [],
            [BankTransaction("txn-1", 27.10m)], [], "req-correction");

        await fixture.Service.SyncItemAsync(new PlaidSyncRequest(
            "item-1", SyncBalances: false, SyncInvestments: false, SyncIdentity: false), timeout.Token);

        fixture.Client.RequestedCursors.Should().ContainSingle().Which.Should().Be("pre-upgrade");
        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(accountId);
        var current = lines.Should().ContainSingle().Which;
        current.Reference.Should().Be("txn-1");
        current.LineId.Should().NotBe(legacyLineId);
        current.Amount.Should().Be(-27.10m);
    }

    private static PlaidTransactionDto BankTransaction(string id, decimal amount, string account = "plaid-account-1")
        => new(id, account, new DateOnly(2026, 5, 31), null, amount, "USD", "Bank activity", null, null, null, false, null);

    private static async Task<Guid> LinkBankAccountAsync(PlaidFixture fixture)
    {
        var account = await fixture.FundAccounts.CreateAccountAsync(new CreateAccountRequest(
            fixture.EntityId, AccountTypeDto.Bank, "BANK-PLAID", "Operating cash", "USD", DateTimeOffset.UtcNow, "test",
            BankDetails: new BankAccountDetailsDto(null, "Plaid Test Bank", null, null, null, null, null, null, null, null, null)));
        await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token", "ins_1", "Plaid Test Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Operating Cash", null, "6789", "depository", "checking",
                MeridianAccountId: account.AccountId)], "operator"));
        return account.AccountId;
    }

    [Fact]
    public async Task SearchInstitutions_UsesStoredPlaidCredentialsAndReturnsSupportedInstitutions()
    {
        var fixture = await PlaidFixture.CreateAsync();

        var result = await fixture.Service.SearchInstitutionsAsync(
            "Chase",
            [PlaidProductDto.Transactions, PlaidProductDto.Auth],
            ["US"]);

        result.Query.Should().Be("Chase");
        result.Institutions.Should().ContainSingle(institution =>
            institution.InstitutionId == "ins_3" &&
            institution.Name == "Chase" &&
            institution.Products.Contains(PlaidProductDto.Transactions));
        fixture.Client.LastInstitutionSearchQuery.Should().Be("Chase");
        fixture.Client.LastInstitutionSearchProducts.Should().Equal(PlaidProductDto.Transactions, PlaidProductDto.Auth);
        fixture.Client.LastInstitutionSearchCountryCodes.Should().Equal("US");
    }

    [Fact]
    public async Task CreateLinkToken_CarriesSelectedInstitutionIntoSandboxLinkRequest()
    {
        var fixture = await PlaidFixture.CreateAsync();

        var result = await fixture.Service.CreateLinkTokenAsync(new PlaidLinkTokenRequest(
            "operator-1",
            Products: [PlaidProductDto.Transactions, PlaidProductDto.Auth],
            CountryCodes: ["US"],
            InstitutionId: "ins_3",
            InstitutionName: "Chase"));

        result.LinkToken.Should().Be("link-sandbox");
        result.InstitutionId.Should().Be("ins_3");
        result.InstitutionName.Should().Be("Chase");
        result.Environment.Should().Be(PlaidEnvironmentDto.Sandbox);
        fixture.Client.LastLinkTokenRequest?.InstitutionId.Should().Be("ins_3");
        fixture.Client.LastLinkTokenRequest?.InstitutionName.Should().Be("Chase");
        fixture.Client.LastLinkTokenRequest?.Products.Should().Equal(PlaidProductDto.Transactions, PlaidProductDto.Auth);
    }

    [Fact]
    public async Task CreateSandboxTransfer_RequiresApprovedPaymentBeforePlaidAuthorization()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        await fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token",
            "ins_1",
            "Plaid Test Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Operating Cash", null, "6789", "depository", "checking", EntityId: fixture.EntityId)],
            "operator"));
        var pending = await fixture.Banking.InitiatePaymentAsync(
            fixture.EntityId,
            new InitiatePaymentRequest(42m, DateOnly.FromDateTime(DateTime.UtcNow), "wire-1", "Plaid transfer test", "USD",
                Direction: PaymentDirection.Credit, ExternalBankAccountId: "plaid-account-1"));

        var blocked = await fixture.Service.CreateSandboxTransferAsync(new PlaidTransferRequest(
            "item-1",
            "plaid-account-1",
            pending.PendingPaymentId,
            fixture.EntityId,
            42m,
            "USD",
            "credit",
            "ccd",
            "operator"));

        blocked.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        fixture.Client.AuthorizeCalls.Should().Be(0);

        await fixture.Banking.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("approved", "reviewer"));
        await SyncIdentityAsync(fixture);

        var created = await fixture.Service.CreateSandboxTransferAsync(new PlaidTransferRequest(
            "item-1",
            "plaid-account-1",
            pending.PendingPaymentId,
            fixture.EntityId,
            42m,
            "USD",
            "credit",
            "ccd",
            "operator"));

        created.Status.Should().Be(PlaidTransferStatusDto.Created);
        created.AuthorizationId.Should().Be("auth-1");
        created.TransferId.Should().Be("transfer-1");
        fixture.Client.AuthorizeCalls.Should().Be(1);
    }

    [Fact]
    public async Task CreateTransfer_RefusesWhenStoredCredentialEnvironmentDisagreesWithOptions()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true, credentialEnvironment: "production");
        var paymentId = await ApprovedPaymentAsync(fixture);

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain("Production").And.Contain("Sandbox");
        fixture.Client.AuthorizeCalls.Should().Be(0);
        fixture.Client.CreateCalls.Should().Be(0);
    }

    [Fact]
    public async Task CreateTransfer_RefusesUnrecognisedStoredEnvironmentInsteadOfAssumingSandbox()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        var paymentId = await ApprovedPaymentAsync(fixture);
        // The file store normalises environments on save, so model another store implementation that
        // surfaces an unrecognised value: the transfer path must refuse it, not map it to Sandbox.
        var store = Substitute.For<IProviderCredentialStore>();
        store.ReadForProviderAsync("plaid", Arg.Any<CancellationToken>()).Returns(new ProviderCredentialReadResult(
            "plaid",
            default,
            new Dictionary<string, string> { ["ClientId"] = "client-id", ["Secret"] = "secret" },
            "prod-eu",
            ExternalAccountId: null,
            SavedAt: null,
            LastVerifiedAt: null,
            LastSuccessfulAt: null,
            LastFailureAt: null,
            LastError: null,
            AuditMetadata: new Dictionary<string, string>()));
        var service = new PlaidWorkstationService(
            fixture.Client,
            fixture.Repository,
            store,
            PlaidOptions.Default with { EnableTransfers = true },
            NullLogger<PlaidWorkstationService>.Instance,
            fixture.FundAccounts,
            fixture.Banking);

        var result = await service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain("not recognised");
        fixture.Client.AuthorizeCalls.Should().Be(0);
    }

    [Fact]
    public async Task CreateTransfer_BlocksProductionWithoutLiveTransfersEvenWhenEnvironmentsAgree()
    {
        var fixture = await PlaidFixture.CreateAsync(
            enableTransfers: true,
            credentialEnvironment: "production",
            options: PlaidOptions.Default with
            {
                Environment = PlaidEnvironmentDto.Production,
                EnableTransfers = true,
                EnableLiveTransfers = false
            });
        await LinkAccountAsync(fixture);
        await SyncIdentityAsync(fixture);
        var paymentId = await ApprovedPaymentAsync(fixture);

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Environment.Should().Be(PlaidEnvironmentDto.Production);
        result.Message.Should().Contain("live transfers are blocked");
        fixture.Client.AuthorizeCalls.Should().Be(0);
    }

    [Fact]
    public async Task CreateTransfer_RefusesSecondTransferForTheSamePayment()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        await LinkAccountAsync(fixture);
        await SyncIdentityAsync(fixture);
        var paymentId = await ApprovedPaymentAsync(fixture);

        var first = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));
        var second = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        first.Status.Should().Be(PlaidTransferStatusDto.Created);
        second.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        second.Message.Should().Contain("already been authorized, created, or left uncertain");
        fixture.Client.AuthorizeCalls.Should().Be(1);
        fixture.Client.CreateCalls.Should().Be(1);

        var history = await fixture.Repository.GetTransfersForPaymentAsync(paymentId);
        history.Select(static record => record.Status)
            .Should().Equal(PlaidTransferStatusDto.Authorized, PlaidTransferStatusDto.Created);
    }

    [Fact]
    public async Task CreateTransfer_RecordsUncertainWhenCreateFailsAfterAuthorizationAndNeverRetries()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        await LinkAccountAsync(fixture);
        await SyncIdentityAsync(fixture);
        var paymentId = await ApprovedPaymentAsync(fixture);
        fixture.Client.CreateTransferException = new HttpRequestException("connection reset after send");

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Uncertain);
        result.AuthorizationId.Should().Be("auth-1");
        result.Message.Should().Contain("Reconcile");
        fixture.Client.CreateCalls.Should().Be(1);

        fixture.Client.CreateTransferException = null;
        var retry = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        retry.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        fixture.Client.AuthorizeCalls.Should().Be(1);
        fixture.Client.CreateCalls.Should().Be(1);
        var history = await fixture.Repository.GetTransfersForPaymentAsync(paymentId);
        history.Select(static record => record.Status)
            .Should().Equal(PlaidTransferStatusDto.Authorized, PlaidTransferStatusDto.Uncertain);
    }

    [Fact]
    public async Task CreateTransfer_UsesAccountHolderLegalNameAndPaymentDerivedIdempotencyKey()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        await LinkAccountAsync(fixture);
        await SyncIdentityAsync(fixture);
        var paymentId = await ApprovedPaymentAsync(fixture);

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId) with { RequestedBy = "operator-jane" });

        result.Status.Should().Be(PlaidTransferStatusDto.Created);
        result.IdempotencyKey.Should().Be($"meridian-pay-{paymentId:N}");
        fixture.Client.LastAuthorizationContext.Should().NotBeNull();
        fixture.Client.LastAuthorizationContext!.LegalName.Should().Be("Meridian Ops");
        fixture.Client.LastAuthorizationContext.IdempotencyKey.Should().Be(PlaidWorkstationService.BuildTransferIdempotencyKey(paymentId));
        fixture.Client.LastAuthorizationContext.IdempotencyKey.Length.Should().BeLessThanOrEqualTo(PlaidHttpClient.MaxIdempotencyKeyLength);
    }

    [Theory]
    [InlineData(PlaidItemStatusDto.PendingMapping)]
    [InlineData(PlaidItemStatusDto.ExchangeIncomplete)]
    public async Task CreateTransfer_PendingItemBlocksEvenAnApprovedPayment(PlaidItemStatusDto status)
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        await LinkAccountAsync(fixture);
        await SyncIdentityAsync(fixture);
        var item = await fixture.Repository.GetItemAsync("item-1");
        await fixture.Repository.UpsertItemAsync(item! with { Status = status, PendingExternalAccountId = "institution" }, []);
        var paymentId = await ApprovedPaymentAsync(fixture);

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain(status.ToString());
        fixture.Client.AuthorizeCalls.Should().Be(0);
    }

    [Fact]
    public async Task CreateTransfer_BlocksWhenAccountHolderNameIsUnknown()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        await LinkAccountAsync(fixture);
        var paymentId = await ApprovedPaymentAsync(fixture);

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain("legal name is unknown");
        fixture.Client.AuthorizeCalls.Should().Be(0);
    }

    [Fact]
    public async Task CreateTransfer_BlocksAccountThatDoesNotBelongToTheItem()
    {
        var fixture = await PlaidFixture.CreateAsync(enableTransfers: true);
        await LinkAccountAsync(fixture);
        await SyncIdentityAsync(fixture);
        var paymentId = await ApprovedPaymentAsync(fixture, accountId: "someone-elses-account");

        var result = await fixture.Service.CreateSandboxTransferAsync(
            TransferRequest(fixture, paymentId) with { PlaidAccountId = "someone-elses-account" });

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain("does not belong to the requested Plaid item");
        fixture.Client.AuthorizeCalls.Should().Be(0);
    }

    private static Task LinkAccountAsync(PlaidFixture fixture)
        => fixture.Service.ExchangePublicTokenAsync(new PlaidPublicTokenExchangeRequest(
            "public-sandbox-token",
            "ins_1",
            "Plaid Test Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Operating Cash", null, "6789", "depository", "checking", EntityId: fixture.EntityId)],
            "operator"));

    private static Task SyncIdentityAsync(PlaidFixture fixture)
        => fixture.Service.SyncItemAsync(new PlaidSyncRequest(
            "item-1",
            SyncBalances: false,
            SyncTransactions: false,
            SyncInvestments: false,
            SyncIdentity: true));

    private static async Task<Guid> ApprovedPaymentAsync(
        PlaidFixture fixture,
        PaymentDirection? direction = PaymentDirection.Credit,
        string? accountId = "plaid-account-1")
    {
        var pending = await fixture.Banking.InitiatePaymentAsync(
            fixture.EntityId,
            new InitiatePaymentRequest(42m, DateOnly.FromDateTime(DateTime.UtcNow), "wire-1", "Plaid transfer test", "USD",
                Direction: direction, ExternalBankAccountId: accountId));
        await fixture.Banking.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("approved", "reviewer"));
        return pending.PendingPaymentId;
    }

    private static PlaidTransferRequest TransferRequest(PlaidFixture fixture, Guid paymentId)
        => new("item-1", "plaid-account-1", paymentId, fixture.EntityId, 42m, "USD", "credit", "ccd", "operator");

    [Fact]
    public async Task ExchangeEndpoint_ReplacesForgedActorInRetainedCredentialAudit()
    {
        var fixture = await PlaidFixture.CreateAsync();
        await using var app = await CreateEndpointAppAsync(fixture, true);
        var request = new PlaidPublicTokenExchangeRequest("public-token", "ins_1", "Test Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Cash", null, "1234", "depository", "checking")], "forged-operator");
        var response = await app.GetTestClient().PostAsync(UiApiRoutes.PlaidPublicTokenExchange,
            new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var auditPath = Path.Combine(Path.GetDirectoryName(fixture.CredentialStore.VaultPath)!, "provider-credentials.audit.jsonl");
        var audit = JsonSerializer.Deserialize<JsonElement>((await File.ReadAllLinesAsync(auditPath)).Last());
        audit.GetProperty("actor").GetString().Should().Be("plaid-http-operator");
    }

    [Fact]
    public async Task LinkTokenEndpoint_ReplacesForgedUserIdWithSessionActor()
    {
        var fixture = await PlaidFixture.CreateAsync();
        await using var app = await CreateEndpointAppAsync(fixture, true);
        // The browser used to send the workstation desk label ("Meridian Operator") as userId.
        var request = new PlaidLinkTokenRequest(UserId: "Meridian Operator", InstitutionId: "ins_1", InstitutionName: "Test Bank");
        var response = await app.GetTestClient().PostAsync(UiApiRoutes.PlaidLinkToken,
            new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        fixture.Client.LastLinkTokenRequest!.UserId.Should().Be("plaid-http-operator");
    }

    [Theory]
    [InlineData("exchange")]
    [InlineData("link")]
    [InlineData("sync")]
    [InlineData("transfer")]
    public async Task PlaidMutation_RejectsMissingActorDespitePermissionsAndForgedRequest(string operation)
    {
        var fixture = await PlaidFixture.CreateAsync();
        await using var app = await CreateEndpointAppAsync(fixture, false);
        var path = operation switch
        {
            "exchange" => UiApiRoutes.PlaidPublicTokenExchange,
            "link" => UiApiRoutes.PlaidLinkToken,
            "sync" => UiApiRoutes.PlaidItemSync.Replace("{itemId}", "item-1"),
            _ => UiApiRoutes.PlaidSandboxTransfer
        };
        var before = await File.ReadAllBytesAsync(fixture.CredentialStore.VaultPath);
        var response = await app.GetTestClient().PostAsync(path, new StringContent(
            """{"publicToken":"public-token","userId":"forged-operator","requestedBy":"forged-operator"}""", Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await File.ReadAllBytesAsync(fixture.CredentialStore.VaultPath)).Should().Equal(before);
        (await fixture.Repository.ListItemsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Webhook_RejectsOversizedRequestsAndLimitsRepeatedAttempts()
    {
        await using var app = await CreateEndpointAppAsync(await PlaidFixture.CreateAsync(), false);
        using var client = app.GetTestClient();
        using var oversized = new ByteArrayContent(new byte[65537]);
        var response = await client.PostAsync(UiApiRoutes.PlaidWebhook, oversized);
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        using var streamed = new HttpRequestMessage(HttpMethod.Post, UiApiRoutes.PlaidWebhook)
        {
            Content = new ByteArrayContent(new byte[65537])
        };
        streamed.Headers.TransferEncodingChunked = true;
        (await client.SendAsync(streamed)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        for (int i = 2; i < 60; i++)
        {
            using var attempt = await client.PostAsync(UiApiRoutes.PlaidWebhook, new StringContent("{}"));
            attempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        (await client.PostAsync(UiApiRoutes.PlaidWebhook, new StringContent("{}"))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(UserPermission.ViewTrades, true)]
    [InlineData(UserPermission.ManageCredentials, false)]
    public async Task ReviewListsRequireLinkManagementAndCompanyBeforeResolvingServices(UserPermission permission, bool company)
    {
        await using var app = await CreateEndpointAppAsync(await PlaidFixture.CreateAsync(), true,
            permission: permission, includeCompany: company);
        using var http = app.GetTestClient();
        foreach (var route in new[] { UiApiRoutes.PlaidPendingLinks, UiApiRoutes.PlaidInvestmentReviews })
        {
            using var response = await http.GetAsync(route);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    private static async Task<WebApplication> CreateEndpointAppAsync(
        PlaidFixture fixture, bool includeActor, IPlaidIngestionService? ingestionService = null, IPlaidTransferService? transferService = null,
        UserPermission permission = UserPermission.ManageCredentials | UserPermission.ManageDirectLending, bool includeCompany = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IPlaidIngestionService>(ingestionService ?? fixture.Service);
        builder.Services.AddSingleton<IPlaidTransferService>(transferService ?? fixture.Service);
        builder.Services.AddSingleton(PlaidOptions.Default);
        builder.Services.AddMutationRateLimiter(forceEnable: true);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "plaid-test-tenant";
            if (includeCompany)
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "plaid-test-company";
            if (includeActor)
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "plaid-http-operator";
            await next();
        });
        app.UseRateLimiter();
        app.MapPlaidEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }

    private sealed class PlaidFixture
    {
        private PlaidFixture(
            string root,
            FileProviderCredentialStore credentialStore,
            FilePlaidConnectionRepository repository,
            InMemoryFundAccountService fundAccounts,
            InMemoryBankingService banking,
            FakePlaidClient client,
            PlaidWorkstationService service,
            Guid entityId)
        {
            Root = root;
            CredentialStore = credentialStore;
            Repository = repository;
            FundAccounts = fundAccounts;
            Banking = banking;
            Client = client;
            Service = service;
            EntityId = entityId;
        }

        public string Root { get; }
        public FileProviderCredentialStore CredentialStore { get; }
        public FilePlaidConnectionRepository Repository { get; }
        public InMemoryFundAccountService FundAccounts { get; }
        public InMemoryBankingService Banking { get; }
        public FakePlaidClient Client { get; }
        public PlaidWorkstationService Service { get; }
        public Guid EntityId { get; }

        public static async Task<PlaidFixture> CreateAsync(
            bool enableTransfers = false,
            string credentialEnvironment = "sandbox",
            PlaidOptions? options = null,
            bool persistFundAccounts = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "plaid", Guid.NewGuid().ToString("N"));
            var dataRoot = Path.Combine(root, "data");
            Directory.CreateDirectory(dataRoot);
            var credentials = new FileProviderCredentialStore(dataRoot);
            await credentials.SaveAsync(new ProviderCredentialSaveRequest(
                "plaid",
                new Dictionary<string, string?>
                {
                    ["ClientId"] = "client-id",
                    ["Secret"] = "secret"
                },
                Environment: credentialEnvironment,
                Actor: "test"));
            var repository = new FilePlaidConnectionRepository(dataRoot, new AtomicFileWriterAdapter());
            var fundAccounts = new InMemoryFundAccountService(persistFundAccounts ? Path.Combine(dataRoot, "fund-accounts.json") : null);
            var banking = new InMemoryBankingService();
            var client = new FakePlaidClient();
            var service = new PlaidWorkstationService(
                client,
                repository,
                credentials,
                options ?? PlaidOptions.Default with { EnableTransfers = enableTransfers },
                NullLogger<PlaidWorkstationService>.Instance,
                fundAccounts,
                banking);
            return new PlaidFixture(root, credentials, repository, fundAccounts, banking, client, service, Guid.NewGuid());
        }
    }

    private sealed class FakePlaidClient : IPlaidClient
    {
        public int AuthorizeCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public PlaidLinkTokenRequest? LastLinkTokenRequest { get; private set; }
        public string? LastInstitutionSearchQuery { get; private set; }
        public IReadOnlyList<PlaidProductDto> LastInstitutionSearchProducts { get; private set; } = [];
        public IReadOnlyList<string> LastInstitutionSearchCountryCodes { get; private set; } = [];

        public Task<PlaidLinkTokenResponse> CreateLinkTokenAsync(PlaidClientCredentials credentials, PlaidLinkTokenRequest request, CancellationToken ct = default)
        {
            LastLinkTokenRequest = request;
            return Task.FromResult(new PlaidLinkTokenResponse(
                "link-sandbox",
                DateTimeOffset.UtcNow.AddMinutes(30),
                "req-link",
                request.Products ?? [],
                request.InstitutionId,
                request.InstitutionName,
                credentials.Environment));
        }

        public string? LastRenewalToken { get; private set; }
        public PlaidItemAccessState NextAccess { get; set; } = new(null, null);
        public bool LastSelectedAccounts { get; private set; }
        public IReadOnlyList<string> SharedAccounts { get; set; } = ["plaid-account-1"];
        public string SignedInItemId { get; set; } = "item-1";

        public Task<IReadOnlyList<string>> GetSharedAccountIdsAsync(PlaidClientCredentials credentials, string accessToken, string itemId, CancellationToken ct = default)
            => Task.FromResult(SharedAccounts);

        public Task<PlaidLinkTokenResponse> CreateUpdateLinkTokenAsync(PlaidClientCredentials credentials, string accessToken, PlaidLinkTokenRequest request, bool selectAccounts, CancellationToken ct = default)
        {
            LastRenewalToken = accessToken;
            LastSelectedAccounts = selectAccounts;
            return CreateLinkTokenAsync(credentials, request, ct);
        }

        public Task<PlaidItemAccessState> GetItemAccessAsync(PlaidClientCredentials credentials, string accessToken, string itemId, CancellationToken ct = default)
        {
            LastRenewalToken = accessToken;
            return Task.FromResult(NextAccess);
        }

        public Task<PlaidInstitutionSearchResult> SearchInstitutionsAsync(
            PlaidClientCredentials credentials,
            string query,
            IReadOnlyList<PlaidProductDto>? products = null,
            IReadOnlyList<string>? countryCodes = null,
            CancellationToken ct = default)
        {
            LastInstitutionSearchQuery = query;
            LastInstitutionSearchProducts = products ?? [];
            LastInstitutionSearchCountryCodes = countryCodes ?? [];
            return Task.FromResult(new PlaidInstitutionSearchResult(
                query,
                [
                    new PlaidInstitutionDto(
                        "ins_3",
                        "Chase",
                        [PlaidProductDto.Transactions, PlaidProductDto.Auth, PlaidProductDto.Identity],
                        ["US"],
                        "https://www.chase.com",
                        "#117ACA",
                        Logo: null)
                ],
                "req-institutions"));
        }

        public Task<(string ItemId, string AccessToken, string? RequestId)> ExchangePublicTokenAsync(PlaidClientCredentials credentials, string publicToken, CancellationToken ct = default)
            => Task.FromResult<(string ItemId, string AccessToken, string? RequestId)>((SignedInItemId, "access-token-1", "req-exchange"));

        public IReadOnlyList<PlaidBalanceDto>? NextBalances { get; set; }

        public Task<IReadOnlyList<PlaidBalanceDto>> GetBalancesAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlaidBalanceDto>>(NextBalances ?? [
                new PlaidBalanceDto("plaid-account-1", 1200m, 1250.25m, "USD", DateTimeOffset.UtcNow, true) { AccountType = "depository" }
            ]);

        /// <summary>The next incremental delivery; null returns the initial two-transaction sync.</summary>
        public PlaidTransactionsSyncResult? NextSync { get; set; }

        public Func<string?, PlaidTransactionsSyncResult>? TransactionPage { get; set; }
        public List<string?> RequestedCursors { get; } = [];

        public Task<PlaidTransactionsSyncResult> SyncTransactionsAsync(PlaidClientCredentials credentials, string accessToken, string? cursor, CancellationToken ct = default)
        {
            RequestedCursors.Add(cursor);
            return Task.FromResult(TransactionPage?.Invoke(cursor) ?? NextSync ?? new PlaidTransactionsSyncResult(
                "cursor-2",
                false,
                [
                    new PlaidTransactionDto("txn-1", "plaid-account-1", new DateOnly(2026, 5, 31), null, 25.10m, "USD", "Coffee", "Coffee", "Food", "in store", false, "place"),
                    new PlaidTransactionDto("txn-2", "plaid-account-1", new DateOnly(2026, 5, 31), null, -100.00m, "USD", "Refund", null, "Refund", "other", false, "special")
                ],
                [],
                [],
                "req-txn"));
        }

        public Task<PlaidInvestmentsSnapshot> GetInvestmentsAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct = default)
            => Task.FromResult(new PlaidInvestmentsSnapshot(
                [new PlaidInvestmentHoldingDto("plaid-account-1", "sec-1", "SPY", "SPDR S&P 500 ETF", 2m, 1000m, "USD", DateTimeOffset.UtcNow)],
                [new PlaidInvestmentTransactionDto("inv-txn-1", "plaid-account-1", "sec-1", new DateOnly(2026, 5, 30), "Buy SPY", "buy", 2m, 1000m, "USD")],
                "req-invest"));

        public Task<IReadOnlyList<PlaidIdentitySnapshot>> GetIdentityAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlaidIdentitySnapshot>>([
                new PlaidIdentitySnapshot("plaid-account-1", "Meridian Ops", null, null, "verified", DateTimeOffset.UtcNow)
            ]);

        public PlaidTransferAuthorizationContext? LastAuthorizationContext { get; private set; }
        public Exception? CreateTransferException { get; set; }
        public string AuthorizationId { get; set; } = "auth-1";

        public int TransferReads { get; private set; }
        public string TransferStatus { get; set; } = "pending";
        public Func<PlaidTransferObservation, PlaidTransferObservation>? TransferObservation { get; set; }

        /// <summary>The transfer Plaid holds for the authorization, or null when Plaid does not find one.</summary>
        public string? TransferForAuthorization { get; set; }

        /// <summary>Any other failure to read a transfer, which says nothing about whether it exists.</summary>
        public Exception? TransferReadException { get; set; }

        public Func<Task>? DuringTransferRead { get; set; }

        public Task<PlaidTransferObservation> GetTransferByAuthorizationAsync(PlaidClientCredentials credentials, string authorizationId, CancellationToken ct = default)
            => ReadAsync(authorizationId == "auth-1" ? TransferForAuthorization : null);

        public Task<PlaidTransferObservation> GetTransferAsync(PlaidClientCredentials credentials, string transferId, CancellationToken ct = default)
            => ReadAsync(transferId);

        private async Task<PlaidTransferObservation> ReadAsync(string? transferId)
        {
            TransferReads++;
            if (DuringTransferRead is { } during)
                await during();
            if (TransferReadException is { } exception)
                throw exception;
            if (transferId is null)
                throw new PlaidTransferNotFoundException();
            var observed = new PlaidTransferObservation(transferId, TransferStatus, "auth-1", "plaid-account-1", "credit", 42m);
            return TransferObservation?.Invoke(observed) ?? observed;
        }

        public Task<(string AuthorizationId, bool Approved, string? DecisionRationale)> AuthorizeTransferAsync(PlaidClientCredentials credentials, string accessToken, PlaidTransferRequest request, PlaidTransferAuthorizationContext context, CancellationToken ct = default)
        {
            AuthorizeCalls++;
            LastAuthorizationContext = context;
            return Task.FromResult((AuthorizationId, true, (string?)null));
        }

        public Task<(string TransferId, string Status)> CreateTransferAsync(PlaidClientCredentials credentials, string accessToken, PlaidTransferRequest request, string authorizationId, CancellationToken ct = default)
        {
            CreateCalls++;
            return CreateTransferException is { } exception
                ? Task.FromException<(string TransferId, string Status)>(exception)
                : Task.FromResult(("transfer-1", "pending"));
        }
    }
}
