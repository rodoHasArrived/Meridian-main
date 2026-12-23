using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Accounts = Meridian.Application.Subscriptions.HoldingsMigration.AccountActivityJournalAccounts;

namespace Meridian.Tests.Application.Subscriptions;

/// <summary>
/// Retained activity to journal drafts, through the real register, workbench and import service with
/// in-memory draft stores. Expected amounts are computed by hand from the rows below.
/// </summary>
public sealed class AccountActivityJournalTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private const string Actor = "operator-a";
    private const string Fund = "activity-fund";
    private const string Account = "ACCT-001";
    private const string Header = "schema_version,activity_type,account_id,trade_date,settlement_date,instrument_id_type,instrument_id,quantity,price,gross_amount,fees,net_cash_amount,currency,source_transaction_id,source_revision";
    private const string Deposit = "1,deposit,ACCT-001,2026-12-01,2026-12-01,,,,,,,10000.00,USD,T-1,1";
    private const string Buy = "1,buy,ACCT-001,2026-12-02,2026-12-04,TICKER,EXAMPLE,100,10,1000.00,5.00,-1005.00,USD,T-2,1";
    private const string Sell = "1,sell,ACCT-001,2026-12-07,2026-12-09,TICKER,EXAMPLE,40,12,480.00,2.00,478.00,USD,T-3,1";
    private const string Dividend = "1,dividend,ACCT-001,2026-12-10,2026-12-10,TICKER,EXAMPLE,,,50.00,7.50,42.50,USD,T-4,1";
    private const string TransferIn = "1,transfer_in,ACCT-001,2026-12-11,2026-12-11,TICKER,EXAMPLE,10,,,,,USD,T-5,1";
    private const string BuyUnknownFees = "1,buy,ACCT-001,2026-12-14,,TICKER,EXAMPLE,10,10,100.00,,-101.00,USD,T-6,1";
    private static readonly Guid Book = Guid.Parse("5b1d9a40-7c1e-4f55-9d1e-3a9b00000002");
    private static readonly Guid Security = Guid.Parse("5b1d9a40-7c1e-4f55-9d1e-3a9b00000003");
    private static readonly Guid Action = Guid.Parse("5b1d9a40-7c1e-4f55-9d1e-3a9b00000004");

    private static readonly IReadOnlyDictionary<string, string> Paths = new Dictionary<string, string>
    {
        [Accounts.Cash] = "Assets:Cash",
        [Accounts.Securities] = "Assets:Securities",
        [Accounts.SaleProceedsClearing] = "Assets:Clearing",
        [Accounts.TradingCosts] = "Expenses:Commissions",
        [Accounts.DividendIncome] = "Revenue:Dividends",
        [Accounts.IncomeCharges] = "Expenses:Charges",
        [Accounts.Contributions] = "Equity:Capital"
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-activity-journal-" + Guid.NewGuid().ToString("N"));
    private readonly AccountActivityExchangeService _activity;
    private readonly InMemoryManualJournalEntryDraftStore _drafts = new();
    private readonly ISecurityResolver _securities = Substitute.For<ISecurityResolver>();
    private readonly ISecurityCorporateActionsQueryService _actions = Substitute.For<ISecurityCorporateActionsQueryService>();
    private readonly ICorporateActionOperationsStore _cases = Substitute.For<ICorporateActionOperationsStore>();

    public AccountActivityJournalTests()
    {
        Directory.CreateDirectory(_root);
        _activity = AccountActivityExchangeTests.CreateService(_root);
        _securities.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<ResolveSecurityRequest>().IdentifierValue == "EXAMPLE" ? SecurityCanonicalResolution.Resolve(Security) : SecurityCanonicalResolution.NotFound);
        Actions();
        Cases();
    }

    private void Actions(params CorporateActionDto[] actions)
        => _actions.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(actions);

    private void Cases(params CorporateActionProcessingCaseDto[] cases)
        => _cases.ListCasesAsync(Tenant, Company, Security, null, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(cases);

    private static CorporateActionDto RecordedAction(string type, DateOnly exDate, decimal? ratio = null)
        => new(Action, Security, type, exDate, null, ratio is null ? 0.5m : null, "USD", ratio, null, null, null, null, null, null);

    private static CorporateActionProcessingCaseDto Case(string state, Guid book)
        => new(Guid.NewGuid(), Guid.NewGuid(), Action, Security, new(Tenant, Company, LedgerBookId: book.ToString("D")), state, 1, null, null, null,
            Actor, DateTimeOffset.UnixEpoch, Actor, DateTimeOffset.UnixEpoch);

    private async Task<AccountActivityJournalService> ServiceAsync(IManualJournalEntryDraftStore? drafts = null)
    {
        drafts ??= _drafts;
        return new(_activity, new JournalFileImportService(await WorkbenchAsync(drafts), drafts), drafts, _securities, _actions, _cases);
    }

    private static async Task<ManualJournalEntryWorkbenchService> WorkbenchAsync(IManualJournalEntryDraftStore drafts)
    {
        var audit = new InMemoryAccountingActionAuditStore();
        var configuration = new AccountingConfigurationService(new InMemoryAccountingConfigurationStore(), audit);
        foreach (var path in Paths.Values)
            await configuration.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest(Fund, new ChartOfAccountsNodeDto(
                path.Replace(':', '-').ToLowerInvariant(), path, path,
                path.StartsWith("Assets", StringComparison.Ordinal) ? "Asset" : path.StartsWith("Exp", StringComparison.Ordinal) ? "Expense"
                    : path.StartsWith("Rev", StringComparison.Ordinal) ? "Revenue" : "Equity"), "maker", TenantId: Tenant, CompanyId: Company));
        return new(drafts, configuration, audit);
    }

    private async Task RetainAsync(string[] rows, params string[] cancel)
    {
        var stage = await _activity.StageAsync(Tenant, Company, Actor, AccountActivitySchema.CanonicalProfileId, "a.csv",
            new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', rows.Prepend(Header)))));
        stage.Diagnostics.Where(d => d.Severity == HoldingsDiagnosticSeverity.Blocking).Should().BeEmpty();
        await _activity.RetainAsync(stage, new(stage.StageHash) { CancelTransactionIds = cancel, CancellationReason = cancel.Length > 0 ? "Broker reversal" : null }, Actor);
    }

    private static AccountActivityJournalRequest Request(ActivityCashDateBasis? dates = ActivityCashDateBasis.TradeDate, DateOnly? to = null)
        => new("meridian", Account, Fund, Book, "entity-main", AccountingBasisKindDto.Primary, dates, Paths, To: to);

    private Task<IReadOnlyList<ManualJournalEntryDraftDto>> DraftsAsync() => _drafts.ListAsync(Fund, Book, default, Tenant, Company);

    [Fact]
    public async Task Activity_BecomesBalancedDrafts_AndEveryRowAndAllCashIsAccountedFor()
    {
        await RetainAsync([Deposit, Buy, Sell, Dividend, TransferIn, BuyUnknownFees]);
        var service = await ServiceAsync();

        var preview = await service.PreviewAsync(Tenant, Company, Actor, Request());

        (await DraftsAsync()).Should().BeEmpty("a preview never changes Meridian state");
        preview.Rows.Where(row => row.State == ActivityJournalState.Invalid).SelectMany(row => row.Findings).Should().BeEmpty();
        (preview.Control.Observations, preview.Control.New, preview.Control.Held, preview.Control.Unaccounted).Should().Be((6, 4, 2, 0));
        // 10000 - 1005 + 478 + 42.50 = 9515.50 drafted; the buy with an unexplained 1.00 is held at -101.
        var usd = preview.Control.Currencies.Should().ContainSingle().Subject;
        (usd.Effective, usd.New, usd.Held, usd.Unaccounted).Should().Be((9414.50m, 9515.50m, -101.00m, 0m));
        preview.Rows.Where(row => row.State == ActivityJournalState.Held).Select(row => (row.SourceTransactionId, row.Findings.Single().Code))
            .Should().BeEquivalentTo(new[] { ("T-5", "CostBasisNotStated"), ("T-6", "ChargesNotStated") });
        preview.ExclusionsCsv.Should().Contain("T-5").And.Contain("T-6").And.NotContain("T-2");

        await FluentActions.Awaiting(() => service.AcceptAsync(Tenant, Company, Actor, new(Request(), preview.Fingerprint)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*2 transactions*");
        (await DraftsAsync()).Should().BeEmpty("exclusions need explicit consent");

        var receipt = await service.AcceptAsync(Tenant, Company, Actor, new(Request(), preview.Fingerprint, AcceptExclusions: true));

        receipt.Drafts.CreatedDrafts.Should().HaveCount(4);
        var drafts = await DraftsAsync();
        drafts.Should().OnlyContain(draft => draft.Status == ManualJournalEntryStatusDto.Draft && draft.PostedAtUtc == null, "nothing is approved or posted");
        IEnumerable<(string, AccountingTemplateLineSideDto, decimal)> Lines(string id) => drafts.Single(draft => draft.TreasuryContext!.IdempotencyKey!.EndsWith(":" + id, StringComparison.Ordinal))
            .Lines.Select(line => (line.AccountPath, line.Side, line.Amount));
        const AccountingTemplateLineSideDto debit = AccountingTemplateLineSideDto.Debit, credit = AccountingTemplateLineSideDto.Credit;
        Lines("T-1").Should().BeEquivalentTo(new[] { ("Assets:Cash", debit, 10000m), ("Equity:Capital", credit, 10000m) });
        Lines("T-2").Should().BeEquivalentTo(new[] { ("Assets:Securities", debit, 1000m), ("Expenses:Commissions", debit, 5m), ("Assets:Cash", credit, 1005m) });
        Lines("T-3").Should().BeEquivalentTo(new[] { ("Assets:Cash", debit, 478m), ("Expenses:Commissions", debit, 2m), ("Assets:Clearing", credit, 480m) },
            "a sale states no cost, so its proceeds wait for lot relief");
        Lines("T-4").Should().BeEquivalentTo(new[] { ("Assets:Cash", debit, 42.5m), ("Expenses:Charges", debit, 7.5m), ("Revenue:Dividends", credit, 50m) });
        var buy = drafts.Single(draft => draft.TreasuryContext!.IdempotencyKey!.EndsWith(":T-2", StringComparison.Ordinal));
        buy.AccountingDate.Should().Be(new DateOnly(2026, 12, 2));
        buy.Lines.Single(line => line.AccountPath == "Assets:Securities").SecurityId.Should().Be(Security);
        buy.Lines.Single(line => line.AccountPath == "Assets:Cash").SecurityId.Should().BeNull();
        buy.EvidenceLinks.Should().Contain(link => link.StartsWith("account-activity://", StringComparison.Ordinal) && link.Contains("/T-2?revision=1&content-sha256="));
    }

    [Fact]
    public async Task InterruptedAcceptance_ResumesWithoutDraftingAnythingTwice()
    {
        await RetainAsync([Deposit, Buy, Sell]);
        var interrupted = await ServiceAsync(new FailingDraftStore(_drafts, failAfter: 2));
        var first = await interrupted.PreviewAsync(Tenant, Company, Actor, Request());
        await FluentActions.Awaiting(() => interrupted.AcceptAsync(Tenant, Company, Actor, new(Request(), first.Fingerprint))).Should().ThrowAsync<IOException>();
        var kept = (await DraftsAsync()).Count;
        kept.Should().Be(2, "the third save failed and the first two are whole journals");

        var service = await ServiceAsync();
        var resumed = await service.PreviewAsync(Tenant, Company, Actor, Request());
        (resumed.Control.AlreadyDrafted, resumed.Control.New, resumed.Control.Unaccounted).Should().Be((kept, 3 - kept, 0));
        await service.AcceptAsync(Tenant, Company, Actor, new(Request(), resumed.Fingerprint));

        (await DraftsAsync()).Should().HaveCount(3);
        var again = await service.PreviewAsync(Tenant, Company, Actor, Request());
        (again.Control.AlreadyDrafted, again.Control.New).Should().Be((3, 0));
        again.Control.Currencies.Single().AlreadyDrafted.Should().Be(9473.00m, "10000 - 1005 + 478");
    }

    [Fact]
    public async Task SourceCorrectionOrCancellation_IsReported_AndTheDraftIsLeftAlone()
    {
        await RetainAsync([Deposit, Buy, Sell]);
        var service = await ServiceAsync();
        var first = await service.PreviewAsync(Tenant, Company, Actor, Request());
        await service.AcceptAsync(Tenant, Company, Actor, new(Request(), first.Fingerprint));

        // The buy is corrected to a 6.00 fee; the sale is left out of the file and cancelled by name.
        await RetainAsync([Deposit, Buy.Replace(",5.00,-1005.00,USD,T-2,1", ",6.00,-1006.00,USD,T-2,2")], []);
        await RetainAsync(["1,deposit,ACCT-001,2026-12-01,2026-12-01,,,,,,,10000.00,USD,T-1,1",
            Buy.Replace(",5.00,-1005.00,USD,T-2,1", ",6.00,-1006.00,USD,T-2,2"),
            "1,deposit,ACCT-001,2026-12-20,2026-12-20,,,,,,,1.00,USD,T-9,1"], "T-3");
        await FluentActions.Awaiting(() => service.AcceptAsync(Tenant, Company, Actor, new(Request(), first.Fingerprint)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*Preview again*");

        var preview = await service.PreviewAsync(Tenant, Company, Actor, Request());

        // T-1, T-2 r1, T-2 r2, T-3, T-3 cancellation, T-9.
        (preview.Control.Superseded, preview.Control.Cancelled, preview.Control.AlreadyDrafted, preview.Control.Correction, preview.Control.New, preview.Control.Unaccounted)
            .Should().Be((2, 1, 1, 1, 1, 0));
        preview.Rows.Single(row => row.SourceTransactionId == "T-2").State.Should().Be(ActivityJournalState.Correction);
        preview.DraftsToReview.Should().ContainSingle(draft => draft.SourceTransactionId == "T-3").Which.Reason.Should().Contain("cancelled");
        (await DraftsAsync()).Should().HaveCount(3);
    }

    [Fact]
    public async Task SettlementBasis_HoldsRowsWithoutASettlementDate_AndAWindowIsReportedNotDropped()
    {
        await RetainAsync([Deposit, Buy, BuyUnknownFees]);
        var service = await ServiceAsync();

        var preview = await service.PreviewAsync(Tenant, Company, Actor, Request(ActivityCashDateBasis.SettlementDate, to: new DateOnly(2026, 12, 3)));

        preview.Rows.Single(row => row.SourceTransactionId == "T-6").Findings.Single().Code.Should().Be("SettlementDateNotStated");
        (preview.Control.New, preview.Control.OutsideWindow, preview.Control.Held, preview.Control.Unaccounted).Should().Be((1, 1, 1, 0));
        preview.Control.Currencies.Single().OutsideWindow.Should().Be(-1005m, "the buy settles on 4 December");
        await FluentActions.Awaiting(() => service.PreviewAsync(Tenant, Company, Actor, Request(null))).Should().ThrowAsync<ArgumentException>().WithMessage("*date basis*");
    }

    [Theory]
    [InlineData(CorporateActionCaseStates.Cancelled, true, ActivityJournalState.New)]
    [InlineData(CorporateActionCaseStates.Approved, false, ActivityJournalState.New)]
    [InlineData(CorporateActionCaseStates.Approved, true, ActivityJournalState.Held)]
    public async Task Dividend_IsHeldOnlyWhenALiveCaseOfTheSameBookAlreadyAccountsForIt(string state, bool sameBook, ActivityJournalState expected)
    {
        await RetainAsync([Dividend]);
        Actions(RecordedAction(CorporateActionEventTypes.Dividend, new DateOnly(2026, 12, 8)));
        Cases(Case(state, sameBook ? Book : Guid.NewGuid()));
        var service = await ServiceAsync();

        var row = (await service.PreviewAsync(Tenant, Company, Actor, Request())).Rows.Single();

        row.State.Should().Be(expected);
        row.CorporateActionId.Should().Be(Action, "the matching Security Master action is linked either way");
        if (expected == ActivityJournalState.Held)
            row.Findings.Single().Code.Should().Be("CorporateActionCaseOwnsPosting");
    }

    [Theory]
    [InlineData(4, 1, "CorporateActionCaseRequired")]
    [InlineData(3, 1, "CorporateActionTermsDiffer")]
    [InlineData(4, 60, "CorporateActionNotRecorded")]
    public async Task Split_IsNeverJournaled_AndIsComparedWithTheSecurityMaster(int recordedRatio, int daysBefore, string code)
    {
        const string split = "1,corporate_action,ACCT-001,2026-12-15,2026-12-15,TICKER,EXAMPLE,300,,,,0,USD,T-7,1,1,4";
        var stage = await _activity.StageAsync(Tenant, Company, Actor, AccountActivitySchema.CanonicalProfileId, "a.csv",
            new MemoryStream(Encoding.UTF8.GetBytes(Header + ",split_from,split_to\n" + split)));
        await _activity.RetainAsync(stage, new(stage.StageHash), Actor);
        Actions(RecordedAction(CorporateActionEventTypes.StockSplit, new DateOnly(2026, 12, 15).AddDays(-daysBefore), recordedRatio));
        var service = await ServiceAsync();

        var row = (await service.PreviewAsync(Tenant, Company, Actor, Request())).Rows.Single();

        row.State.Should().Be(ActivityJournalState.Held);
        row.Findings.Single().Code.Should().Be(code);
    }

    [Fact]
    public async Task UnresolvedInstrument_IsHeld_AndAMissingAccountInvalidatesOnlyItsOwnJournals()
    {
        await RetainAsync([Deposit, Buy.Replace("EXAMPLE", "UNKNOWN"), Dividend]);
        var service = await ServiceAsync();
        var request = Request() with { AccountPaths = Paths.Where(pair => pair.Key != Accounts.DividendIncome).ToDictionary() };

        var preview = await service.PreviewAsync(Tenant, Company, Actor, request);

        preview.Rows.Single(row => row.SourceTransactionId == "T-2").Findings.Single().Code.Should().Be("InstrumentNotResolved");
        preview.Rows.Single(row => row.SourceTransactionId == "T-4").State.Should().Be(ActivityJournalState.Invalid);
        preview.UnmappedAccounts.Should().Equal(Accounts.DividendIncome);
        (preview.Control.New, preview.Control.Held, preview.Control.Invalid, preview.Control.IsBalanced).Should().Be((1, 1, 1, true));
    }

    [Fact]
    public async Task Endpoints_NeedActivityAndLedgerAuthorityOverTheCallersOwnFund_AndReturnTheirResults()
    {
        await RetainAsync([Deposit, Buy]);
        var permissions = UserPermission.ManageFundStructure | UserPermission.ManageLedgerReports;
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(Fund, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(Fund, Tenant, Company));
        tenancy.ResolveAsync("other-fund", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("other-fund", "tenant-b", "company-b"));
        tenancy.IsAccessibleAsync(Fund, Tenant, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_activity);
        builder.Services.AddSingleton<IManualJournalEntryDraftStore>(_drafts);
        builder.Services.AddSingleton<IManualJournalEntryWorkbenchService>(await WorkbenchAsync(_drafts));
        builder.Services.AddSingleton(_securities);
        builder.Services.AddSingleton(tenancy);
        builder.Services.AddSingleton<IFundProfileTenantGuard, RegistryFundProfileTenantGuard>();
        builder.Services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = Actor;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            return next();
        });
        app.UseRouting();
        app.UseRateLimiter();
        app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } });
        await app.StartAsync();
        var client = app.GetTestClient();
        static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");
        static string Json(AccountActivityJournalRequest request) => JsonSerializer.Serialize(request, AccountActivityJsonContext.Default.AccountActivityJournalRequest);

        var previewed = await client.PostAsync(UiApiRoutes.PortfolioActivityExchangeJournalsPreview, Body(Json(Request())));
        var body = await previewed.Content.ReadAsStringAsync();
        previewed.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var preview = JsonDocument.Parse(body);
        preview.RootElement.GetProperty("control").GetProperty("new").GetInt32().Should().Be(2);
        preview.RootElement.GetProperty("control").GetProperty("isBalanced").GetBoolean().Should().BeTrue();
        preview.RootElement.GetProperty("rows")[0].GetProperty("state").GetString().Should().Be("New");

        var accept = $$"""{"preview":{{Json(Request())}},"expectedFingerprint":"{{preview.RootElement.GetProperty("fingerprint").GetString()}}"}""";
        foreach (var insufficient in new[] { UserPermission.ManageFundStructure, UserPermission.ManageLedgerReports })
        {
            permissions = insufficient;
            (await client.PostAsync(UiApiRoutes.PortfolioActivityExchangeJournalsPreview, Body(Json(Request())))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.PostAsync(UiApiRoutes.PortfolioActivityExchangeJournalsAccept, Body(accept))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        permissions = UserPermission.ManageFundStructure | UserPermission.ManageLedgerReports;
        (await client.PostAsync(UiApiRoutes.PortfolioActivityExchangeJournalsPreview, Body(Json(Request() with { FundProfileId = "other-fund" }))))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await DraftsAsync()).Should().BeEmpty();

        (await client.PostAsync(UiApiRoutes.PortfolioActivityExchangeJournalsAccept, Body(accept.Replace("\"expectedFingerprint\":\"", "\"expectedFingerprint\":\"0"))))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        var accepted = await client.PostAsync(UiApiRoutes.PortfolioActivityExchangeJournalsAccept, Body(accept));
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        (await DraftsAsync()).Should().HaveCount(2);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    /// <summary>Stops accepting writes after a number of drafts, as a full disk or lost connection would.</summary>
    private sealed class FailingDraftStore(IManualJournalEntryDraftStore inner, int failAfter) : IManualJournalEntryDraftStore
    {
        private int _saved;

        public Task<IReadOnlyList<string>> ListFundProfileIdsAsync(CancellationToken ct = default) => inner.ListFundProfileIdsAsync(ct);
        public Task<IReadOnlyList<ManualJournalEntryDraftDto>> ListAsync(string fundProfileId, Guid? ledgerBookId = null, CancellationToken ct = default, string? tenantId = null, string? companyId = null)
            => inner.ListAsync(fundProfileId, ledgerBookId, ct, tenantId, companyId);
        public Task<ManualJournalEntryDraftDto?> GetAsync(string fundProfileId, Guid journalEntryId, CancellationToken ct = default, string? tenantId = null, string? companyId = null)
            => inner.GetAsync(fundProfileId, journalEntryId, ct, tenantId, companyId);
        public Task SaveAsync(ManualJournalEntryDraftDto draft, CancellationToken ct = default)
            => _saved++ >= failAfter ? throw new IOException("The draft store is unavailable.") : inner.SaveAsync(draft, ct);
        public Task SaveBatchAsync(IReadOnlyList<ManualJournalEntryDraftDto> drafts, CancellationToken ct = default)
            => _saved++ >= failAfter ? throw new IOException("The draft store is unavailable.") : inner.SaveBatchAsync(drafts, ct);
    }
}
