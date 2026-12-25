using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>A trial-balance figure kept with an investigation is read again under the caller's permissions.</summary>
public sealed partial class TrialBalanceAmountProvenanceTests
{
    private const string Investigations = "/api/workstation/operator/investigations";
    private static readonly JsonSerializerOptions FigureJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task KeptFigure_SaysWhatItWasAndWhatItIsNow_AndNeverGuesses()
    {
        using var fixture = new Fixture();
        var root = Directory.CreateTempSubdirectory("investigation-figures-");
        try
        {
            await fixture.AddJournalAsync(125m, retainSources: false);
            var identity = (await fixture.BindAsync()).Single(row => row.AccountName == "Cash").BalanceAmountPassport!.Identity;
            var store = new FileInvestigationStore(root.FullName, NullLogger<FileInvestigationStore>.Instance);
            string id;
            await using (var app = await FigureAppAsync(fixture, store, UserPermission.ViewLedgerReports))
            {
                var client = app.GetTestClient();
                var created = (await (await client.PostAsJsonAsync(Investigations, new InvestigationCreateRequest("Why did cash move?"), FigureJson))
                    .Content.ReadFromJsonAsync<InvestigationDto>(FigureJson))!;
                id = created.InvestigationId;
                var add = await client.PostAsJsonAsync($"{Investigations}/{id}/figures", new InvestigationFigureAddRequest(created.Revision, identity), FigureJson);
                add.StatusCode.Should().Be(HttpStatusCode.OK);
                var kept = (await add.Content.ReadFromJsonAsync<InvestigationDto>(FigureJson))!;
                var figure = kept.Figures.Should().ContainSingle().Which;
                (figure.ExactValue, figure.Currency, figure.Source).Should().Be(("125", "USD", identity));
                var again = await client.PostAsJsonAsync($"{Investigations}/{id}/figures", new InvestigationFigureAddRequest(kept.Revision, identity), FigureJson);
                again.StatusCode.Should().Be(HttpStatusCode.Conflict);

                (await FigureCheckAsync(client, id)).Status.Should().Be("Unchanged");

                await fixture.AddJournalAsync(50.25m, retainSources: false);
                var changed = await FigureCheckAsync(client, id);
                (changed.Status, changed.CapturedValue, changed.CurrentValue).Should().Be(("Changed", "125", "175.25"));
                changed.Detail.Should().StartWith("Was 125 USD, now 175.25 USD.");
                changed.CurrentSource!.SubjectId.Should().NotBe(identity.SubjectId);

                // A population holding two accounting bases has no one balance to compare with.
                fixture.Records[^1] = fixture.Records[^1] with { AccountingBasis = AccountingBasisKindDto.Tax };
                var mixed = await FigureCheckAsync(client, id);
                mixed.Status.Should().Be("NotCheckable");
                mixed.CurrentValue.Should().BeNull();

                fixture.Records.Clear();
                (await FigureCheckAsync(client, id)).Status.Should().Be("Unavailable", "an empty read is not proof that the balance is gone or unchanged");

                fixture.ChangeAuthority("missing-owner");
                (await FigureCheckAsync(client, id)).Status.Should().Be("NoLongerAvailable");
            }

            // The same operator without ledger access learns nothing about the figure now.
            fixture.ResetCalls();
            await using var denied = await FigureAppAsync(fixture, store, UserPermission.ViewTrades);
            var withheld = await FigureCheckAsync(denied.GetTestClient(), id);
            (withheld.Status, withheld.CurrentValue).Should().Be(("NoLongerAvailable", (string?)null));
            fixture.VerifyNoPopulationRead();
            var revision = (await store.GetAsync("tenant|company|controller", id))?.Revision ?? 2;
            (await denied.GetTestClient().PostAsJsonAsync($"{Investigations}/{id}/figures", new InvestigationFigureAddRequest(revision, identity), FigureJson))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("125.00", "USD", "Accrual", "Unchanged")]
    [InlineData("125.01", "USD", "Accrual", "Changed")]
    [InlineData("125", "EUR", "Accrual", "NotCheckable")]
    [InlineData("125", "USD", "Tax", "NotCheckable")]
    [InlineData(null, "USD", "Accrual", "NotCheckable")]
    public void Compare_UsesExactDecimalsWithinOneCurrencyAndScope(string? value, string currency, string basis, string expected)
    {
        var source = new AmountPassportIdentityDto("ledger-amount", "subject", new("tenant", "company", "Accrual", "fund"), "2026-10-31", "1");
        var figure = new InvestigationFigureDto("fig-1", "Cash", source, "125", "USD", DateTimeOffset.UnixEpoch);
        var current = new AmountPassportReferenceDto(source with { Scope = source.Scope with { Basis = basis }, Revision = "2" },
            currency, "currency", "calculated", false, ExactValue: value);

        var result = InvestigationFigures.Compare(figure, new(InvestigationRecordReadOutcome.Found, current));

        result.Status.Should().Be(expected);
        if (expected == "NotCheckable")
            result.CurrentValue.Should().BeNull("an amount that cannot be compared is not offered as the figure's value now");
    }

    [Fact]
    public async Task Store_LoadsInvestigationsSavedBeforeFiguresAndLimitsHowManyAreKept()
    {
        var root = Directory.CreateTempSubdirectory("investigation-figures-");
        try
        {
            var path = Path.Combine(root.FullName, "workstation", "operators");
            Directory.CreateDirectory(path);
            await File.WriteAllTextAsync(Path.Combine(path, "investigations.json"),
                """{"version":1,"investigations":[{"operatorKey":"op","investigationId":"inv-old","question":"Old","notes":"n","revision":3,"createdAt":"2026-12-01T00:00:00+00:00","updatedAt":"2026-12-01T00:00:00+00:00","pages":[]}]}""");
            var store = new FileInvestigationStore(root.FullName, NullLogger<FileInvestigationStore>.Instance);
            var item = (await store.GetAsync("op", "inv-old"))!;
            item.Figures.Should().BeEmpty();

            var source = new AmountPassportIdentityDto("ledger-amount", "subject", new("tenant", "company", "Accrual"), "2026-10-31", "1");
            for (var index = 0; index < FileInvestigationStore.MaxFiguresPerInvestigation; index++)
                item = await store.AddFigureAsync("op", "inv-old", item.Revision, new($"fig-{index}", "Cash", source, "1.10", "USD", default));
            var full = () => store.AddFigureAsync("op", "inv-old", item.Revision, new("fig-x", "Cash", source, "1.10", "USD", default));
            (await full.Should().ThrowAsync<InvestigationException>()).Which.Code.Should().Be("figure_limit_reached");
            (await store.RemoveFigureAsync("op", "inv-old", item.Revision, "fig-0")).Figures.Should().HaveCount(FileInvestigationStore.MaxFiguresPerInvestigation - 1);
            (await new FileInvestigationStore(root.FullName, NullLogger<FileInvestigationStore>.Instance).GetAsync("op", "inv-old"))!
                .Figures![0].ExactValue.Should().Be("1.10");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<InvestigationFigureFreshnessDto> FigureCheckAsync(HttpClient client, string id) =>
        (await client.GetFromJsonAsync<InvestigationFreshnessDto>($"{Investigations}/{id}/freshness", FigureJson))!.Figures!.Single();

    private static async Task<WebApplication> FigureAppAsync(Fixture fixture, IInvestigationStore store, UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(fixture.Service);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = fixture.Scope.CompanyId;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = fixture.Scope.TenantId;
            await next();
        });
        typeof(WorkstationEndpoints).GetMethod("MapInvestigationEndpoints", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [app.MapGroup("/api/workstation"), FigureJson]);
        await app.StartAsync();
        return app;
    }
}
