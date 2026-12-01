using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Security Master review Priority 5 (B1), smallest increment: a read-only report of the dates where a
/// StructuredCredit record's declared factor schedule disagrees with paydown corporate actions (or the
/// dated current factor, or a recorded observation), sizing the problem before an observation store
/// becomes the factor's authority.
/// </summary>
public sealed class SecurityFactorDriftTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Fact]
    public void ScheduleDisagreeingWithAPaydown_IsDrift_AndAgreeingDatesAreNot()
    {
        var securityId = Guid.NewGuid();
        var terms = StructuredCashFlowTerms.Empty with
        {
            FactorSchedule =
            [
                new StructuredFactorScheduleEntry(new DateOnly(2026, 1, 25), 0.95m),
                new StructuredFactorScheduleEntry(new DateOnly(2026, 2, 25), 0.90m),
            ]
        };
        var agreeing = Paydown(securityId, new DateOnly(2026, 1, 25), 0.95m);
        var disagreeing = Paydown(securityId, new DateOnly(2026, 2, 25), 0.89m);
        var history = SecurityFactorHistoryProjector.Build(securityId, terms, null, [agreeing, disagreeing], AsOf);

        var row = SecurityFactorDriftAnalyzer.Analyze(history, "Pool 2026-A");

        row.Should().NotBeNull();
        row!.DisplayName.Should().Be("Pool 2026-A");
        var date = row.Dates.Should().ContainSingle().Subject;
        date.AsOfDate.Should().Be(new DateOnly(2026, 2, 25));
        date.ScheduleFactor.Should().Be(0.90m);
        date.PaydownFactor.Should().Be(0.89m);
        date.PaydownCorpActId.Should().Be(disagreeing.CorpActId);
        date.MaxDifference.Should().Be(0.01m);
    }

    [Fact]
    public void ARestatedObservation_AgainstTheSchedule_IsDrift()
    {
        var securityId = Guid.NewGuid();
        var october = new DateOnly(2026, 10, 25);
        var terms = StructuredCashFlowTerms.Empty with { FactorSchedule = [new StructuredFactorScheduleEntry(october, 0.874m)] };
        var history = SecurityFactorHistoryProjector.Build(securityId, terms, null, [], AsOf, [(october, 0.861m)]);

        var date = SecurityFactorDriftAnalyzer.Analyze(history, "Pool")!.Dates.Should().ContainSingle().Subject;

        date.ObservedFactor.Should().Be(0.861m);
        date.PaydownFactor.Should().BeNull();
        date.MaxDifference.Should().Be(0.013m);
    }

    [Fact]
    public void ADisagreementThatDoesNotInvolveTheSchedule_IsNotDrift()
    {
        var securityId = Guid.NewGuid();
        var day = new DateOnly(2026, 3, 25);
        var history = SecurityFactorHistoryProjector.Build(
            securityId, StructuredCashFlowTerms.Empty, null, [Paydown(securityId, day, 0.84m)], AsOf, [(day, 0.83m)]);

        history.Conflicts.Should().ContainSingle("the paydown and the observation disagree");
        SecurityFactorDriftAnalyzer.Analyze(history, "Pool").Should().BeNull();
    }

    [Fact]
    public async Task Endpoint_ReportsOnlyStructuredCreditRecordsWithDrift()
    {
        var drifting = StructuredCredit("[{\"asOfDate\":\"2026-02-25\",\"factor\":0.90}]");
        var clean = StructuredCredit("[{\"asOfDate\":\"2026-02-25\",\"factor\":0.90}]");
        var bond = SecurityAssetTermsSchemaRoundTripTests.LegacyProjection("FxSpot",
            JsonSerializer.SerializeToElement(new { termsFormat = SecurityTermsFormats.Flat, baseCurrency = "EUR", quoteCurrency = "USD" }));
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns([drifting, clean, bond]);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        query.GetCorporateActionsAsync(drifting.SecurityId, Arg.Any<CancellationToken>())
            .Returns([Paydown(drifting.SecurityId, new DateOnly(2026, 2, 25), 0.89m)]);
        await using var app = await CreateAppAsync(store, query);

        var response = await app.GetTestClient().GetAsync("/api/security-master/factor-drift");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var report = JsonSerializer.Deserialize<SecurityFactorDriftReport>(await response.Content.ReadAsStringAsync(), Json)!;
        report.AssetClass.Should().Be("StructuredCredit");
        report.SecuritiesScanned.Should().Be(2, "only the two StructuredCredit records are scanned");
        report.SecuritiesWithDrift.Should().Be(1);
        report.DatesWithDrift.Should().Be(1);
        report.Truncated.Should().BeFalse();
        report.Rows.Should().ContainSingle().Which.SecurityId.Should().Be(drifting.SecurityId);
    }

    [Fact]
    public async Task Endpoint_CapsTheScan_AndSaysSo()
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns([StructuredCredit("[]"), StructuredCredit("[]")]);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        await using var app = await CreateAppAsync(store, query);

        var report = JsonSerializer.Deserialize<SecurityFactorDriftReport>(
            await app.GetTestClient().GetStringAsync("/api/security-master/factor-drift?take=1"), Json)!;

        report.SecuritiesScanned.Should().Be(1);
        report.Truncated.Should().BeTrue();
    }

    private static SecurityProjectionRecord StructuredCredit(string factorScheduleEntries)
        => SecurityAssetTermsSchemaRoundTripTests.LegacyProjection("StructuredCredit", JsonDocument.Parse(
            "{\"termsFormat\":\"flat\",\"factorScheduleEntries\":" + factorScheduleEntries + "}").RootElement.Clone()) with
        {
            SecurityId = Guid.NewGuid()
        };

    private static CorporateActionDto Paydown(Guid securityId, DateOnly payDate, decimal factor)
        => new(Guid.NewGuid(), securityId, CorporateActionEventTypes.PrincipalPaydown, payDate.AddDays(-5), payDate,
            null, null, null, null, null, null, null, null, null,
            Payload: JsonSerializer.SerializeToElement(new { postPaydownFactor = factor }));

    private static async Task<WebApplication> CreateAppAsync(ISecurityMasterStore store, ISecurityMasterQueryService query)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(query);
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewSecurityMaster;
            await next();
        });
        app.MapSecurityMasterEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
