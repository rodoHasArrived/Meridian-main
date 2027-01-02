using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

/// <summary>GET /api/security-master/{securityId}/revisions/{version}/usage.</summary>
public sealed class SecurityRevisionUsageEndpointTests : IDisposable
{
    private const UserPermission Everything = UserPermission.ViewSecurityMaster | UserPermission.ViewLedgerReports
        | UserPermission.ViewStrategies | UserPermission.ViewReporting;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid Bond = Guid.Parse("b1000000-0000-0000-0000-000000000001");
    private static readonly Guid OwnBook = Guid.Parse("b1000000-0000-0000-0000-000000000002");
    private static readonly Guid ForeignBook = Guid.Parse("b1000000-0000-0000-0000-000000000003");
    private static readonly Guid Journal = Guid.Parse("b1000000-0000-0000-0000-000000000004");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-revision-usage-{Guid.NewGuid():N}");
    private readonly IAssetAccountingEventProjectionStore _events = Substitute.For<IAssetAccountingEventProjectionStore>();
    private readonly ISecurityCashFlowReceiptStore _receipts = Substitute.For<ISecurityCashFlowReceiptStore>();
    private readonly IStrategyRepository _runs = Substitute.For<IStrategyRepository>();
    private readonly StrategyBuilderEvidenceStore _research;
    private ReportPackWorkflowService? _reports;
    private ILedgerJournalStore? _ledger;
    private bool _allowLedgerScope = true;
    private string? _principalMarker;

