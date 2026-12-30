using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Tenancy;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.IbFlex;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Archival;
using Meridian.Storage.FundAccounts;
using Meridian.Tests.Reconciliation.Connectors;
using Meridian.Tests.Storage.FundAccounts;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// An imported statement may become the account's balance only when it is whole, unambiguous and adds up.
/// Every amount here is synthetic.
/// </summary>
public sealed class StatementHoldingPromotionTests : StatementHoldingHarness
{
    [Fact]
    public async Task WholeStatement_BecomesTheBalance_OnceAndAcrossARestart()
    {
        var accounts = await OpenAsync();
        await accounts.RecordBalanceSnapshotAsync(new(_account, new(2026, 4, 30), "USD", 1_000m, "custodian"));
        var run = await ImportAsync(Header + Cash + Xyz + External + ",ABC,-2,30,-60,position,2026-05-31,USD\n");
        var service = Service(accounts);

        var preview = (await service.PreviewAsync(run, _account, Importer))!;
        preview.Status.Should().Be(StatementHoldingPromotionStatus.Ready);
        preview.Refusals.Should().BeEmpty();
        preview.Should().BeEquivalentTo(new { Cash = 1_000.50m, Securities = 190m, Total = 1_190.50m, Change = 190.50m, BecomesCurrent = true, AsOfDate = End });
        preview.Cautions.Should().ContainSingle(text => text.Contains("no account value"));
        preview.Attestation.Should().StartWith("Self-attested");
        (await service.PreviewAsync(run, _account, "second-person"))!.Attestation.Should().Contain("different user");
        (await accounts.GetLatestBalanceSnapshotAsync(_account))!.CashBalance.Should().Be(1_000m, "a preview writes nothing");

        var accepted = (await AcceptAsync(service, run, preview.ReviewToken!))!;
        accepted.Should().BeEquivalentTo(new { Status = StatementHoldingPromotionStatus.Accepted, AcceptedBy = Importer });

        // A fresh service over the same files sees the acceptance, and accepting again adds nothing.
        var reopened = Accounts();
        (await AcceptAsync(Service(reopened), run, "any")).Should().BeEquivalentTo(accepted);
        var history = await reopened.GetBalanceTimelineAsync(_account);
        history.Should().HaveCount(2);
        var balance = history.Single(row => row.AsOfDate == End);
        balance.Should().BeEquivalentTo(new { CashBalance = 1_000.50m, SecuritiesMarketValue = 190m, Source = "statement:csv-mapped", ExternalReference = run });
        ProviderLedgerReconciliationService.IsInstitutionReportedBalance(balance.Source).Should().BeTrue();
        ProviderLedgerReconciliationService.IsInstitutionReportedBalance(ObservedBalanceSource.For("synthetic")).Should().BeTrue();
        var snapshot = (await reopened.GetCustodianSnapshotAsync(_account, End))!;
        snapshot.Lines.Select(line => (line.Identifier, line.Quantity, line.MarketValue, line.IsShort))
            .Should().BeEquivalentTo([("ABC", -2m, -60m, true), ("XYZ", 10m, 250m, false)]);
    }

