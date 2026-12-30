using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using static Meridian.Tests.FinancialOperations.Exchange.LedgerWorkbookFixture;

namespace Meridian.Tests.Ui;

/// <summary>
/// The monthly import a workstation runs, over HTTP and across a host restart: describe a ledger's
/// Excel export once, import March, restart, import April with the saved profile, and read both
/// receipts. Amounts are written by hand from the synthetic workbooks.
/// </summary>
public sealed class JournalFileImportEndpointsTests : IDisposable
{
    private const string Fund = "interop-fund";
    private static readonly Guid Book = Guid.Parse("5b1d9a40-7c1e-4f55-9d1e-3a9b00000002");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string ProfileRoute = UiApiRoutes.LedgerJournalFileImportProfile.Replace("{profileId}", "acme-monthly", StringComparison.Ordinal);
    private static readonly string Receipts = $"{UiApiRoutes.LedgerJournalFileImportReceipts}?fundProfileId={Fund}&ledgerBookId={Book:D}";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-journal-endpoints-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryManualJournalEntryDraftStore _drafts = new();

    // 2026-03-31 is serial 46112 and 2026-04-30 is 46142, 30 days later.
    private static string Export(string journal, string serial, string amount) => Convert.ToBase64String(Workbook(
        new[] { "Journal", "Date", "Account", "Net", "Ccy" }.Select(Text).ToArray(),
        [Text(journal), Date(serial), Number("1200"), Number(amount), Text("USD")],
        [Text(journal), Date(serial), Number("1000"), Number("-" + amount), Text("USD")]));

    private static JournalFileImportProfileDto Profile(params JournalFileAccountMappingDto[] accounts) => new(
        "acme-monthly", 0, "acme-gl", "Journal", "Date", "Account", JournalFileAmountConventionDto.SignedAmountDebitPositive,
        ["yyyy-MM-dd"], accounts, AmountColumn: "Net", CurrencyColumn: "Ccy");

    [Fact]
    public async Task ProfileSetUpOnce_ImportsEachPeriodsWorkbook_AcrossARestart()
    {
        var march = Export("JE-3", "46112", "1000.25");
        await using (var app = await StartAsync())
        {
            var client = app.GetTestClient();
            var layout = await SendAsync<LedgerFileLayoutDto>(client.PostAsJsonAsync(UiApiRoutes.LedgerJournalFileImportInspect, new InspectLedgerFileRequestDto(march)));
            layout.Columns.Should().Equal("Journal", "Date", "Account", "Net", "Ccy");
            layout.Suggestions.Select(suggestion => (suggestion.Field, suggestion.Columns.Single())).Should().Equal(
                ("journalIdColumn", "Journal"), ("accountingDateColumn", "Date"), ("accountColumn", "Account"), ("amountColumn", "Net"), ("currencyColumn", "Ccy"));

            var first = await SaveAsync(client, Profile(new JournalFileAccountMappingDto("1000", "Assets:Cash")), 0);
            (await PreviewAsync(client, first.Profile, march)).UnmappedAccounts.Should().Equal("1200");
            var second = await SaveAsync(client, Profile(new("1000", "Assets:Cash"), new("1200", "Assets:Investments")), 1);
            second.Profile.Revision.Should().Be(2);
            using (var stale = await client.PutAsJsonAsync(ProfileRoute, new SaveJournalFileImportProfileRequestDto(Fund, Profile(), 1), Json))
                stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
            await AcceptAsync(client, second.Profile, march);
        }

        await using (var app = await StartAsync())
        {
            var client = app.GetTestClient();
            var saved = (await SendAsync<JournalFileImportProfileListDto>(client.GetAsync($"{UiApiRoutes.LedgerJournalFileImportProfiles}?fundProfileId={Fund}")))
                .Profiles.Should().ContainSingle().Subject;
            saved.SavedBy.Should().Be("operator-a", "the signed-in operator is recorded, not the name in the request");
            (await PreviewAsync(client, saved.Profile, march)).DuplicateCount.Should().Be(1);
            await AcceptAsync(client, saved.Profile, Export("JE-4", "46142", "250"));

            var receipts = await SendAsync<JournalFileImportReceiptListDto>(client.GetAsync(Receipts));
            receipts.Receipts.Select(receipt => (receipt.State, receipt.Actor, receipt.CreatedDrafts.Single().ExternalJournalId)).Should().Equal(
                (JournalFileImportReceiptStateDto.Completed, "operator-a", "JE-4"), (JournalFileImportReceiptStateDto.Completed, "operator-a", "JE-3"));
            var earlier = await SendAsync<JournalFileImportProfileRecordDto>(client.GetAsync($"{ProfileRoute}?fundProfileId={Fund}&revision=1"));
            earlier.Profile.AccountMappings.Should().ContainSingle("the first revision is kept");
        }

        var drafts = await _drafts.ListAsync(Fund, Book, tenantId: "tenant-a", companyId: "company-a");
        drafts.Should().HaveCount(2).And.OnlyContain(draft => draft.Status == ManualJournalEntryStatusDto.Draft && draft.PostedAtUtc == null);
        // 1,000.25 + 250 = 1,250.25 on each side.
        foreach (var side in new[] { AccountingTemplateLineSideDto.Debit, AccountingTemplateLineSideDto.Credit })
            drafts.SelectMany(draft => draft.Lines).Where(line => line.Side == side).Sum(line => line.Amount).Should().Be(1250.25m);
    }