    public SecurityRevisionUsageEndpointTests()
    {
        _research = new(_root);
        _events.ListBooksUsingSecurityVersionAsync(Bond, 3, Arg.Any<CancellationToken>()).Returns([OwnBook, ForeignBook]);
        _events.ListBySecurityVersionAsync(Bond, 3, Arg.Is<IReadOnlyCollection<Guid>>(books => books.Count == 1 && books.Contains(OwnBook)),
            Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
            [
                Use("b2000000-0000-0000-0000-000000000001", Journal, "Posted"),
                Use("b2000000-0000-0000-0000-000000000002", Journal, "Reconciled"),
                Use("b2000000-0000-0000-0000-000000000003", null, "Drafted")
            ]);
        _receipts.FindBySecurityVersionAsync(Bond, 3, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
            new SecurityCashFlowReceiptSearch([new(new string('a', 64), "bond-v4", new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero))], Complete: false));
        _runs.QueryVisibleRunsAsync(default!, default, default).ReturnsForAnyArgs([Run("used", 3), Run("other-version", 2), Run("oversized", null)]);
    }

    [Fact]
    public async Task SeededBondRevision_ListsEveryTracedRecord_AndNamesWhatCannotBeTraced()
    {
        await _research.AppendEvidenceAsync("tenant", "company", Research(3));
        await _research.AppendEvidenceAsync("tenant", "company", Research(2));
        await _research.AppendEvidenceAsync("other-tenant", "company", Research(3));

        var usage = await ReadAsync(Everything);

        usage.SecurityId.Should().Be(Bond);
        usage.Version.Should().Be(3);
        usage.Truncated.Should().BeFalse();
        usage.Items.GroupBy(item => item.Kind).ToDictionary(group => group.Key, group => group.Count()).Should().BeEquivalentTo(
            new Dictionary<string, int>
            {
                ["accounting-event-projection"] = 3,
                ["journal-entry"] = 1,
                ["backtest-run"] = 1,
                ["strategy-evidence"] = 1
            });
        usage.Items.Take(4).Select(item => item.Kind).Distinct().Should().Equal("accounting-event-projection", "journal-entry");
        usage.Items.Single(item => item.Kind == "journal-entry").JournalEntryId.Should().Be(Journal);
        usage.Items.Single(item => item.Kind == "backtest-run").Id.Should().Be("used");
        usage.Untraced.Select(gap => gap.Kind).Should().Contain(["tax-lot", "journal-leg", "price-receipt", "certified-report",
            "cash-flow-receipt", "backtest-run"]);
        usage.Untraced.Should().Contain(gap => gap.Kind == "backtest-run" && gap.Reason.StartsWith("1 backtests used too many securities"));
        usage.Untraced.Should().NotContain(gap => gap.Kind == "strategy-evidence");
        usage.Untraced.Should().ContainSingle(gap => gap.Kind == "cash-flow-receipt")
            .Which.Reason.Should().Contain("tenant and company");
        await _receipts.DidNotReceiveWithAnyArgs().FindBySecurityVersionAsync(default, default, default, default);
    }

    [Fact]
    public async Task PostedLotsAndLines_KeepOpeningAndReliefDistinctAndDeduplicateTheJournal()
    {
        var lot = Guid.NewGuid();
        var opening = new LedgerSecurityRevisionUse(Guid.NewGuid(), "Acquisition", OwnBook, "own-fund", "Primary",
            Guid.NewGuid(), Journal, new(2026, 1, 1), lot, null);
        var relief = opening with
        {
            MutationBatchId = Guid.NewGuid(),
            MutationKind = "Disposal",
            EffectiveDate = new(2026, 4, 1),
            PeriodId = Guid.NewGuid(),
            JournalEntryId = Guid.NewGuid()
        };
        var leg = relief with { TaxLotRecordId = null, JournalLegId = Guid.NewGuid() };
        SeedPostings([opening, relief, leg]);

        var usage = await ReadAsync(Everything);

        var lots = usage.Items.Where(item => item.Kind == "tax-lot").ToArray();
        lots.Should().HaveCount(2).And.OnlyContain(item => item.Id == lot.ToString("D") && item.LedgerBookId == OwnBook);
        lots.Select(item => item.MutationBatchId).Should().Equal(opening.MutationBatchId, relief.MutationBatchId);
        lots.Select(item => item.PeriodId).Should().Equal(opening.PeriodId, relief.PeriodId);
        var line = usage.Items.Should().ContainSingle(item => item.Kind == "journal-leg").Which;
        line.Id.Should().Be(leg.JournalLegId.ToString());
        line.MutationBatchId.Should().Be(relief.MutationBatchId);
        line.JournalEntryId.Should().Be(relief.JournalEntryId);
        usage.Items.Where(item => item.Kind == "journal-entry").Select(item => item.JournalEntryId)
            .Should().Equal(Journal, relief.JournalEntryId);
        usage.Untraced.Should().Contain(gap => gap.Kind == "tax-lot" && gap.Reason.Contains("unpinned"));
        usage.Untraced.Should().Contain(gap => gap.Kind == "journal-leg");
        usage.Truncated.Should().BeFalse();
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("api-key")]
    [InlineData("ledger-scope")]
    [InlineData("role")]
    public async Task PostedLotsAndLines_RequireInteractiveScopedLedgerAccess(string denial)
    {
        _principalMarker = denial switch
        {
            "anonymous" => LoginSessionMiddleware.AnonymousPrincipalKey,
            "api-key" => ApiKeyMiddleware.ApiKeyPrincipalKey,
            _ => null
        };
        _allowLedgerScope = denial != "ledger-scope";
        var batch = Guid.NewGuid();
        var reader = SeedPostings([new(batch, "Acquisition", OwnBook, "own-fund", "Primary",
            Guid.NewGuid(), Journal, new(2026, 1, 1), Guid.NewGuid(), null)]);

        var usage = await ReadAsync(denial == "role" ? UserPermission.ViewSecurityMaster : Everything);

        usage.Items.Should().NotContain(item => item.Kind == "tax-lot" || item.Kind == "journal-leg");
        usage.Items.Should().NotContain(item => item.Kind == "accounting-event-projection" || item.Kind == "journal-entry");
        JsonSerializer.Serialize(usage).Should().NotContain(batch.ToString("D")).And.NotContain(Journal.ToString("D"));
        usage.Untraced.Should().Contain(gap => gap.Kind == "tax-lot");
        await _events.DidNotReceiveWithAnyArgs().ListBySecurityVersionAsync(default, default, default!, default, default);
        if (!_allowLedgerScope)
            reader.ReceivedCalls().Should().ContainSingle();
        else
            reader.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task PostingSource_BoundsResultsWithoutDroppingPreviouslyTracedRecords()
    {
        var row = new LedgerSecurityRevisionUse(Guid.NewGuid(), "Disposal", OwnBook, "own-fund", "Primary",
            Guid.NewGuid(), Journal, new(2026, 1, 1), Guid.NewGuid(), null);
        SeedPostings(Enumerable.Range(0, 201).Select(_ => row with { TaxLotRecordId = Guid.NewGuid() }).ToArray());
        var usage = await ReadAsync(Everything);
        usage.Items.Count(item => item.Kind == "tax-lot").Should().Be(200);
        usage.Items.Count(item => item.Kind == "accounting-event-projection").Should().Be(3);
        usage.Truncated.Should().BeTrue();
    }

    private ILedgerSecurityRevisionReader SeedPostings(IReadOnlyList<LedgerSecurityRevisionUse> records)
    {
        _ledger = Substitute.For<ILedgerJournalStore, ILedgerSecurityRevisionReader>();
        var reader = (ILedgerSecurityRevisionReader)_ledger;
        reader.FindLotAndJournalUsesAsync(Bond, 3, "tenant", "company", Arg.Any<Func<Guid, Task<string?>>>(), 201,
            Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var authorize = call.ArgAt<Func<Guid, Task<string?>>>(4);
                if (await authorize(ForeignBook) is not null)
                    throw new InvalidOperationException("An out-of-scope book passed the ownership check.");
                return await authorize(OwnBook) == "own-fund" ? records : Array.Empty<LedgerSecurityRevisionUse>();
            });
        return reader;
    }

    [Fact]
    public async Task ResearchThatRecordedNoSecurityVersions_IsNamedAsAGap()
    {
        var backtest = Research(3);
        await _research.AppendEvidenceAsync("tenant", "company", backtest with { Kind = StrategyBuilderEvidenceKind.CostSensitivity, Backtest = null, CostSensitivity = new([], null) });
        await _research.AppendEvidenceAsync("tenant", "company", Research(3) with { Backtest = backtest.Backtest! with { SecurityTermInputs = null } });

        var usage = await ReadAsync(Everything);

        usage.Items.Should().NotContain(item => item.Kind == "strategy-evidence");
        usage.Untraced.Should().ContainSingle(gap => gap.Kind == "strategy-evidence")
            .Which.Reason.Should().Be("2 research records did not record which security versions they read.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportsThatCannotBeTracedWithoutTheAccountingRecords_AreNamedAsAGap(bool canReadLedger)
    {
        _reports = new ReportPackWorkflowService(new SeededReports([]), new InMemoryReportPackSecurityLineIndex());
        _events.ListBooksUsingSecurityVersionAsync(Bond, 3, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("Synthetic outage."));

        var usage = await ReadAsync(canReadLedger ? Everything : Everything & ~UserPermission.ViewLedgerReports);

        usage.Untraced.Should().ContainSingle(gap => gap.Kind == "certified-report").Which.Reason.Should().Contain("accounting records");
    }

    [Fact]
    public async Task UnreadableReports_DoNotRemoveTheAccountingRecordsAlreadyFound()
    {
        var index = Substitute.For<IReportPackSecurityLineIndex>();
        index.WhenForAnyArgs(item => item.LookupByFund(default, default!)).Do(_ => throw new TimeoutException("Synthetic outage."));
        _reports = new ReportPackWorkflowService(new SeededReports([]), index);

        var usage = await ReadAsync(Everything);

        usage.Items.Should().Contain(item => item.Kind == "accounting-event-projection").And.Contain(item => item.Kind == "journal-entry");
        usage.Untraced.Should().ContainSingle(gap => gap.Kind == "certified-report").Which.Reason.Should().Be("The retained records could not be read.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedReport_IsListedOnlyWhenItCitesATracedJournalForThisSecurity(bool postingOnly)
    {
        if (postingOnly)
        {
            _events.ListBooksUsingSecurityVersionAsync(Bond, 3, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("Synthetic outage."));
            SeedPostings([new(Guid.NewGuid(), "Disposal", OwnBook, "own-fund", "Primary",
                Guid.NewGuid(), Journal, new(2026, 6, 30), Guid.NewGuid(), null)]);
        }
        var policy = new ReportAccessPolicyDto(CompanyId: "company");
        var cited = Report(new("nav.line", "ledger", Journal.ToString("D"), "ev-1", LedgerEntryId: Journal.ToString("D"), SecurityMasterId: Bond.ToString("D")));
        _reports = new ReportPackWorkflowService(new SeededReports([
            cited,
            cited with { ReportId = Guid.NewGuid(), State = ReportPackWorkflowStateDto.Draft },
            cited with { ReportId = Guid.NewGuid(), CompanyId = "another-company" },
            Report(new("nav.line", "ledger", "x", "ev-2", LedgerEntryId: Guid.NewGuid().ToString("D"), SecurityMasterId: Bond.ToString("D"))),
            Report(new("nav.line", "ledger", "x", "ev-3", LedgerEntryId: Journal.ToString("D"), SecurityMasterId: Guid.NewGuid().ToString("D")))
        ]), new InMemoryReportPackSecurityLineIndex());

        var report = (await ReadAsync(Everything)).Items.Should().ContainSingle(item => item.Kind == "certified-report").Subject;

        report.Id.Should().Be($"{cited.ReportId:D}:1");
        report.JournalEntryId.Should().Be(Journal);
        (await ReadAsync(Everything & ~UserPermission.ViewReporting)).Items.Should().NotContain(item => item.Kind == "certified-report");

        ReportPackWorkflowRecordDto Report(ReportPackLineProvenanceDto line) => new(Guid.NewGuid(), "own-fund", "own-account", "2026-06",
            new VersionedReportTemplateIdDto("nav-pack", 1), ReportPackWorkflowStateDto.Published, 1, DateTimeOffset.UnixEpoch, "analyst",
            DateTimeOffset.UnixEpoch, [], null, [line])
        {
            TenantId = "tenant",
            CompanyId = "company",
            AccessPolicy = policy,
            AccessPolicySnapshotHash = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(policy))
        };
    }

    [Fact]
    public async Task ForeignBooks_AreNeverReadOrMentioned()
    {
        await ReadAsync(Everything);

        await _events.DidNotReceive().ListBySecurityVersionAsync(Arg.Any<Guid>(), Arg.Any<long>(),
            Arg.Is<IReadOnlyCollection<Guid>>(books => books.Contains(ForeignBook)), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SecurityMasterViewerWithoutOtherRoles_SeesGapsInsteadOfRecords()
    {
        var usage = await ReadAsync(UserPermission.ViewSecurityMaster);

        usage.Items.Should().BeEmpty();
        usage.Untraced.Select(gap => gap.Kind).Should().Contain(["accounting-event-projection", "backtest-run", "strategy-evidence"]);
        await _events.DidNotReceiveWithAnyArgs().ListBooksUsingSecurityVersionAsync(default, default, default);
        await _runs.DidNotReceiveWithAnyArgs().QueryVisibleRunsAsync(default!, default, default);
    }

    [Theory]
    [InlineData("tenant", "company")]
    [InlineData("tenant", "another-company")]
    [InlineData("other-tenant", "company")]
    public async Task SharedSecurity_UnownedReceiptActivityCannotChangeTheScopedResponse(string tenant, string company)
    {
        await using var app = await HostAsync(UserPermission.ModifySecurityMaster, tenant, company);
        using var client = app.GetTestClient();
        var route = $"/api/security-master/{Bond}/revisions/3/usage";

        // No receipt carries an owner. Neither the shared bond nor its exact revision establishes one.
        _receipts.FindBySecurityVersionAsync(Bond, 3, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowReceiptSearch([], Complete: true));
        var empty = await client.GetStringAsync(route);
        var foreign = new SecurityCashFlowReceiptMatch(new string('c', 64), "foreign-model", DateTimeOffset.UnixEpoch);
        _receipts.FindBySecurityVersionAsync(Bond, 3, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityCashFlowReceiptSearch(Enumerable.Repeat(foreign, 201).ToArray(), Complete: false));
        var populated = await client.GetStringAsync(route);

        populated.Should().Be(empty, "even truncation and search limits could disclose another company's activity");
        var usage = JsonSerializer.Deserialize<SecurityRevisionUsageDto>(populated, Json)!;
        usage.Truncated.Should().BeFalse();
        usage.Items.Should().BeEmpty();
        usage.Untraced.Should().ContainSingle(gap => gap.Kind == "cash-flow-receipt")
            .Which.Reason.Should().Contain("tenant and company");
        await _receipts.DidNotReceiveWithAnyArgs().FindBySecurityVersionAsync(default, default, default, default);
    }

    [Theory]
    [InlineData("all", "company")]
    [InlineData("tenant", "all")]
    [InlineData("tenant", "")]
    public async Task UnresolvedScope_IsForbidden(string tenant, string company)
    {
        await using var app = await HostAsync(Everything, tenant, company);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/{Bond}/revisions/3/usage");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await _events.DidNotReceiveWithAnyArgs().ListBooksUsingSecurityVersionAsync(default, default, default);
        await _receipts.DidNotReceiveWithAnyArgs().FindBySecurityVersionAsync(default, default, default, default);
    }

    [Fact]
    public async Task UnreadableStore_IsAGap_NotAnEmptyResult()
    {
        _events.ListBooksUsingSecurityVersionAsync(Bond, 3, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("Synthetic outage."));

        var usage = await ReadAsync(Everything);

        usage.Items.Should().NotContain(item => item.Kind == "accounting-event-projection");
        usage.Untraced.Should().Contain(gap => gap.Kind == "accounting-event-projection" && gap.Reason == "The retained records could not be read.");
    }

    [Theory]
    [InlineData(3, UserPermission.ViewStrategies, HttpStatusCode.Forbidden)]
    [InlineData(0, Everything, HttpStatusCode.BadRequest)]
    [InlineData(6, Everything, HttpStatusCode.NotFound)]
    public async Task InvalidRequests_AreRefused(long version, UserPermission permissions, HttpStatusCode expected)
    {
        await using var app = await HostAsync(permissions);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/{Bond}/revisions/{version}/usage");
        response.StatusCode.Should().Be(expected);
    }

    private async Task<SecurityRevisionUsageDto> ReadAsync(UserPermission permissions)
    {
        await using var app = await HostAsync(permissions);
        using var response = await app.GetTestClient().GetAsync($"/api/security-master/{Bond}/revisions/3/usage");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<SecurityRevisionUsageDto>(Json))!;
    }

    private static AssetAccountingEventRevisionUse Use(string id, Guid? journal, string stage)
        => new(Guid.Parse(id), 1, 4, "InterestAccrual", OwnBook, new DateOnly(2026, 6, 30), journal, stage);

    private static StrategyRunEntry Run(string id, long? version)
        => new(id, "carry", "Carry", RunType.Backtest, new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero),
            Result(version));

    private static BacktestResult Result(long? version)
    {
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var coverage = new BacktestInputCoverage(1m, [], []);
        coverage = version is { } value
            ? coverage with
            {
                SecurityInputs = [new("ALP31", from, from.AddDays(30), from, ReplayIdentityLookup.WindowChecked, Bond, true, Bond, value,
                    SecurityStatusDto.Active, SecurityLotUnitKind.FaceValue, 0.01m, ReplayTickLookup.Unavailable, [])]
            }
            : coverage with { OmittedSecurityInputs = new(new string('b', 64), 4_000, 9_000) };
        var metrics = new BacktestMetrics(100_000m, 110_000m, 10_500m, 10_000m, 0.10m, 0.21m, 1.4, 1.8, 1.1, 2_000m, 0.02m, 9, 2.1, 0.6,
            20, 12, 8, 50m, 0m, 0m, 0.2, new Dictionary<string, SymbolAttribution>());
        return new BacktestResult(new BacktestRequest(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), ["ALP31"], 100_000m),
            new HashSet<string> { "ALP31" }, [], [], [], metrics, new Meridian.Ledger.Ledger(), TimeSpan.FromSeconds(1), 100)
        {
            EngineMetadata = new BacktestEngineMetadata("MeridianNative") { InputCoverage = coverage }
        };
    }

    private static StrategyBuilderEvidenceRecord Research(long version)
    {
        var definition = StrategyDefinitionExamples.MeanReversionDip("SYN");
        var summary = new StrategyBuilderBacktestSummary(100m, 100m, 0m, 0m, 0m, 0d, 0m, 0, 0d, 0m, 0m, 0, 1);
        return new(StrategyBuilderEvidenceStore.NewId(DateTimeOffset.UnixEpoch), "example",
            StrategyDefinitionStore.ComputeRevision(definition), StrategyDefinitionStore.ComputeEconomicFingerprint(definition),
            StrategyBuilderEvidenceKind.Backtest, DateTimeOffset.UnixEpoch, "researcher",
            new(null, new(2026, 1, 5), new(2026, 1, 6)), [], definition,
            Backtest: new(summary, null, null, null, [], "fixture")
            {
                SecurityTermInputs = [new(Bond, version, "A", "SYN", "preferredTerms.dividendRate", "dividend_rate", "0.0500", 0.05)]
            });
    }

    private async Task<WebApplication> HostAsync(UserPermission permissions, string tenant = "tenant", string company = "company")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var securities = Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
        securities.GetByIdAsync(Bond, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(Bond, "Bond", SecurityStatusDto.Active,
            "Alpine 5% 2031", "USD", JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), [], [], 5,
            DateTimeOffset.UnixEpoch, null));
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(OwnBook, Arg.Any<CancellationToken>()).Returns(Book(OwnBook, "own-fund"));
        books.GetBookAsync(ForeignBook, Arg.Any<CancellationToken>()).Returns(Book(ForeignBook, "foreign-fund"));
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync("own-fund", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("own-fund", "tenant", "company"));
        owners.ResolveAsync("foreign-fund", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("foreign-fund", "tenant", "another-company"));
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterWorkbenchCommandService>());
        builder.Services.AddSingleton(securities).AddSingleton(books).AddSingleton(owners).AddSingleton(_events).AddSingleton(_receipts)
            .AddSingleton(_runs).AddSingleton(_research);
        var auth = Substitute.For<IScopedAuthorizationService>();
        auth.AuthorizeAsync("accountant", UserPermission.ViewLedgerReports, AccessScopeKindDto.Fund, Arg.Any<Guid?>(),
            Arg.Any<UserPermission>(), Arg.Any<CancellationToken>()).Returns(new ScopedAuthorizationDecisionDto(
                _allowLedgerScope, "accountant", UserPermission.ViewLedgerReports, AccessScopeKindDto.Fund,
                null, _allowLedgerScope ? "Allowed" : "Denied"));
        builder.Services.AddSingleton(auth);
        if (_ledger is not null)
            builder.Services.AddSingleton(_ledger);
        if (_reports is not null)
            builder.Services.AddSingleton(_reports);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "accountant";
            if (_principalMarker is not null)
                context.Items[_principalMarker] = true;
            await next();
        });
        app.MapSecurityMasterWorkbenchEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private static LedgerBookDto Book(Guid id, string fund) => new(id, fund, Guid.NewGuid(), FundStructureNodeKindDto.Fund, fund, "USD",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private sealed class SeededReports(IReadOnlyList<ReportPackWorkflowRecordDto> records) : IReportPackWorkflowRecordStore
    {
        public IReadOnlyList<ReportPackWorkflowRecordDto> Load() => records;
        public void Save(IReadOnlyList<ReportPackWorkflowRecordDto> updated) { }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
