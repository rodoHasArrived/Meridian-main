using Meridian.Storage.Archival;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Meridian.Contracts.Api;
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

public sealed class PlaidWorkstationServiceTests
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
        balances.Should().ContainSingle(snapshot => snapshot.Source == "PlaidBalance" && snapshot.CashBalance == 1250.25m);
        var lines = await fixture.FundAccounts.GetBankStatementLinesAsync(account.AccountId);
        lines.Should().HaveCount(2);
        lines.Should().Contain(line => line.Reference == "txn-1" && line.Amount == -25.10m);
        lines.Should().Contain(line => line.Reference == "txn-2" && line.Amount == 100.00m);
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
            new InitiatePaymentRequest(42m, DateOnly.FromDateTime(DateTime.UtcNow), "wire-1", "Plaid transfer test", "USD"));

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
        var paymentId = await ApprovedPaymentAsync(fixture);

        var result = await fixture.Service.CreateSandboxTransferAsync(
            TransferRequest(fixture, paymentId) with { PlaidAccountId = "someone-elses-account" });

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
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

    private static async Task<Guid> ApprovedPaymentAsync(PlaidFixture fixture)
    {
        var pending = await fixture.Banking.InitiatePaymentAsync(
            fixture.EntityId,
            new InitiatePaymentRequest(42m, DateOnly.FromDateTime(DateTime.UtcNow), "wire-1", "Plaid transfer test", "USD"));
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

    private static async Task<WebApplication> CreateEndpointAppAsync(PlaidFixture fixture, bool includeActor)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IPlaidIngestionService>(fixture.Service);
        builder.Services.AddSingleton<IPlaidTransferService>(fixture.Service);
        builder.Services.AddSingleton(PlaidOptions.Default);
        builder.Services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
            _ => RateLimitPartition.GetNoLimiter<string>("test")));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ManageCredentials | UserPermission.ManageDirectLending;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "plaid-test-tenant";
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
            PlaidOptions? options = null)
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
            var fundAccounts = new InMemoryFundAccountService();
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
            => Task.FromResult<(string ItemId, string AccessToken, string? RequestId)>(("item-1", "access-token-1", "req-exchange"));

        public Task<IReadOnlyList<PlaidBalanceDto>> GetBalancesAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlaidBalanceDto>>([
                new PlaidBalanceDto("plaid-account-1", 1200m, 1250.25m, "USD", DateTimeOffset.UtcNow, true)
            ]);

        /// <summary>The next incremental delivery; null returns the initial two-transaction sync.</summary>
        public PlaidTransactionsSyncResult? NextSync { get; set; }

        public Task<PlaidTransactionsSyncResult> SyncTransactionsAsync(PlaidClientCredentials credentials, string accessToken, string? cursor, CancellationToken ct = default)
            => Task.FromResult(NextSync ?? new PlaidTransactionsSyncResult(
                "cursor-2",
                false,
                [
                    new PlaidTransactionDto("txn-1", "plaid-account-1", new DateOnly(2026, 5, 31), null, 25.10m, "USD", "Coffee", "Coffee", "Food", "in store", false, "place"),
                    new PlaidTransactionDto("txn-2", "plaid-account-1", new DateOnly(2026, 5, 31), null, -100.00m, "USD", "Refund", null, "Refund", "other", false, "special")
                ],
                [],
                [],
                "req-txn"));

        public Task<PlaidInvestmentsSnapshot> GetInvestmentsAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct = default)
            => Task.FromResult(new PlaidInvestmentsSnapshot(
                [new PlaidInvestmentHoldingDto("plaid-account-1", "sec-1", "SPY", "SPDR S&P 500 ETF", 2m, 1000m, "USD", DateTimeOffset.UtcNow)],
                [new PlaidInvestmentTransactionDto("inv-txn-1", "plaid-account-1", "sec-1", new DateOnly(2026, 5, 30), "Buy SPY", "buy", 2m, 1000m, "USD")],
                "req-invest"));

        public Task<IReadOnlyList<PlaidIdentitySnapshot>> GetIdentityAsync(PlaidClientCredentials credentials, string accessToken, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlaidIdentitySnapshot>>([
                new PlaidIdentitySnapshot("plaid-account-1", "Meridian Ops", null, null, "verified", DateTimeOffset.UtcNow)
            ]);

        public int CreateCalls { get; private set; }
        public PlaidTransferAuthorizationContext? LastAuthorizationContext { get; private set; }
        public Exception? CreateTransferException { get; set; }

        public Task<(string AuthorizationId, bool Approved, string? DecisionRationale)> AuthorizeTransferAsync(PlaidClientCredentials credentials, string accessToken, PlaidTransferRequest request, PlaidTransferAuthorizationContext context, CancellationToken ct = default)
        {
            AuthorizeCalls++;
            LastAuthorizationContext = context;
            return Task.FromResult(("auth-1", true, (string?)null));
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
