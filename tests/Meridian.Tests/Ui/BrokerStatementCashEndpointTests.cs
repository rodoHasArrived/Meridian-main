using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Archival;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Tests.Reconciliation.Connectors;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// A completed statement-to-book run and an independent scoped brokerage sync are the only
/// inputs. Comparing or claiming a discrepancy must not write a journal or clear book cases.
/// </summary>
public sealed partial class BrokerStatementCashEndpointTests : IDisposable
{
    private const string Provider = "testbroker";
    private const string External = "SYNTHETIC-MAY";
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string Actor = "cash-analyst";
    private const UserPermission Analyst = UserPermission.ManageDirectLending | UserPermission.ViewTrades;
    private readonly Guid _account = Guid.NewGuid();
    private readonly Guid _fund = Guid.NewGuid();
    private readonly string _root = StatementConnectorTestData.CreateTempRoot("broker-statement-cash");
    private readonly ILedgerJournalStore _ledger = Substitute.For<ILedgerJournalStore>();
    private readonly SyntheticBrokerClock _clock = new();
    private static readonly DateOnly Start = new(2026, 5, 1);
    private static readonly DateOnly End = new(2026, 5, 31);

    [Fact]
    public async Task MayStatement_FeeAndTimingExceptionsRemainOpenAcrossClaimRetryAndRestart()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        var claimPath = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCashInvestigate, "runId", run.RunId);
        BrokerStatementCashInvestigationDto claim;
        await using (var host = await HostAsync())
        {
            using var client = host.GetTestClient();
            var empty = await client.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct);
            empty!.Reviews.Should().BeEmpty();
            empty.Selected.Should().BeNull();
            using var missing = await client.PostAsJsonAsync(path, new { }, ct);
            missing.StatusCode.Should().Be(HttpStatusCode.Conflict, "no scoped delivery has been retained yet");

            await SyncAsync(host.Services, ct);
            var comparison = await PostAsync(client, path, new { }, ct);
            comparison.RunId.Should().Be(run.RunId);
            comparison.FundAccountId.Should().Be(_account);
            comparison.PeriodStart.Should().Be(Start);
            comparison.PeriodEnd.Should().Be(End);
            comparison.CanInvestigate.Should().BeTrue();
            var review = comparison.Selected!;
            review.Warnings.Should().NotBeEmpty("an observation cannot establish full-period coverage");
            review.Summary.MatchedCount.Should().Be(1);
            review.Summary.OpenCount.Should().Be(2);
            review.Rows.Should().HaveCount(3, "a June-only transaction is outside the May statement period");
            review.Rows.Single(r => r.Classification == "Matched").Statement!.TransactionId.Should().Be("may-income");
            var timing = review.Rows.Single(r => r.Classification == "TimingDifference");
            timing.Statement!.Date.Should().Be(new DateOnly(2026, 5, 27));
            timing.Broker!.Date.Should().Be(new DateOnly(2026, 5, 28));
            var fee = review.Rows.Single(r => r.Classification == "FeeDiscrepancy");
            fee.Statement!.SourceRow.Should().Be(3);
            fee.Statement.Amount.Should().Be(-2m);
            fee.Broker!.Amount.Should().Be(-3.25m);
            fee.BrokerMinusStatement.Should().Be(-1.25m, "the broker debited an extra USD 1.25");
            fee.NextAction.Should().NotBeNullOrWhiteSpace();
            claim = new(review.Summary.ReviewId, fee.RowId);
            var first = await PostAsync(client, claimPath, claim, ct);
            var assigned = first.Selected!.Rows.Single(r => r.RowId == fee.RowId);
            assigned.Investigator.Should().Be(Actor);
            assigned.ClaimedAtUtc.Should().NotBeNull();
            first.Selected.Summary.OpenCount.Should().Be(2);
            _clock.Now = _clock.Now.AddMinutes(1);
            var retry = await PostAsync(client, claimPath, claim, ct);
            retry.Selected.Should().BeEquivalentTo(first.Selected);
            var repeated = await PostAsync(client, path, new { }, ct);
            repeated.Reviews.Should().ContainSingle();
            repeated.Selected.Should().BeEquivalentTo(first.Selected);
        }

        await using var restarted = await HostAsync();
        using var freshClient = restarted.GetTestClient();
        var restored = await freshClient.GetFromJsonAsync<BrokerStatementCashQueueDto>($"{path}?reviewId={claim.ReviewId}", ct);
        restored!.Selected!.Summary.OpenCount.Should().Be(2);
        restored.Selected.Rows.Single(r => r.RowId == claim.RowId).Investigator.Should().Be(Actor);
        var feed = restarted.Services.GetRequiredService<IReconciliationApiService>();
        var cases = await feed.ListOpenCasesAsync(new(Tenant, Company), ct);
        cases.Select(item => item.CaseId).Should().BeEquivalentTo(run.CaseIds);
        _ledger.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("other-tenant", Company, Analyst, true)]
    [InlineData(Tenant, "other-company", Analyst, true)]
    [InlineData(Tenant, Company, UserPermission.ManageDirectLending, true)]
    [InlineData(Tenant, Company, Analyst, false)]
    public async Task ScopedStatement_WrongOwnershipOrMissingBrokerAuthority_DeniesReadsAndWrites(
        string tenant, string company, UserPermission permissions, bool accountGrant)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        await using var owner = await HostAsync();
        await SyncAsync(owner.Services, ct);
        await using var caller = await HostAsync(tenant, company, permissions, accountGrant);
        using var client = caller.GetTestClient();
        using var read = await client.GetAsync(path, ct);
        read.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        using var compare = await client.PostAsJsonAsync(path, new { }, ct);
        compare.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        using var authorized = owner.GetTestClient();
        var unchanged = await authorized.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct);
        unchanged!.Reviews.Should().BeEmpty();
        _ledger.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task NonSessionPrincipal_CannotClaimAnInvestigationOrCreateAComparison()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        await using var owner = await HostAsync();
        await SyncAsync(owner.Services, ct);
        using var analyst = owner.GetTestClient();
        var review = (await PostAsync(analyst, path, new { }, ct)).Selected!;
        var fee = review.Rows.Single(row => row.Classification == "FeeDiscrepancy");
        await using var admin = await HostAsync(permissions: Analyst | UserPermission.AdminMaintenance, anonymous: true);
        using var client = admin.GetTestClient();
        using var capture = await client.PostAsJsonAsync(path, new { }, ct);
        using var claim = await client.PostAsJsonAsync(path + "/investigate",
            new BrokerStatementCashInvestigationDto(review.Summary.ReviewId, fee.RowId), ct);
        capture.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        claim.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var variant = await HostAsync(tenant: Tenant.ToUpperInvariant(), company: Company.ToUpperInvariant());
        using var reader = variant.GetTestClient();
        (await reader.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct))!.Selected.Should().BeEquivalentTo(review);
    }

    [Fact]
    public async Task ScopedReader_MayInspectEvidenceButCannotCaptureOrClaimAnException()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        var claimPath = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCashInvestigate, "runId", run.RunId);
        await using var owner = await HostAsync();
        await SyncAsync(owner.Services, ct);
        using var analyst = owner.GetTestClient();
        var saved = await PostAsync(analyst, path, new { }, ct);
        var review = saved.Selected!;
        var exception = review.Rows.Single(r => r.Classification == "FeeDiscrepancy");
        await using var reader = await HostAsync(permissions: UserPermission.ViewDirectLending | UserPermission.ViewTrades);
        using var client = reader.GetTestClient();
        var visible = await client.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct);
        visible!.CanInvestigate.Should().BeFalse();
        visible.Selected.Should().BeEquivalentTo(review);
        using var denied = await client.PostAsJsonAsync(path, new { }, ct);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var claim = await client.PostAsJsonAsync(claimPath,
            new BrokerStatementCashInvestigationDto(review.Summary.ReviewId, exception.RowId), ct);
        claim.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var unchanged = await analyst.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct);
        unchanged!.Selected.Should().BeEquivalentTo(review);
        _ledger.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task NewObservation_PreservesEarlierUnresolvedFeeAndTheFirstInvestigator()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        await using var first = await HostAsync();
        await using var second = await HostAsync(actor: "second-analyst");
        using var client = first.GetTestClient();
        using var other = second.GetTestClient();
        await SyncAsync(first.Services, ct);
        var reviews = await Task.WhenAll(PostAsync(client, path, new { }, ct), PostAsync(other, path, new { }, ct));
        var original = reviews[0].Selected!;
        reviews[1].Reviews.Should().ContainSingle().Which.Should().Be(original.Summary);
        var matched = original.Rows.Single(row => row.Classification == "Matched");
        var fee = original.Rows.Single(row => row.Classification == "FeeDiscrepancy");
        var claimPath = path + "/investigate";
        using var invalid = await client.PostAsJsonAsync(claimPath, new BrokerStatementCashInvestigationDto(
            original.Summary.ReviewId, matched.RowId), ct);
        invalid.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var claim = new BrokerStatementCashInvestigationDto(original.Summary.ReviewId, fee.RowId);
        var competing = await Task.WhenAll(client.PostAsJsonAsync(claimPath, claim, ct), other.PostAsJsonAsync(claimPath, claim, ct));
        competing.Select(response => response.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        var winner = competing[0].IsSuccessStatusCode ? Actor : "second-analyst";
        foreach (var response in competing)
            response.Dispose();

        _clock.Now = _clock.Now.AddHours(2);
        _clock.Fee = -2m;
        var sync = first.Services.GetRequiredService<BrokeragePortfolioSyncService>();
        await sync.RunSyncAsync(_account, null, ct, Tenant, Company);
        using var conflict = await client.PostAsJsonAsync(path, new { }, ct);
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict, "a changed amount cannot overwrite an immutable broker ID");
        (await client.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct))!.Reviews.Should().ContainSingle();

        _clock.Now = _clock.Now.AddHours(1);
        _clock.Fee = -3.25m;
        _clock.IncludeRebate = true;
        await sync.RunSyncAsync(_account, null, ct, Tenant, Company);
        var next = await PostAsync(client, path, new { }, ct);
        next.Reviews.Should().HaveCount(2);
        next.Selected!.Summary.OpenCount.Should().Be(3, "a separate rebate cannot silently net out the original fee");
        next.Selected.Rows.Single(row => row.Classification == "BrokerOnly").Broker!.Amount.Should().Be(1.25m);
        next.Selected.Summary.ReviewId.Should().NotBe(original.Summary.ReviewId);
        var prior = await client.GetFromJsonAsync<BrokerStatementCashQueueDto>($"{path}?reviewId={original.Summary.ReviewId}", ct);
        prior!.Selected!.Summary.OpenCount.Should().Be(2);
        var saved = prior.Selected.Rows.Single(row => row.RowId == fee.RowId);
        saved.Investigator.Should().Be(winner);
        saved.BrokerMinusStatement.Should().Be(-1.25m);
        _ledger.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("index")]
    [InlineData("body")]
    [InlineData("missing-index")]
    public async Task CorruptRetainedEvidence_DoesNotResetOrOverwriteOpenReviews(string damage)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        await using var host = await HostAsync();
        using var client = host.GetTestClient();
        await SyncAsync(host.Services, ct);
        var original = await PostAsync(client, path, new { }, ct);
        original.Selected!.Summary.OpenCount.Should().Be(2);
        var directory = Path.Combine(_root, "reconciliation", "broker-statement-cash");
        var file = Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories)
            .Single(item => (Path.GetFileName(item) == "index.json") == (damage != "body"));
        if (damage == "missing-index")
            File.Delete(file);
        else
            await File.WriteAllTextAsync(file, "{}", ct);
        using var read = await client.GetAsync(path, ct);
        using var retry = await client.PostAsJsonAsync(path, new { }, ct);
        read.StatusCode.Should().Be(HttpStatusCode.Conflict);
        retry.StatusCode.Should().Be(HttpStatusCode.Conflict);
        if (damage == "missing-index")
            File.Exists(file).Should().BeFalse();
        else
            (await File.ReadAllTextAsync(file, ct)).Should().Be("{}");
        _ledger.ReceivedCalls().Should().BeEmpty();
    }

    private static async Task<BrokerStatementCashQueueDto> PostAsync<T>(HttpClient client, string path, T request, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(path, request, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<BrokerStatementCashQueueDto>(ct))!;
    }

    [Fact]
    public async Task RenamedBrokerActivityJson_CannotReconcileAgainstItself()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var run = await ImportAsync(ct, brokerMirror: true);
        var path = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunBrokerCash, "runId", run.RunId);
        await using var host = await HostAsync();
        await SyncAsync(host.Services, ct);
        using var client = host.GetTestClient();
        using var compare = await client.PostAsJsonAsync(path, new { }, ct);
        compare.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await compare.Content.ReadAsStringAsync(ct)).Should().Contain("separate statement file");
        (await client.GetFromJsonAsync<BrokerStatementCashQueueDto>(path, ct))!.Reviews.Should().BeEmpty();
        _ledger.ReceivedCalls().Should().BeEmpty();
    }

    private async Task<StatementImportCommitResultDto> ImportAsync(CancellationToken ct, bool brokerMirror = false)
    {
        var accounts = Accounts();
        await accounts.CreateAccountAsync(new CreateAccountRequest(_account, AccountTypeDto.Brokerage,
            External, "Synthetic brokerage", "USD", _clock.Now, Actor, FundId: _fund, Institution: Provider), ct);
        await Registry().BindAsync(_fund.ToString("D"), Tenant, Company, ct);
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        var importer = new StatementImportService(new StatementConnectorRegistry(
            [new CsvStatementConnector(catalog), new AlpacaActivityStatementConnector(catalog, [], [])]),
            catalog, Workflow(), _root);
        var csv = Encoding.UTF8.GetBytes(
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId\n" +
            $"{External},XYZ,0,0,12.50,dividend,2026-05-01,,USD,,may-income\n" +
            $"{External},,0,0,-2,fee,2026-05-15,,USD,,may-fee\n" +
            $"{External},XYZ,0,0,18,dividend,2026-05-27,,USD,,may-late\n");
        var connector = CsvStatementConnector.ConnectorId;
        if (brokerMirror)
        {
            var activity = await _clock.GetActivitySnapshotAsync(External, null, ct);
            var snapshot = new AlpacaStatementSnapshot("alpaca", External, _clock.Now,
                activity with { ProviderId = "alpaca", CashTransactions = activity.CashTransactions.Take(3).ToArray() }, null);
            csv = Encoding.UTF8.GetBytes("  " + JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            connector = AlpacaActivityStatementConnector.ConnectorId;
        }
        return await importer.CommitAsync(new StatementImportCommitRequest(
            new StatementSourceDocument("may.csv", csv), connector,
            "broker", Provider, _account.ToString("D"), External, Start, End, null, Actor)
        {
            AccountingScope = new(_fund.ToString("D"), Guid.NewGuid(), Guid.NewGuid(), End),
            TenantId = Tenant,
            CompanyId = Company
        }, ct);
    }

    private InMemoryFundAccountService Accounts() => new(Path.Combine(_root, "accounts.json"));
    private FileFundProfileTenancyRegistry Registry() => new(Path.Combine(_root, "tenancy.json"));

    private StatementRunWorkflowService Workflow()
    {
        var writer = new AtomicFileWriterAdapter();
        var imports = new JsonCanonicalStatementStore(_root, writer);
        return new StatementRunWorkflowService(imports, new JsonReconciliationCaseStore(_root, writer),
            new JsonReconciliationBreakStore(_root, writer), new CsvBrokerStatementService(imports),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()),
            recoveryRepository: new FileStatementRunRecoveryRepository(_root),
            matchArtifactStore: new FileStatementRunMatchArtifactStore(_root, writer),
            caseworkCommitStore: new FileStatementCaseworkCommitStore(_root, writer));
    }

    private async Task SyncAsync(IServiceProvider services, CancellationToken ct, int expectedCash = 4)
    {
        var sync = services.GetRequiredService<BrokeragePortfolioSyncService>();
        await sync.LinkAccountAsync(_account, new(Provider, External), ct);
        _clock.Now = new DateTimeOffset(2026, 6, 3, 14, 0, 0, TimeSpan.Zero);
        var status = await sync.RunSyncAsync(_account, null, ct, Tenant, Company);
        status.CashTransactionCount.Should().Be(expectedCash);
    }

    private Task<SharedEndpointGraph.EndpointTestApp> HostAsync(string tenant = Tenant, string company = Company,
        UserPermission permissions = Analyst, bool accountGrant = true, string actor = Actor, bool anonymous = false) =>
        SharedEndpointGraph.CreateAsync("broker-statement-cash", static () => WebApplication.CreateBuilder(), services =>
        {
            var accounts = Accounts();
            var tenancy = Registry();
            var scoped = Substitute.For<IScopedAuthorizationService>();
            scoped.AuthorizeAsync(actor, Arg.Any<UserPermission>(), AccessScopeKindDto.Account, _account,
                permissions, Arg.Any<CancellationToken>()).Returns(call =>
            {
                var required = call.ArgAt<UserPermission>(1);
                return new ScopedAuthorizationDecisionDto(accountGrant && permissions.HasFlag(required),
                    actor, required, AccessScopeKindDto.Account, _account, "synthetic permission");
            });
            services.AddSingleton(scoped);
            services.AddSingleton<IAccountQueryService>(accounts);
            services.AddSingleton<IFundProfileTenancyRegistry>(tenancy);
            services.AddSingleton<IReconciliationApiService>(new ReconciliationApiService(Workflow(), accounts, tenancy));
            services.AddSingleton<ICanonicalStatementStore>(new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()));
            services.AddSingleton<IStatementRunRecoveryRepository>(new FileStatementRunRecoveryRepository(_root));
            services.AddSingleton<IStatementRunMatchArtifactStore>(new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()));
            services.AddSingleton(_ledger);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(new BrokeragePortfolioSyncOptions(_root, TimeSpan.FromMinutes(30), Provider));
            services.AddSingleton<IBrokeragePortfolioSync>(_clock);
            services.AddSingleton<IBrokerageActivitySync>(_clock);
            services.AddSingleton<BrokeragePortfolioSyncService>();
            services.AddSingleton(new FileBrokerStatementCashStore(_root));
            services.AddSingleton<IBrokerStatementCashSource>(sp => sp.GetRequiredService<BrokeragePortfolioSyncService>());
            services.AddSingleton<BrokerStatementCashService>();
            services.AddSingleton<IReconciliationBreakQueueRepository>(Cases());
        }, context =>
        {
            if (anonymous)
                context.Items[LoginSessionMiddleware.AnonymousPrincipalKey] = true;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
        }, static app => app.MapWorkstationEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private sealed class SyntheticBrokerClock : TimeProvider, IBrokeragePortfolioSync, IBrokerageActivitySync
    {
        public DateTimeOffset Now { get; set; } = new(2026, 4, 30, 12, 0, 0, TimeSpan.Zero);
        public decimal Fee { get; set; } = -3.25m;
        public bool IncludeRebate { get; set; }
        public bool OmitFee { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public string ProviderId => Provider;

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto(Provider, externalAccountId, "Synthetic brokerage", "active", "USD", Now),
                new BrokerageBalanceSnapshotDto(500m, 500m, 0m, "USD"), [], Now, IsComplete: true));
        }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            BrokerageCashTransactionDto[] rebates = IncludeRebate
                ? [new("may-rebate", "FEE", 1.25m, "USD", new(2026, 5, 31, 14, 0, 0, TimeSpan.Zero))] : [];
            BrokerageCashTransactionDto[] fees = OmitFee
                ? [] : [new("may-fee", "FEE", Fee, "USD", new(2026, 5, 15, 14, 0, 0, TimeSpan.Zero))];
            return Task.FromResult(new BrokerageActivitySnapshotDto(Provider, externalAccountId, Now, [], [],
            [
                .. rebates,
                new("may-income", "DIV", 12.50m, "USD", new(2026, 5, 1, 14, 0, 0, TimeSpan.Zero), "XYZ"),
                .. fees,
                new("may-late", "DIV", 18m, "USD", new(2026, 5, 28, 14, 0, 0, TimeSpan.Zero), "XYZ"),
                new("june-only", "DIV", 25m, "USD", new(2026, 6, 2, 14, 0, 0, TimeSpan.Zero), "XYZ")
            ]));
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
