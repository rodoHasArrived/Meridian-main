using System.Diagnostics;
using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.ProviderSdk;
using Meridian.Strategies.Services;
using Meridian.Tests.TestHelpers;
using Meridian.Tests.Ui;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using ConfigStore = Meridian.Application.UI.ConfigStore;
using static Meridian.Tests.Infrastructure.Providers.Brokerage.BrokerageSnapshotSamples;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>Exercise the operator workflow against a real scoped vault with a synthetic HTTP boundary.</summary>
[Collection(AlpacaCredentialEnvironmentCollection.Name)]
public sealed partial class HostedSnapshotBrokerageTests : IDisposable
{
    private const string Tenant = "reader-owner";
    private const string Company = "owner-company";
    private const string Connection = "compare";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snapshot-brokers", Guid.NewGuid().ToString("N"));
    private readonly ProviderHttp _http = new();
    private static readonly IBClientPortalOptions AssignedGateway = new(Enabled: true, AllowSelfSignedCertificates: false)
    {
        AccountSyncBinding = new("ibkr-web", Tenant, Connection, "U1", "gateway", "assignment-one")
    };

    public HostedSnapshotBrokerageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("snaptrade", SnapAccount, "CAD", "live")]
    [InlineData("schwab", "1234", "USD", "live")]
    [InlineData("ibkr-web", "U1", "USD", "gateway")]
    public async Task OwnedConnection_VerifiesDiscoversAndComparesWithoutAffectingTotals(
        string provider, string account, string currency, string environment)
    {
        await using var host = await HostAsync(provider, account, environment);
        var lifecycle = host.GetRequiredService<ProviderConnectionLifecycleService>();
        var owned = lifecycle.ForConnection(Connection, Tenant, provider);
        var wrongTenant = () => lifecycle.ForConnection(Connection, "another-tenant", provider);
        wrongTenant.Should().Throw<UnauthorizedAccessException>();
        var row = await lifecycle.GetConnectionStatusForTenantAsync(Connection, Tenant);
        row.Health.Should().NotBe(ProviderContinuityHealthDto.Healthy);
        row.ActionHref.Should().Be($"/settings/providers/{provider}/setup");
        if (provider == "ibkr-web")
        {
            row.VerificationState.Should().Be(ProviderVerificationStateDto.NotVerified);
            row.CredentialFields.Should().BeEmpty();
            row.RecommendedAction.Should().Contain("Gateway");
        }
        else
        {
            row.CredentialFields!.Single(f => f.Name == "AccessToken").InputKind.Should().Be(ProviderCredentialInputKindDto.Password);
            if (provider == "schwab")
                row.CredentialFields!.Single(f => f.Name == "AccountCurrency").InputKind.Should().Be(ProviderCredentialInputKindDto.Text);
            await SaveAsync(owned, provider);
        }
        var result = await owned.VerifyAsync(provider);
        result.Success.Should().BeTrue(result.LastError);
        result.ExternalAccountId.Should().Be(account);

        var source = host.GetRequiredService<IConnectionBrokerageSyncSource>();
        await using var login = await source.OpenAsync(provider, new(Tenant, Connection, account, environment));
        login.Should().NotBeNull();
        login!.Activity.Should().BeNull();
        ProviderAccountCapabilityCatalog.ForFamily(provider).Select(item => item.Capability).Distinct()
            .Should().BeEquivalentTo([ProviderCapabilityKind.AccountBalances, ProviderCapabilityKind.AccountPositions]);
        login.Portfolio.Should().NotBeAssignableTo<IBrokerageGateway>();
        host.GetServices<IBrokeragePortfolioSync>().Should().NotContain(reader => reader.ProviderId == provider);
        host.GetKeyedService<IBrokerageGateway>(provider).Should().BeNull();
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        var found = await sync.DiscoverConnectionAccountsAsync(Connection, Tenant);
        found!.Status.Should().Be(ProviderConnectionAccountDiscoveryStatus.Found);
        found.Accounts.Should().ContainSingle().Which.ExternalAccountId.Should().Be(account);

        var id = Guid.NewGuid();
        await host.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(
            id, AccountTypeDto.Brokerage, id.ToString("N"), "Synthetic account", currency, DateTimeOffset.UtcNow.AddDays(-10), "tests"));
        (await sync.LinkAccountAsync(id, new(provider, account), tenantId: Tenant, companyId: Company)).Should().BeNull();
        (await sync.LinkAccountAsync(id, new(provider, account, ConnectionId: Connection), tenantId: "other", companyId: Company)).Should().BeNull();
        (await sync.LinkAccountAsync(id, new(provider, account, ConnectionId: Connection) { Environment = "paper" }, tenantId: Tenant, companyId: Company)).Should().BeNull();
        (await sync.LinkAccountAsync(id, new(provider, account, ConnectionId: Connection), tenantId: Tenant)).Should().BeNull();
        sync.HasSavedLink(id).Should().BeFalse();
        var link = await sync.LinkAccountAsync(id, new(provider, account, ConnectionId: Connection), tenantId: Tenant, companyId: Company);
        link.Should().NotBeNull();
        (await sync.LinkAccountAsync(id, new(provider, "elsewhere", ConnectionId: Connection), tenantId: Tenant, companyId: Company)).Should().BeNull();
        link!.ComparisonScope!.TenantId.Should().Be(Tenant);
        link.ComparisonScope.CompanyId.Should().Be(Company);
        var status = await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company);
        status.LinkId.Should().Be(link!.LinkId);
        status.PortfolioReceived.Should().BeTrue(string.Join(" ", status.Warnings));
        status.ActivityReceived.Should().BeFalse();
        status.CashTransactionsSupported.Should().BeFalse();
        (await sync.GetAccountingEvidenceAsync(id, CancellationToken.None)).Should().BeNull();
        status.ComparisonAsOf.Should().NotBeNull();
        var saved = await sync.GetActivityAsync(id, tenantId: Tenant, companyId: Company);
        saved!.Positions.Should().ContainSingle().Which.Symbol.Should().Be("HOLD");
        saved.Balance!.Currency.Should().Be(currency);
        var household = await sync.GetHouseholdAsync(provider,
            (ids, _) => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet()), passportTenantId: Tenant, passportCompanyId: Company);
        household.Accounts.Should().ContainSingle().Which.ComparisonAsOf.Should().Be(status.ComparisonAsOf);
        household.CurrencyTotals.Should().BeEmpty();
        var line = household.Positions.Should().ContainSingle().Which;
        line.ComparisonAsOf.Should().Be(status.ComparisonAsOf);
        line.QuantityValue!.ExactValue.Should().NotBeNull();
        var cash = household.Accounts.Single().CashValue!;
        cash.ExactValue.Should().NotBeNull();
        if (provider == "snaptrade")
        {
            decimal.Parse(cash.ExactValue!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(0m);
            line.MarketValueAmount!.ExactValue.Should().BeNull();
        }
        if (provider == "ibkr-web")
        {
            line.UnrealizedPnlValue!.ExactValue.Should().Be("0");
            status.ComparisonAsOf.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1754948718));
            status.IsStale.Should().BeTrue();
        }
        _http.Requests.Should().OnlyContain(row => row.Method == HttpMethod.Get);
        _http.Requests.Should().OnlyContain(row => row.Auth == (provider == "ibkr-web" ? null : "Bearer " + Token));
        (await File.ReadAllTextAsync(saved.ProjectionPath)).Should().NotContain(Token);
    }

    private static Task<IReadOnlySet<Guid>> AllowLocalAccounts(IReadOnlyCollection<Guid> ids, CancellationToken _)
        => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet());

    [Fact]
    public async Task FundlessAccount_RequiresExactOwnerForLinkStatusHistorySyncAndRetainedAmounts()
    {
        await using var host = await HostAsync("schwab", "1234", "live");
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        var id = await CreateComparisonAsync(host);
        var owner = host.GetRequiredService<ProviderConnectionLifecycleService>().ForConnection(Connection, Tenant, "schwab");
        await SaveAsync(owner, "schwab");
        var status = await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company);
        status.PortfolioReceived.Should().BeTrue();
        (await sync.GetReportedAccountStatesAsync(AllowLocalAccounts)).Should().BeEmpty();
        (await sync.GetReportedAccountStateAsync(id)).Should().BeNull();
        (await sync.GetNearestLinkAsync(id, DateOnly.MaxValue, default)).Should().BeNull();
        _http.Requests.Clear();

        foreach (var (tenant, company) in new (string?, string?)[] { ("other", Company), (Tenant, "other"), (Tenant, null), (null, null) })
        {
            (await sync.GetStatusAsync(id, default, tenant, company)).IsLinked.Should().BeFalse();
            (await sync.GetLinkHistoryAsync(id, default, tenant, company)).Should().BeNull();
            (await sync.GetActivityAsync(id, default, tenant, company)).Should().BeNull();
            (await sync.GetPositionsAsync(id, default, tenant, company)).Should().BeEmpty();
            (await sync.GetHouseholdAsync("schwab", AllowLocalAccounts, default, tenant, company)).Accounts.Should().BeEmpty();
            (await sync.DiscoverAccountDiagnosticsAsync(AllowLocalAccounts, tenant, default, company)).Accounts.Should().BeEmpty();
            (await sync.RunSyncAsync(id, passportTenantId: tenant, passportCompanyId: company)).ExternalAccountId.Should().BeNull();
            (await sync.LinkAccountAsync(id, new("alpaca", "other-account"), default, tenant, company)).Should().BeNull();
        }

        _http.Requests.Should().BeEmpty("local account visibility cannot authorize a comparison");
        (await sync.GetStatusAsync(id, default, Tenant, Company)).LinkId.Should().Be(status.LinkId);
        (await sync.GetPositionsAsync(id, default, Tenant, Company)).Should().ContainSingle();
        (await sync.GetLinkHistoryAsync(id, default, Tenant, Company)).Should().NotBeNull();

        var original = (await sync.GetHouseholdAsync("schwab", AllowLocalAccounts, default, Tenant, Company))
            .Positions.Single().AmountPassports!["quantity"].Identity;
        await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company);
        var newer = (await sync.GetHouseholdAsync("schwab", AllowLocalAccounts, default, Tenant, Company))
            .Positions.Single().AmountPassports!["quantity"].Identity;
        newer.Should().NotBe(original);
        var evidence = await sync.GetPositionPassportAsync(original, default);
        evidence!.History.Should().Contain(item => item.Passport == newer);

        var saved = (await sync.GetActivityAsync(id, default, Tenant, Company))!;
        var unowned = saved with { AmountPassportSnapshot = null };
        await File.WriteAllTextAsync(saved.ProjectionPath, System.Text.Json.JsonSerializer.Serialize(unowned));
        (await sync.GetPositionsAsync(id, default, Tenant, Company)).Should().BeEmpty();
        (await sync.GetHouseholdAsync("schwab", AllowLocalAccounts, default, Tenant, Company)).Positions.Should().BeEmpty();
    }

    [Fact]
    public async Task FailedFirstRead_RetainsOnlyTheErrorAndAFailedRefreshKeepsTheOriginalObservation()
    {
        await using var host = await HostAsync("schwab", "1234", "live");
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        var id = await CreateComparisonAsync(host);
        Task<WorkstationBrokerageSyncStatusDto> Run() => sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company);

        var missing = await Run();
        missing.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
        var failed = await sync.GetStatusAsync(id, default, Tenant, Company);
        failed.LastAttemptedSyncAt.Should().Be(missing.LastAttemptedSyncAt);
        failed.LastError.Should().NotBeNullOrWhiteSpace();
        failed.LastSuccessfulSyncAt.Should().BeNull();
        failed.ComparisonAsOf.Should().BeNull();
        (await sync.GetHouseholdAsync("schwab", AllowLocalAccounts, default, Tenant, Company)).Accounts.Should().BeEmpty();

        var owner = host.GetRequiredService<ProviderConnectionLifecycleService>().ForConnection(Connection, Tenant, "schwab");
        await SaveAsync(owner, "schwab");
        var complete = await Run();
        complete.ComparisonAsOf.Should().NotBeNull();
        _http.BeforeReply = () => throw new HttpRequestException("Synthetic failure");
        (await Run()).PortfolioReceived.Should().BeFalse();
        var saved = await sync.GetActivityAsync(id, default, Tenant, Company);
        saved!.Status.ComparisonAsOf.Should().Be(complete.ComparisonAsOf);
        saved.Positions.Should().ContainSingle();
        saved.AmountPassportSnapshot!.Scope.Should().Be(saved.Link.ComparisonScope);
    }

    [Fact]
    public async Task ComparisonTimeout_PersistsFailureButCallerCancellationDoesNotReplaceAnAttempt()
    {
        await using var host = await HostAsync("schwab", "1234", "live");
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        var id = await CreateComparisonAsync(host);
        await SaveAsync(host.GetRequiredService<ProviderConnectionLifecycleService>().ForConnection(Connection, Tenant, "schwab"), "schwab");
        _http.BeforeReply = () => throw new TaskCanceledException("Synthetic transport timeout");
        var timedOut = await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company);

        timedOut.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
        var failed = await sync.GetStatusAsync(id, default, Tenant, Company);
        failed.LastError.Should().Contain("timed out");
        failed.LastAttemptedSyncAt.Should().Be(timedOut.LastAttemptedSyncAt);
        failed.ComparisonAsOf.Should().BeNull();
        failed.LastSuccessfulSyncAt.Should().BeNull();
        (await sync.GetActivityAsync(id, default, Tenant, Company))!.Balance.Should().BeNull();

        using var cancellation = new CancellationTokenSource();
        _http.BeforeReply = () =>
        {
            cancellation.Cancel();
            return Task.FromCanceled(cancellation.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sync.RunSyncAsync(id, ct: cancellation.Token, passportTenantId: Tenant, passportCompanyId: Company));
        (await sync.GetStatusAsync(id, default, Tenant, Company)).LastAttemptedSyncAt.Should().Be(timedOut.LastAttemptedSyncAt);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GatewayRevocation_RetainsTheAttemptOnlyForTheLinkedAccount(bool duringRead, bool hasPrior)
    {
        await using var host = await HostAsync("ibkr-web", "U1", "gateway");
        var id = await CreateComparisonAsync(host, "ibkr-web", "U1");
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        var store = host.GetRequiredService<ConfigStore>();
        var prior = hasPrior ? await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company) : null;
        if (hasPrior)
            prior!.ComparisonAsOf.Should().NotBeNull();
        _http.Requests.Clear();

        Task RevokeAsync() => store.UpdateRequiredAsync(config => (config with
        {
            IBClientPortal = AssignedGateway with { AccountSyncBinding = null }
        }, true));
        if (duringRead)
            _http.BeforeReply = RevokeAsync;
        else
            await RevokeAsync();

        var result = await sync.RunSyncAsync(id, passportTenantId: Tenant, passportCompanyId: Company);
        result.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
        _http.Requests.Should().HaveCount(duringRead ? 1 : 0);
        var failed = await sync.GetStatusAsync(id, default, Tenant, Company);
        failed.LastAttemptedSyncAt.Should().NotBeNull().And.Be(result.LastAttemptedSyncAt);
        failed.LastError.Should().NotBeNullOrEmpty();
        failed.ComparisonAsOf.Should().Be(prior?.ComparisonAsOf);
        failed.LastSuccessfulSyncAt.Should().Be(prior?.LastSuccessfulSyncAt);
        result.Should().BeEquivalentTo(failed);
        (await sync.GetPositionsAsync(id, default, Tenant, Company)).Should().HaveCount(hasPrior ? 1 : 0);

        await sync.RunSyncAsync(id, new(ExternalAccountId: "another"), passportTenantId: Tenant, passportCompanyId: Company);
        (await sync.GetStatusAsync(id, default, Tenant, Company)).LastAttemptedSyncAt.Should().Be(failed.LastAttemptedSyncAt);
        (await sync.GetStatusAsync(id, default, "other", Company)).IsLinked.Should().BeFalse();
    }

    [Theory]
    [InlineData(HostedConnectionBrokerageSyncSource.GatewayClient)]
    [InlineData(HostedConnectionBrokerageSyncSource.RemoteClient)]
    public async Task ComparisonClients_DoNotExportAccountIdentifiersThroughHttpTracing(string name)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHostedBrokerageGateways();
        await using var host = services.BuildServiceProvider();
        var handler = host.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler wrapper)
            handler = wrapper.InnerHandler!;
        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.UseCookies.Should().BeFalse();
        sockets.UseProxy.Should().Be(name == HostedConnectionBrokerageSyncSource.RemoteClient);
        sockets.ActivityHeadersPropagator.Should().BeNull();
        // Exercise the actual handler pipeline without opening a socket or consulting a proxy.
        sockets.UseProxy = false;
        sockets.ConnectCallback = (_, _) => throw new IOException("Synthetic connection failure");
        var path = $"https://example.invalid/accounts/{Guid.NewGuid():N}/positions";
        var exposed = false;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("url.full") as string == path)
                    exposed = true;
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var client = host.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(path));
        exposed.Should().BeFalse();
    }

    private static async Task<Guid> CreateComparisonAsync(ServiceProvider host, string provider = "schwab", string account = "1234")
    {
        var id = Guid.NewGuid();
        await host.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(
            id, AccountTypeDto.Brokerage, id.ToString("N"), "Comparison", "USD", DateTimeOffset.UtcNow.AddDays(-10), "tests"));
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        (await sync.LinkAccountAsync(id, new(provider, account, ConnectionId: Connection), default, Tenant, Company)).Should().NotBeNull();
        return id;
    }

    [Theory]
    [InlineData("snaptrade", SnapAccount)]
    [InlineData("schwab", "1234")]
    public async Task NoSharedLoginOrWrongEnvironment_AndRotationDiscardsAnInFlightResponse(string provider, string account)
    {
        await using var host = await HostAsync(provider, account, "live");
        var source = host.GetRequiredService<IConnectionBrokerageSyncSource>();
        var scope = new ProviderCredentialScope(Tenant, Connection, account, "live");
        (await source.OpenAsync(provider, scope)).Should().BeNull();
        var lifecycle = host.GetRequiredService<ProviderConnectionLifecycleService>();
        await Assert.ThrowsAsync<ProviderCredentialOwnershipRequiredException>(() => SaveAsync(lifecycle, provider));
        var owned = lifecycle.ForConnection(Connection, Tenant, provider);
        if (provider == "schwab")
        {
            await Assert.ThrowsAsync<ProviderCredentialValidationException>(() =>
                owned.SaveCredentialsAsync(provider, new(new Dictionary<string, string?> { ["AccessToken"] = Token, ["AccountCurrency"] = "EUR" })));
        }
        await SaveAsync(owned, provider);
        foreach (var other in new ProviderCredentialScope[]
        {
            new(Tenant, Connection, account, "paper"), new(Tenant, Connection, "another-account", "live")
        })
            (await source.OpenAsync(provider, other)).Should().BeNull();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            host.GetRequiredService<ProviderRuntimeCredentialService>().BindAsync(provider, Connection, Tenant));
        _http.Requests.Should().BeEmpty();

        await using var login = await source.OpenAsync(provider, scope);
        _http.BeforeReply = () => SaveAsync(owned, provider, "rotated");
        await Assert.ThrowsAsync<InvalidOperationException>(() => login!.Portfolio.GetPortfolioSnapshotAsync(account));
        _http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task OrdinaryDiscoveryReturnsOnlyListedAccounts_AndDisablingASiblingStopsItsPortfolioRequests()
    {
        const string sibling = "22222222-2222-4222-8222-222222222222";
        _http.OtherAccount = sibling;
        await using var host = await HostAsync("snaptrade", SnapAccount, "live");
        await SaveAsync(host.GetRequiredService<ProviderConnectionLifecycleService>().ForConnection(Connection, Tenant, "snaptrade"), "snaptrade");
        var sync = host.GetRequiredService<BrokeragePortfolioSyncService>();
        var visible = await sync.DiscoverAccountsAsync((ids, _) => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet()),
            includeUnlinkedAccounts: true, tenantId: Tenant);
        visible.Where(row => row.ProviderId == "snaptrade").Should().ContainSingle().Which.AccountId.Should().Be(SnapAccount);
        var setup = await sync.DiscoverConnectionAccountsAsync(Connection, Tenant);
        setup!.Accounts.Select(entry => entry.ExternalAccountId).Should().BeEquivalentTo([SnapAccount, sibling]);

        var connections = new ProviderConnectionService(host.GetRequiredService<ConfigStore>());
        ProviderConnectionAccountDto[] enabled = [new(SnapAccount), new(sibling)];
        await connections.SetAccountsForTenantAsync(Connection, Tenant, enabled, [new(SnapAccount)]);
        var source = host.GetRequiredService<IConnectionBrokerageSyncSource>();
        await using var login = await source.OpenAsync("snaptrade", new(Tenant, Connection, SnapAccount, "live"));
        _http.Requests.Clear();
        _http.BeforeReply = () => connections.SetAccountsForTenantAsync(Connection, Tenant,
            [new(SnapAccount), new(sibling, Enabled: false)], enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => login!.Portfolio.GetPortfolioSnapshotAsync(sibling));
        _http.Requests.Should().ContainSingle("the disabled account must never have balances or positions requested");
    }

    [Fact]
    public async Task ChangingTheHostAssignmentDuringGatewayDiscovery_DiscardsTheResult()
    {
        await using var host = await HostAsync("ibkr-web", "U1", "gateway");
        var store = host.GetRequiredService<ConfigStore>();
        _http.BeforeReply = () => store.UpdateRequiredAsync(config => (config with
        {
            IBClientPortal = AssignedGateway with
            {
                AccountSyncBinding = AssignedGateway.AccountSyncBinding! with { SelectionId = "assignment-two" }
            }
        }, true));
        var result = await host.GetRequiredService<ProviderConnectionLifecycleService>()
            .ForConnection(Connection, Tenant, "ibkr-web").VerifyAsync("ibkr-web");
        result.Success.Should().BeFalse();
        result.ExternalAccountId.Should().BeNull();
        _http.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("unassigned")]
    [InlineData("different-tenant")]
    [InlineData("different-account")]
    [InlineData("self-signed")]
    [InlineData("remote")]
    public async Task GatewayUsesOnlyTheAssignedTrustedLocalSession(string problem)
    {
        await using var host = await HostAsync("ibkr-web", "U1", "gateway");
        var store = host.GetRequiredService<ConfigStore>();
        var previous = AssignedGateway.AccountSyncBinding!;
        var changed = problem switch
        {
            "disabled" => AssignedGateway with { Enabled = false },
            "unassigned" => AssignedGateway with { AccountSyncBinding = null },
            "different-tenant" => AssignedGateway with { AccountSyncBinding = previous with { TenantId = "other" } },
            "different-account" => AssignedGateway with { AccountSyncBinding = previous with { ExternalAccountId = "U2" } },
            "self-signed" => AssignedGateway with { AllowSelfSignedCertificates = true },
            "remote" => AssignedGateway with { BaseUrl = "https://gateway.invalid" },
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
        await store.UpdateRequiredAsync(config => (config with { IBClientPortal = changed }, true));
        var result = await host.GetRequiredService<ProviderConnectionLifecycleService>()
            .ForConnection(Connection, Tenant, "ibkr-web").VerifyAsync("ibkr-web");
        result.Success.Should().BeFalse();
        _http.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("snaptrade", "Brokerage", "Paper", "live")]
    [InlineData("schwab", "Brokerage", "Live", "live")]
    [InlineData("ibkr-web", "DataVendor", "ReadOnly", "gateway")]
    [InlineData("ibkr-web", "Brokerage", "ReadOnly", "live")]
    public async Task ComparisonRequiresOwnedReadOnlyBrokerageInTheSupportedEnvironment(
        string provider, string type, string mode, string environment)
    {
        var store = new ConfigStore(Path.Combine(_root, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: _root));
        var connections = new ProviderConnectionService(store);
        var request = new CreateProviderConnectionRequest(Connection, provider, "Comparison", type, mode, ExternalAccountId: "U1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => connections.UpsertForTenantAsync(request, Tenant, environment));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connections.UpsertAsync(request));
    }

    private static Task SaveAsync(ProviderConnectionLifecycleService owned, string provider, string token = Token)
    {
        var fields = new Dictionary<string, string?> { ["AccessToken"] = token };
        if (provider == "schwab")
            fields["AccountCurrency"] = "USD";
        return owned.SaveCredentialsAsync(provider, new(fields, "live", "test"));
    }

    private async Task<ServiceProvider> HostAsync(string provider, string account, string environment)
    {
        var path = Path.Combine(_root, "appsettings.json");
        var store = new ConfigStore(path);
        await store.SaveAsync(new AppConfig(DataRoot: _root, IBClientPortal: provider == "ibkr-web" ? AssignedGateway : null));
        await new ProviderConnectionService(store).UpsertForTenantAsync(
            new CreateProviderConnectionRequest(Connection, provider, "Comparison", "Brokerage", ExternalAccountId: account),
            Tenant, environment);
        var vault = new FileProviderCredentialStore(_root);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton<IScopedProviderCredentialStore>(vault);
        services.AddSingleton(new ProviderRuntimeCredentialService(store, vault));
        services.AddSingleton<IHttpClientFactory>(_http);
        services.AddSingleton<IFundAccountService, InMemoryFundAccountService>();
        services.AddHostedBrokerageGateways();
        // Even unlinked-account discovery must exercise only the injected, synthetic requests.
        services.RemoveAll<IBrokerageAccountCatalog>();
        services.AddSingleton(sp => new ProviderConnectionLifecycleService(vault, new Meridian.Ui.Shared.Services.ConfigStore(path),
            NullLogger<ProviderConnectionLifecycleService>.Instance, accountReaders: sp.GetRequiredService<IConnectionBrokerageSyncSource>()));
        services.AddSingleton(new BrokeragePortfolioSyncOptions(Path.Combine(_root, "sync"), TimeSpan.FromHours(1), provider));
        services.AddSingleton<ProviderConnectionOutcomeStore>();
        services.AddSingleton<IProviderConnectionHealthSource, DefaultProviderConnectionHealthSource>();
        services.AddSingleton<BrokeragePortfolioSyncService>();
        return services.BuildServiceProvider();
    }

    private sealed class ProviderHttp : HttpMessageHandler, IHttpClientFactory
    {
        public List<(HttpMethod Method, string? Auth)> Requests { get; } = [];
        public string? OtherAccount { get; set; }
        public Func<Task>? BeforeReply { get; set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.Headers.Authorization?.ToString()));
            if (BeforeReply is { } change)
                await change();
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/accounts/all" => OtherAccount is null ? SnapAccounts
                    : SnapAccounts.Replace("[", $$"""[{"id":"{{OtherAccount}}","kind":"investment","is_paper":false,"status":"open"},"""),
                $"/accounts/{SnapAccount}/balances/v2" => SnapBalance,
                $"/accounts/{SnapAccount}/positions/all" => SnapPositions,
                "/trader/v1/accounts/accountNumbers" => SchwabAccounts,
                "/trader/v1/accounts/opaque-id" => SchwabAccount,
                "/v1/api/portfolio/accounts" => PortalAccounts,
                "/v1/api/portfolio2/U1/positions" => PortalPositions,
                "/v1/api/portfolio/U1/ledger" => PortalLedger,
                _ => throw new InvalidOperationException("Unexpected provider request.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
