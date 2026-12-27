using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Testing;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Page readiness tells an operator why a workstation page is limited on this host. A page must
/// name only the capabilities it depends on, an unassessed page must never read as ready, and the
/// text must describe what the host really does without a database.
/// </summary>
public sealed class SetupPageReadinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("/accounting", "investment-accounting")]
    [InlineData("/accounting/close", "investment-accounting")]
    [InlineData("/ACCOUNTING/Close", "investment-accounting")]
    [InlineData("/accounting/security-master/detail", "security-master")]
    [InlineData("/reporting/run", "governed-reporting")]
    [InlineData("/portfolio", "portfolio-records")]
    [InlineData("/trading", "paper-execution")]
    [InlineData("/portfolio/loan-book", "loan-servicing")]
    [InlineData("/portfolio/obligations", "loan-servicing")]
    [InlineData("/accounting/approvals/inbox", "investment-accounting")]
    public void Resolve_UsesTheMostSpecificDeclaration(string page, string capabilityId) =>
        SetupPageCapabilities.Resolve(page).Should().Equal(capabilityId);

    [Theory]
    [InlineData("/accounting/approvals", "payment-approvals")]
    [InlineData("/accounting/factor-paydown", "asset-operations")]
    public void Resolve_PageReadingTwoStores_NamesBoth(string page, string second) =>
        SetupPageCapabilities.Resolve(page).Should().Equal("investment-accounting", second);

    [Theory]
    [InlineData("/portfolio/nav")]
    [InlineData("/accounting/margin-control")]
    [InlineData("/accountingx")]
    [InlineData("/settings")]
    [InlineData("/")]
    public void Resolve_PageWithAnotherStoreOrNoDeclaration_ClaimsNothing(string page) =>
        SetupPageCapabilities.Resolve(page).Should().BeEmpty();

    [Theory]
    [InlineData("/accounting/close/?book=1#top", "/accounting/close")]
    [InlineData(" /trading/ ", "/trading")]
    [InlineData("/", "/")]
    [InlineData("accounting", null)]
    [InlineData("//example.test/accounting", null)]
    [InlineData("?page=1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizePage_KeepsOnlyAPagePath(string? page, string? expected) =>
        SetupPageCapabilities.NormalizePage(page).Should().Be(expected);

    [Fact]
    public void EveryDeclaration_NamesAKnownCapability_AndARouteTheBrowserServes()
    {
        var workspaceSource = File.ReadAllText(Path.Combine(FindRepositoryRoot(),
            "src", "Meridian.Ui", "dashboard", "src", "lib", "workspace.ts"));
        var browserRoutes = Regex.Matches(workspaceSource, "\"(/[a-z0-9/-]+)\"")
            .Select(static match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        SetupPageCapabilities.DeclaredRoutes.Should().OnlyHaveUniqueItems();
        SetupPageCapabilities.DeclaredRoutes.Should().OnlyContain(
            route => browserRoutes.Contains(route) || browserRoutes.Any(known => known.StartsWith(route + "/", StringComparison.Ordinal)),
            "a declaration for a renamed page would silently stop explaining it");
        SetupPageCapabilities.DeclaredRoutes.SelectMany(SetupPageCapabilities.Resolve)
            .Should().OnlyContain(id => SetupAssistantPlanner.IsKnownCapability(id));
    }

    [Fact]
    public void AccountingPageWithoutDatabases_ListsOnlyItsOwnStepsInOrder()
    {
        var page = BuildPage("/accounting", Evidence());

        var capability = page.Capabilities.Should().ContainSingle().Subject;
        capability.Status.Should().Be(SetupCapabilityStatus.NotConfigured);
        capability.Headline.Should().Be("Investment accounting: not configured on this host");
        capability.NeedsAttention.Should().BeTrue();
        // The data directory also fails in this evidence, but accounting does not depend on it.
        capability.Steps.Select(step => (step.Order, step.PrerequisiteId)).Should().Equal(
            (1, "persistence-ledger"), (2, "persistence-fund-structure"));
    }

    [Fact]
    public void VerifiedOrUnverifiablePage_DoesNotAskForAttention()
    {
        var ready = BuildPage("/accounting", Evidence(["ledger", "fund-structure"], new SetupSchemaEvidence(true, true, true)));
        ready.Capabilities.Single().Status.Should().Be(SetupCapabilityStatus.Ready);
        ready.Capabilities.Single().NeedsAttention.Should().BeFalse();

        var unverified = BuildPage("/accounting", Evidence(["ledger", "fund-structure"], schemas: null));
        unverified.Capabilities.Single().Status.Should().Be(SetupCapabilityStatus.Unverified);
        unverified.Capabilities.Single().NeedsAttention.Should().BeFalse("a check that did not run is not evidence of a problem");
        unverified.Capabilities.Single().Headline.Should().Be("Investment accounting: not verified");
    }

    [Theory]
    [InlineData("persistence-ledger", "journal posting are unavailable")]
    [InlineData("persistence-security-master", "cannot be created or amended")]
    [InlineData("persistence-fund-accounts", "governance/fund-accounts.json")]
    [InlineData("persistence-fund-structure", "governance/fund-structure.json")]
    public void MissingDatabase_DescribesWhatTheHostDoesForThatStore(string prerequisiteId, string consequence)
    {
        var detail = SetupAssistantPlanner.Build(Evidence(), SetupAssistantProgress.Empty, Now)
            .Prerequisites.Single(item => item.Id == prerequisiteId).Detail;

        detail.Should().Contain(consequence);
        detail.Should().NotContain("in memory", "none of these stores is a plain in-memory store in a composed host");
    }

    [Theory]
    [InlineData("direct-lending", "loan-servicing")]
    [InlineData("banking", "payment-approvals")]
    [InlineData("money-market", "money-market-funds")]
    [InlineData("asset-operations", "asset-operations")]
    public void MemoryBackedStore_WarnsOfDataLoss_AndIsReadyOnlyOnItsOwnSchemaEvidence(string domain, string capabilityId)
    {
        SetupAssistantPlanDto Plan(string[] domains, SetupSchemaEvidence schemas) => SetupAssistantPlanner.Build(
            Evidence(domains, schemas), SetupAssistantProgress.Empty with { AdditionalCapabilityIds = [capabilityId] }, Now);
        SetupCapabilityStatus Status(SetupAssistantPlanDto plan) => plan.Capabilities.Single(item => item.Id == capabilityId).Status;

        var missing = Plan([], new SetupSchemaEvidence(true, true, true));
        Status(missing).Should().Be(SetupCapabilityStatus.NotConfigured);
        var step = missing.Plan.Should().ContainSingle(item => item.UnblocksCapabilityIds.Contains(capabilityId)).Subject;
        step.PrerequisiteId.Should().Be($"persistence-{domain}");
        step.Detail.Should().Contain("lost when the host restarts");

        // Every other schema is attested, so only this domain's own evidence can make it ready.
        var all = new SetupSchemaEvidence(true, true, true, true, true, true, true);
        var others = domain switch
        {
            "direct-lending" => all with { DirectLendingReady = false },
            "banking" => all with { BankingReady = false },
            "money-market" => all with { MoneyMarketReady = false },
            _ => all with { AssetOperationsReady = false }
        };
        Status(Plan([domain], others)).Should().Be(SetupCapabilityStatus.ConfigurationInvalid);
        Status(Plan([domain], all)).Should().Be(SetupCapabilityStatus.Ready);
    }

    [Fact]
    public void ComposedHostWithoutDatabases_HoldsTheseStoresInMemory_AsTheReadinessTextSays()
    {
        var registration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Meridian.Application",
            "Composition", "Features", "StorageFeatureRegistration.cs"));

        registration.Should().Contain("TryAddSingleton<IDirectLendingService, InMemoryDirectLendingService>");
        registration.Should().Contain("TryAddSingleton<InMemoryBankingService>");
        registration.Should().Contain("TryAddSingleton<InMemoryMoneyMarketFundService>");
        registration.Should().Contain("InstrumentServiceRegistration.AddAssetOperations");
        File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Meridian.Application",
            "Composition", "Features", "InstrumentServiceRegistration.cs"))
            .Should().Contain("TryAddSingleton<InMemoryAssetOperationsProjectionStore>");
    }

    [Fact]
    public async Task Endpoint_AnswersForThePage_RejectsNonPages_AndWritesNoProgress()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Endpoint_AnswersForThePage_RejectsNonPages_AndWritesNoProgress));
        var store = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath, DataSource: DataSourceKind.Synthetic));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(sp => new SetupAssistantService(store, sp));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!context.Request.Headers.ContainsKey("X-Anonymous"))
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewDiagnostics;
            }

            await next();
        });
        app.MapSetupAssistantEndpoints();
        await app.StartAsync();
        var client = app.GetTestClient();
        const string route = "/api/workstation/setup-assistant/page-readiness";

        var trading = await client.GetFromJsonAsync<JsonElement>($"{route}?page={Uri.EscapeDataString("/trading?tab=orders")}");
        trading.GetProperty("page").GetString().Should().Be("/trading");
        trading.GetProperty("capabilities").EnumerateArray().Single().GetProperty("id").GetString().Should().Be("paper-execution");

        var unassessed = await client.GetFromJsonAsync<JsonElement>($"{route}?page=/settings");
        unassessed.GetProperty("capabilities").GetArrayLength().Should().Be(0);

        var missing = await client.GetAsync(route);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadAsStringAsync()).Should().NotContain("Parameter");
        (await client.GetAsync($"{route}?page=trading")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var anonymous = new HttpRequestMessage(HttpMethod.Get, $"{route}?page=/trading");
        anonymous.Headers.Add("X-Anonymous", "1");
        (await client.SendAsync(anonymous)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        Directory.Exists(Path.Combine(artifacts.RootPath, "workspaces")).Should().BeFalse("reading a page never writes personal progress");
    }

    private static SetupPageReadinessDto BuildPage(string page, SetupAssistantEvidence evidence) =>
        SetupAssistantPlanner.BuildPage(page, SetupPageCapabilities.Resolve(page), evidence, Now);

    private static SetupAssistantEvidence Evidence() => Evidence([], new SetupSchemaEvidence(false, false, false));

    private static SetupAssistantEvidence Evidence(string[] domains, SetupSchemaEvidence? schemas) => new(
        new SetupEnvironmentDto("test", "linux", ".NET", "/tmp/appsettings.json", true, "/tmp/data", true, 10_000_000_000, "none", "synthetic", false, []),
        new Dictionary<string, SetupLifecycleCheckEvidence>
        {
            ["data-root"] = new(LifecycleCheckStatus.Failing, "Data root is missing.")
        },
        null,
        domains,
        schemas,
        "synthetic",
        new SetupBrokerageEvidence("paper", false, new(SetupPaperOrderState.Admitted)));

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