    public static TheoryData<string, string> Refusals => new()
    {
        { Xyz, "no closing cash" },
        { Cash + External + ",,0,0,5,cashbalance,2026-05-31,USD\n" + Xyz, "more than one cash balance" },
        { Cash, "lists no positions" },
        { Cash + Xyz + Xyz, "XYZ is listed more than once" },
        { Cash + External + ",XYZ,10,25,0,position,2026-05-31,USD\n", "XYZ has no market value" },
        { Cash + External + ",XYZ,-10,25,250,position,2026-05-31,USD\n", "contradict" },
        { Cash + External + ",XYZ,10,25,250,position,2026-05-30,USD\n", "different days" },
        { Cash + External + ",XYZ,10,25,250,position,2026-05-31,EUR\n", "currency other than USD" }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task UnclearStatement_IsRefusedByNameAndWritesNothing(string rows, string reason)
    {
        var accounts = await OpenAsync();
        var run = await ImportAsync(Header + rows);
        var service = Service(accounts);

        var preview = (await service.PreviewAsync(run, _account, Importer))!;

        preview.Status.Should().Be(StatementHoldingPromotionStatus.Refused);
        preview.Refusals.Should().ContainSingle(text => text.Contains(reason));
        preview.ReviewToken.Should().BeNull();
        preview.Change.Should().BeNull();
        await FluentActions.Awaiting(() => AcceptAsync(service, run, "any")).Should().ThrowAsync<StatementHoldingReviewException>();
        await AssertUntouchedAsync(accounts);
    }

    [Fact]
    public async Task ZeroForeignCash_IsIgnored()
    {
        var accounts = await OpenAsync();
        var run = await ImportAsync(Header + Cash + Xyz + External + ",,0,0,0,cashbalance,2026-05-31,EUR\n");
        (await Service(accounts).PreviewAsync(run, _account, Importer))!.Status.Should().Be(StatementHoldingPromotionStatus.Ready);
    }

    [Fact]
    public async Task RowsLeftOutInReview_AreRefused()
    {
        var accounts = await OpenAsync();
        var run = await ImportAsync(Header + Cash + Xyz + External + ",ABC,2,30,60,position,2026-05-31,USD\n", excludeLastRow: true);
        (await Service(accounts).PreviewAsync(run, _account, Importer))!.Refusals.Should().ContainSingle(text => text.Contains("not the whole statement"));
    }

    [Fact]
    public async Task BankAccount_IsRefused()
    {
        var accounts = await OpenAsync(AccountTypeDto.Bank);
        var run = await ImportAsync(Header + Cash + Xyz);
        (await Service(accounts).PreviewAsync(run, _account, Importer))!.Refusals.Should().ContainSingle(text => text.Contains("Bank statements"));
    }

    [Theory]
    [InlineData("1250", "250", StatementHoldingPromotionStatus.Ready)]
    [InlineData("1250.02", "250", StatementHoldingPromotionStatus.Ready)]
    [InlineData("1250.03", "250", StatementHoldingPromotionStatus.Refused)]
    [InlineData("1300", "250", StatementHoldingPromotionStatus.Refused)]
    [InlineData("1000", "0", StatementHoldingPromotionStatus.Ready)]
    [InlineData("0", "0", StatementHoldingPromotionStatus.Refused)]
    public async Task StatedAccountValue_DecidesWhetherThePartsAddUp(string equity, string value, StatementHoldingPromotionStatus expected)
    {
        var accounts = await OpenAsync();
        var run = await ImportFlexAsync(equity, $"""<OpenPosition accountId="{External}" symbol="XYZ" position="10" markPrice="25" positionValue="{value}" reportDate="20260531" currency="USD" />""");

        var preview = (await Service(accounts).PreviewAsync(run, _account, Importer))!;

        preview.Status.Should().Be(expected, string.Join(" ", preview.Refusals));
        if (equity == "0")
            preview.StatedEquity.Should().BeNull("a connector reports a missing value as zero");
    }

    [Fact]
    public async Task CashOnlyAccount_IsAcceptedWhenTheStatedValueProvesIt()
    {
        var accounts = await OpenAsync();
        var service = Service(accounts);
        var run = await ImportFlexAsync("1000", string.Empty);
        var preview = (await service.PreviewAsync(run, _account, Importer))!;

        (await AcceptAsync(service, run, preview.ReviewToken!))!.Status.Should().Be(StatementHoldingPromotionStatus.Accepted);

        (await accounts.GetLatestBalanceSnapshotAsync(_account))!.SecuritiesMarketValue.Should().Be(0m);
        (await accounts.GetCustodianSnapshotAsync(_account, End))!.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task InterruptedAccept_IsFinishedByTheNextOneWithoutASecondBatch()
    {
        var accounts = await OpenAsync();
        var run = await ImportAsync(Header + Cash + Xyz);
        var failing = Substitute.For<IAccountManagementService>();
        failing.IngestCustodianStatementAsync(Arg.Any<IngestCustodianStatementRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => accounts.IngestCustodianStatementAsync(call.ArgAt<IngestCustodianStatementRequest>(0)));
        failing.RecordBalanceSnapshotAsync(Arg.Any<RecordAccountBalanceSnapshotRequest>(), Arg.Any<CancellationToken>())
            .Returns<AccountBalanceSnapshotDto>(_ => throw new IOException("synthetic"));
        var token = (await Service(accounts).PreviewAsync(run, _account, Importer))!.ReviewToken!;
        await FluentActions.Awaiting(() => AcceptAsync(new(Reader(), accounts, failing, Clock()), run, token)).Should().ThrowAsync<IOException>();

        var service = Service(Accounts());
        var unfinished = (await service.PreviewAsync(run, _account, Importer))!;
        unfinished.Status.Should().Be(StatementHoldingPromotionStatus.Unfinished);
        unfinished.ReviewToken.Should().Be(token, "the figures the operator reviewed did not change");
        (await AcceptAsync(service, run, token))!.Status.Should().Be(StatementHoldingPromotionStatus.Accepted);

        var reopened = Accounts();
        (await reopened.GetBalanceTimelineAsync(_account)).Should().ContainSingle();
        (await reopened.GetCustodianPositionsAsync(_account, End)).Should().ContainSingle();
    }

    [Fact]
    public async Task ChangedAccount_NeedsANewReview_AndOlderStatementsOnlyAddHistory()
    {
        var accounts = await OpenAsync();
        var service = Service(accounts);
        var run = await ImportAsync(Header + Cash + Xyz);
        var stale = (await service.PreviewAsync(run, _account, Importer))!.ReviewToken!;
        await accounts.RecordBalanceSnapshotAsync(new(_account, new(2026, 6, 1), "USD", 9m, "custodian"));

        await FluentActions.Awaiting(() => AcceptAsync(service, run, stale)).Should().ThrowAsync<StatementHoldingReviewException>();
        var preview = (await service.PreviewAsync(run, _account, Importer))!;
        preview.Should().BeEquivalentTo(new { BecomesCurrent = false, Change = (decimal?)null });
        preview.Cautions.Should().Contain(text => text.Contains("newer balance"));

        await AcceptAsync(service, run, preview.ReviewToken!);
        (await accounts.GetLatestBalanceSnapshotAsync(_account))!.CashBalance.Should().Be(9m);
    }

    [Fact]
    public async Task CorrectedStatementForTheSameDate_SupersedesTheEarlierOne()
    {
        var accounts = await OpenAsync();
        var service = Service(accounts);
        var first = await ImportAsync(Header + Cash + Xyz);
        await AcceptAsync(service, first, (await service.PreviewAsync(first, _account, Importer))!.ReviewToken!);
        var second = await ImportAsync(Header + Cash + External + ",XYZ,12,25,300,position,2026-05-31,USD\n");

        var preview = (await service.PreviewAsync(second, _account, Importer))!;
        preview.Cautions.Should().Contain(text => text.Contains("already accepted for this date"));
        await AcceptAsync(service, second, preview.ReviewToken!);

        (await accounts.GetCustodianSnapshotAsync(_account, End))!.Lines.Should().ContainSingle().Which.Quantity.Should().Be(12m);
        (await accounts.GetLatestBalanceSnapshotAsync(_account))!.SecuritiesMarketValue.Should().Be(300m);
        (await service.PreviewAsync(first, _account, Importer))!.Status.Should().Be(StatementHoldingPromotionStatus.Accepted);
    }

    [Fact]
    public async Task AnotherAccountOrSource_CannotUseTheStatement()
    {
        var accounts = await OpenAsync();
        var service = Service(accounts);
        var run = await ImportAsync(Header + Cash + Xyz);

        (await service.PreviewAsync(run, Guid.NewGuid(), Importer)).Should().BeNull();
        (await service.PreviewAsync("missing", _account, Importer)).Should().BeNull();
        var token = (await service.PreviewAsync(run, _account, Importer))!.ReviewToken!;
        await FluentActions.Awaiting(() => service.AcceptAsync(run, _account, token, Importer, _ => Task.FromResult(false)))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        await AssertUntouchedAsync(accounts);
    }

    [Fact]
    public async Task Endpoint_PreviewsThenAccepts()
    {
        await OpenAsync();
        var run = await ImportAsync(Header + Cash + Xyz);
        await using var host = await HostAsync();
        using var client = host.GetTestClient();
        using var read = await client.GetAsync(Path(run));
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        read.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await read.Content.ReadAsStringAsync();
        body.Should().Contain("\"cash\":\"1000.50\"", "amounts travel as exact text").And.Contain("\"status\":\"Ready\"");
        var preview = JsonSerializer.Deserialize<StatementHoldingPromotionDto>(body, JsonSerializerOptions.Web)!;
        preview.CanAccept.Should().BeTrue();

        using var changed = await client.PostAsJsonAsync(Path(run), new AcceptStatementHoldingsRequest("another"));
        changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var accept = await client.PostAsJsonAsync(Path(run), new AcceptStatementHoldingsRequest(preview.ReviewToken!));
        accept.StatusCode.Should().Be(HttpStatusCode.OK, await accept.Content.ReadAsStringAsync());
        (await accept.Content.ReadFromJsonAsync<StatementHoldingPromotionDto>())!.AcceptedBy.Should().Be(Importer);
        (await Accounts().GetLatestBalanceSnapshotAsync(_account))!.CashBalance.Should().Be(1_000.50m);
    }

    [Theory]
    [InlineData("tenant-b", Company, Analyst, true, false, HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData(Tenant, "company-b", Analyst, true, false, HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData(Tenant, Company, Analyst, false, false, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(Tenant, Company, UserPermission.ViewDirectLending | UserPermission.ViewTrades, true, false, HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData(Tenant, Company, Analyst, true, true, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(Tenant, Company, Analyst | UserPermission.AdminMaintenance, true, true, HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    public async Task Endpoint_HoldsTenantAccountAndActorScope(string tenant, string company, UserPermission permissions,
        bool grant, bool anonymous, HttpStatusCode read, HttpStatusCode accept)
    {
        var accounts = await OpenAsync();
        var run = await ImportAsync(Header + Cash + Xyz);
        var token = (await Service(accounts).PreviewAsync(run, _account, Importer))!.ReviewToken!;
        await using var host = await HostAsync(tenant, company, permissions, grant, anonymous);
        using var client = host.GetTestClient();

        using var get = await client.GetAsync(Path(run));
        get.StatusCode.Should().Be(read);
        if (read == HttpStatusCode.OK)
            (await get.Content.ReadFromJsonAsync<StatementHoldingPromotionDto>())!.CanAccept.Should().BeFalse();
        using var post = await client.PostAsJsonAsync(Path(run), new AcceptStatementHoldingsRequest(token));
        post.StatusCode.Should().Be(accept);
        await AssertUntouchedAsync(Accounts());
    }

    private static string Path(string run) => UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunHoldings, "runId", run);
}

/// <summary>The same acceptance over the PostgreSQL account store.</summary>
[Trait("Category", "Integration")]
public sealed class StatementHoldingPromotionPostgresTests(FundAccountDatabaseFixture database)
    : StatementHoldingHarness, IClassFixture<FundAccountDatabaseFixture>
{
    [FundAccountDatabaseFact]
    public async Task PostgresAccounts_AcceptTheSamePairOnce()
    {
        var accounts = new PostgresFundAccountService(new PostgresFundAccountStore(database.Options));
        await CreateAccountAsync(accounts, AccountTypeDto.Brokerage);
        var run = await ImportAsync(Header + Cash + Xyz);
        var service = Service(accounts);
        var token = (await service.PreviewAsync(run, _account, Importer))!.ReviewToken!;

        (await AcceptAsync(service, run, token))!.Status.Should().Be(StatementHoldingPromotionStatus.Accepted);
        await AcceptAsync(Service(new PostgresFundAccountService(new PostgresFundAccountStore(database.Options))), run, token);

        (await accounts.GetBalanceTimelineAsync(_account)).Should().ContainSingle()
            .Which.SecuritiesMarketValue.Should().Be(250m);
        (await accounts.GetCustodianSnapshotAsync(_account, End))!.Lines.Should().ContainSingle();
    }
}

public abstract class StatementHoldingHarness : IDisposable
{
    protected const string Provider = "testbroker";
    protected const string External = "SYNTHETIC-1";
    protected const string Tenant = "tenant-a";
    protected const string Company = "company-a";
    protected const string Importer = "importer";
    protected const UserPermission Analyst = UserPermission.ManageDirectLending | UserPermission.ViewTrades;
    protected const string Header = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n";
    protected const string Cash = External + ",,0,0,1000.50,cashbalance,2026-05-31,USD\n";
    protected const string Xyz = External + ",XYZ,10,25,250,position,2026-05-31,USD\n";
    protected static readonly DateOnly Start = new(2026, 5, 1);
    protected static readonly DateOnly End = new(2026, 5, 31);
    protected static readonly DateTimeOffset Now = new(2026, 6, 2, 12, 0, 0, TimeSpan.Zero);
    protected readonly Guid _account = Guid.NewGuid();
    protected readonly Guid _fund = Guid.NewGuid();
    protected readonly string _root = StatementConnectorTestData.CreateTempRoot("statement-holdings");

    private protected async Task AssertUntouchedAsync(IAccountQueryService accounts)
    {
        (await accounts.GetBalanceTimelineAsync(_account)).Should().BeEmpty();
        (await accounts.GetCustodianPositionsAsync(_account, End)).Should().BeEmpty();
    }

    private protected Task<StatementHoldingPromotionDto?> AcceptAsync(StatementHoldingPromotionService service, string run, string token)
        => service.AcceptAsync(run, _account, token, Importer, _ => Task.FromResult(true));

    private protected async Task<InMemoryFundAccountService> OpenAsync(AccountTypeDto type = AccountTypeDto.Brokerage)
    {
        var accounts = Accounts();
        await CreateAccountAsync(accounts, type);
        await Registry().BindAsync(_fund.ToString("D"), Tenant, Company);
        return accounts;
    }

    private protected Task CreateAccountAsync(IAccountManagementService accounts, AccountTypeDto type)
        => accounts.CreateAccountAsync(new CreateAccountRequest(_account, type, External, "Synthetic brokerage", "USD",
            new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero), Importer, FundId: _fund, Institution: Provider));

    private protected InMemoryFundAccountService Accounts() => new(System.IO.Path.Combine(_root, "accounts.json"));
    private protected FileFundProfileTenancyRegistry Registry() => new(System.IO.Path.Combine(_root, "tenancy.json"));
    private protected ICanonicalStatementStore Statements() => new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
    private protected StatementMappingProfileCatalog Catalog() => new(new FileStatementMappingProfileStore(_root));
    private protected StatementConnectorRegistry Connectors() => new([new CsvStatementConnector(Catalog()), new IbFlexStatementConnector(Catalog())]);
    private protected StatementHoldingEvidenceReader Reader() => new(Statements(), Workflow(), new StatementCanonicalEvidenceReader(_root), Connectors());

    private protected StatementHoldingPromotionService Service<T>(T accounts) where T : IAccountQueryService, IAccountManagementService
        => new(Reader(), accounts, accounts, Clock());

    private protected static TimeProvider Clock()
    {
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(Now);
        return clock;
    }

    private protected static string Position(string symbol, string category, string quantity, string price, string value, string terms)
        => $"""<OpenPosition accountId="{External}" symbol="{symbol}" assetCategory="{category}" position="{quantity}" markPrice="{price}" positionValue="{value}" reportDate="20260531" currency="USD" {terms} />""";

    private protected Task<string> ImportFlexAsync(string equity, string positions)
        => CommitAsync(new("flex.xml", Encoding.UTF8.GetBytes($"""
            <FlexQueryResponse><FlexStatements count="1"><FlexStatement accountId="{External}" fromDate="2026-05-01" toDate="2026-05-31">
              <AccountInformation accountId="{External}" accountType="Margin" baseCurrency="USD" />
              <CashReport><CashReportCurrency accountId="{External}" currency="USD" endingCash="1000" reportDate="2026-05-31" /></CashReport>
              <MarginReport><MarginReportCurrency accountId="{External}" currency="USD" netLiquidationValue="{equity}" /></MarginReport>
              <OpenPositions>{positions}</OpenPositions>
            </FlexStatement></FlexStatements></FlexQueryResponse>
            """)), IbFlexStatementConnector.ConnectorId);

    private protected Task<string> ImportAsync(string csv, bool excludeLastRow = false)
        => CommitAsync(new("may.csv", Encoding.UTF8.GetBytes(csv)), CsvStatementConnector.ConnectorId,
            excludeLastRow);

    private protected async Task<string> CommitAsync(StatementSourceDocument document, string connector, bool excludeLastRow = false)
    {
        var importer = new StatementImportService(Connectors(), Catalog(), Workflow(), _root);
        var request = new StatementImportCommitRequest(document, connector, "broker", Provider,
            _account.ToString("D"), External, Start, End, null, Importer)
        {
            AccountingScope = new(_fund.ToString("D"), Guid.NewGuid(), Guid.NewGuid(), End),
            TenantId = Tenant,
            CompanyId = Company
        };
        if (excludeLastRow)
        {
            var review = await importer.PreviewReviewAsync(request);
            request = request with
            {
                ReviewId = review.ReviewId,
                RowDispositions = [new(review.Rows[^1].RowId, "Exclude", "Synthetic exclusion.")]
            };
        }

        return (await importer.CommitAsync(request)).RunId;
    }

    private protected StatementRunWorkflowService Workflow()
    {
        var writer = new AtomicFileWriterAdapter();
        var imports = Statements();
        return new StatementRunWorkflowService(imports, new JsonReconciliationCaseStore(_root, writer),
            new JsonReconciliationBreakStore(_root, writer), new CsvBrokerStatementService(imports),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()),
            recoveryRepository: new FileStatementRunRecoveryRepository(_root),
            matchArtifactStore: new FileStatementRunMatchArtifactStore(_root, writer),
            caseworkCommitStore: new FileStatementCaseworkCommitStore(_root, writer));
    }

    private protected Task<SharedEndpointGraph.EndpointTestApp> HostAsync(string tenant = Tenant, string company = Company,
        UserPermission permissions = Analyst, bool grant = true, bool anonymous = false) =>
        SharedEndpointGraph.CreateAsync("statement-holdings", static () => WebApplication.CreateBuilder(), services =>
        {
            var accounts = Accounts();
            var tenancy = Registry();
            var scoped = Substitute.For<IScopedAuthorizationService>();
            scoped.AuthorizeAsync(Importer, Arg.Any<UserPermission>(), AccessScopeKindDto.Account, _account,
                permissions, Arg.Any<CancellationToken>()).Returns(call =>
            {
                var required = call.ArgAt<UserPermission>(1);
                return new ScopedAuthorizationDecisionDto(grant && permissions.HasFlag(required),
                    Importer, required, AccessScopeKindDto.Account, _account, "synthetic permission");
            });
            services.AddSingleton(scoped);
            services.AddSingleton<IAccountQueryService>(accounts);
            services.AddSingleton<IFundProfileTenancyRegistry>(tenancy);
            services.AddSingleton<IReconciliationApiService>(new ReconciliationApiService(Workflow(), accounts, tenancy));
            services.AddSingleton(Statements());
            services.AddSingleton<IStatementRunRecoveryRepository>(new FileStatementRunRecoveryRepository(_root));
            services.AddSingleton<IStatementRunMatchArtifactStore>(new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()));
            services.AddSingleton(Service(accounts));
        }, context =>
        {
            if (anonymous)
                context.Items[LoginSessionMiddleware.AnonymousPrincipalKey] = true;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = Importer;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
        }, static app => app.MapWorkstationEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