    [Fact]
    public async Task AnotherCompany_SeesNoProfileOrReceipt()
    {
        await using (var app = await StartAsync())
            await SaveAsync(app.GetTestClient(), Profile(), 0);

        await using var other = await StartAsync(company: "company-b");
        var client = other.GetTestClient();
        using var profile = await client.GetAsync($"{ProfileRoute}?fundProfileId={Fund}");
        profile.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SendAsync<JournalFileImportReceiptListDto>(client.GetAsync(Receipts))).Receipts.Should().BeEmpty();
    }

    [Fact]
    public async Task LedgerReader_CanReadProfiles_ButNotSaveOrInspect()
    {
        await using var app = await StartAsync(UserPermission.ViewLedgerReports);
        var client = app.GetTestClient();

        (await client.GetAsync($"{UiApiRoutes.LedgerJournalFileImportProfiles}?fundProfileId={Fund}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsJsonAsync(ProfileRoute, new SaveJournalFileImportProfileRequestDto(Fund, Profile(), 0), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(UiApiRoutes.LedgerJournalFileImportInspect, new InspectLedgerFileRequestDto("QQ=="))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Directory.Exists(_root).Should().BeFalse();
    }

    [Fact]
    public async Task AnotherTenantsFund_IsRefusedForEveryRoute()
    {
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), Fund, Arg.Any<CancellationToken>())
            .Returns(new FundProfileTenantDecision(false, "fund belongs to another tenant"));
        await using var app = await StartAsync(guard: guard);
        var client = app.GetTestClient();

        foreach (var route in new[] { $"{UiApiRoutes.LedgerJournalFileImportProfiles}?fundProfileId={Fund}", $"{ProfileRoute}?fundProfileId={Fund}", Receipts })
            (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden, route);
        (await client.PutAsJsonAsync(ProfileRoute, new SaveJournalFileImportProfileRequestDto(Fund, Profile(), 0), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(UiApiRoutes.LedgerJournalFileImportProfiles)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a fund is always named");
    }

    private static PreviewJournalFileImportRequestDto Request(JournalFileImportProfileDto profile, string content)
        => new(Fund, Book, "entity-main", AccountingBasisKindDto.Primary, profile, "journals.xlsx", content, "someone-else");

    private static Task<JournalFileImportPreviewDto> PreviewAsync(HttpClient client, JournalFileImportProfileDto profile, string content)
        => SendAsync<JournalFileImportPreviewDto>(client.PostAsJsonAsync(UiApiRoutes.LedgerJournalFileImportPreview, Request(profile, content), Json));

    private static async Task AcceptAsync(HttpClient client, JournalFileImportProfileDto profile, string content)
    {
        var preview = await PreviewAsync(client, profile, content);
        preview.ProfileRetained.Should().BeTrue();
        var receipt = await SendAsync<JournalFileImportReceiptDto>(client.PostAsJsonAsync(UiApiRoutes.LedgerJournalFileImportAccept,
            new AcceptJournalFileImportRequestDto(Request(profile, content), preview.PreviewFingerprint), Json));
        (receipt.CreatedDrafts.Count, receipt.Retained).Should().Be((1, true));
    }

    private static Task<JournalFileImportProfileRecordDto> SaveAsync(HttpClient client, JournalFileImportProfileDto profile, int expectedRevision)
        => SendAsync<JournalFileImportProfileRecordDto>(client.PutAsJsonAsync(ProfileRoute, new SaveJournalFileImportProfileRequestDto(Fund, profile, expectedRevision, "someone-else"), Json));

    private static async Task<T> SendAsync<T>(Task<HttpResponseMessage> sending)
    {
        using var response = await sending;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<T>(body, Json)!;
    }

    private async Task<WebApplication> StartAsync(UserPermission permissions = UserPermission.ManageLedgerReports, string company = "company-a", IFundProfileTenantGuard? guard = null)
    {
        var audit = new InMemoryAccountingActionAuditStore();
        var configuration = new AccountingConfigurationService(new InMemoryAccountingConfigurationStore(), audit);
        foreach (var path in new[] { "Assets:Investments", "Assets:Cash" })
            await configuration.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest(Fund,
                new ChartOfAccountsNodeDto(path.Replace(':', '-').ToLowerInvariant(), path, path, "Asset"), "maker", TenantId: "tenant-a", CompanyId: company));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IManualJournalEntryDraftStore>(_drafts);
        builder.Services.AddSingleton<IManualJournalEntryWorkbenchService>(new ManualJournalEntryWorkbenchService(_drafts, configuration, audit));
        // The retained files are the only thing one host passes to the next.
        builder.Services.AddSingleton(new JournalFileImportRegistry(_root));
        if (guard is not null)
            builder.Services.AddSingleton(guard);
        builder.Services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator-a";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-a";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            await next();
        });
        app.UseRateLimiter();
        app.MapLedgerEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
