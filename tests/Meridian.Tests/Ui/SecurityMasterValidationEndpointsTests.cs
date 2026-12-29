using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using ContractsSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.Ui;

public sealed class SecurityMasterValidationEndpointsTests
{
    [Fact]
    public async Task MapSecurityMasterEndpoints_ValidationRoute_ReturnsStructuredIssues()
    {
        var securityId = Guid.NewGuid();
        var validationService = Substitute.For<ISecurityValidationService>();
        validationService.ValidateSecurityAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecurityValidationReportDto(
                SecurityId: securityId,
                Scope: "Security",
                EvaluatedAtUtc: DateTimeOffset.UtcNow,
                HasBlockingIssues: true,
                CriticalIssueCount: 1,
                ErrorIssueCount: 0,
                Issues:
                [
                    new SecurityValidationIssueDto(
                        SecurityValidationSeverityDto.Critical,
                        "SM_DUPLICATE_CANONICAL_IDENTIFIER",
                        "Canonical identifier maps to multiple securities",
                        "ISIN 'US0378331005' is assigned to more than one SecurityId.",
                        ["identifiers.Isin"],
                        "Merge duplicate instruments or expire the losing identifier.",
                        [
                            new SecurityEvidenceLinkDto(
                                "SecurityMasterRecord",
                                Guid.NewGuid().ToString(),
                                "/api/security-master/related",
                                "Related instrument")
                        ])
                ])));

        await using var app = await CreateAppAsync(validationService);
        var client = app.GetTestClient();

        using var response = await client.GetAsync($"/api/security-master/{securityId}/validation");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<SecurityValidationReportDto>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        payload.Should().NotBeNull();
        payload!.SecurityId.Should().Be(securityId);
        payload.HasBlockingIssues.Should().BeTrue();
        payload.Issues.Should().ContainSingle(static issue =>
            issue.Code == "SM_DUPLICATE_CANONICAL_IDENTIFIER"
            && issue.Severity == SecurityValidationSeverityDto.Critical);
    }

    [Fact]
    public async Task MapSecurityMasterEndpoints_ValidationRoute_ReturnsForbidden_WhenUserLacksSecurityMasterReadPermission()
    {
        var securityId = Guid.NewGuid();
        var validationService = Substitute.For<ISecurityValidationService>();

        await using var app = await CreateAppAsync(validationService, UserPermission.ViewTrades);
        var client = app.GetTestClient();

        using var response = await client.GetAsync($"/api/security-master/{securityId}/validation");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await validationService.DidNotReceiveWithAnyArgs().ValidateSecurityAsync(default, default);
    }

    [Fact]
    public async Task MapSecurityMasterEndpoints_ResolveRoute_ForwardsRequestedAsOfTimestamp()
    {
        var securityId = Guid.NewGuid();
        var asOfUtc = new DateTimeOffset(2026, 5, 20, 13, 45, 0, TimeSpan.Zero);
        var validationService = Substitute.For<ISecurityValidationService>();
        var queryService = Substitute.For<ContractsSecurityMasterQueryService>();
        queryService
            .GetByIdentifierAsync(
                SecurityIdentifierKind.Cusip,
                "037833100",
                "Bloomberg",
                Arg.Any<CancellationToken>(),
                asOfUtc)
            .Returns(Task.FromResult<SecurityDetailDto?>(new SecurityDetailDto(
                SecurityId: securityId,
                AssetClass: "Equity",
                Status: SecurityStatusDto.Active,
                DisplayName: "Apple Inc.",
                Currency: "USD",
                CommonTerms: JsonSerializer.SerializeToElement(new { displayName = "Apple Inc.", currency = "USD" }),
                AssetSpecificTerms: JsonSerializer.SerializeToElement(new { schemaVersion = 1, classification = "Common" }),
                Identifiers:
                [
                    new SecurityIdentifierDto(
                        SecurityIdentifierKind.Cusip,
                        "037833100",
                        true,
                        asOfUtc.AddDays(-1),
                        null,
                        "Bloomberg")
                ],
                Aliases: [],
                Version: 4,
                EffectiveFrom: asOfUtc.AddDays(-10),
                EffectiveTo: null)));

        await using var app = await CreateAppAsync(validationService, queryService: queryService);
        var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            "/api/security-master/resolve",
            new ResolveSecurityRequest(
                SecurityIdentifierKind.Cusip,
                "037833100",
                "Bloomberg",
                asOfUtc,
                ActiveOnly: false));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await queryService.Received(1).GetByIdentifierAsync(
            SecurityIdentifierKind.Cusip,
            "037833100",
            "Bloomberg",
            Arg.Any<CancellationToken>(),
            asOfUtc);
    }

    [Theory]
    [InlineData(UserPermission.ViewTrades, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewSecurityMaster, HttpStatusCode.OK)]
    [InlineData(UserPermission.ModifySecurityMaster, HttpStatusCode.OK)]
    public async Task RecordedBatch_EnforcesSecurityMasterReadPermission(UserPermission permission, HttpStatusCode status)
    {
        var query = Substitute.For<ContractsSecurityMasterQueryService, IRecordedIdentifierBatchReader>();
        var reader = (IRecordedIdentifierBatchReader)query;
        var at = new DateTimeOffset(2026, 5, 20, 13, 45, 0, TimeSpan.Zero);
        var request = new RecordedIdentifierBatchRequest(at, [new(SecurityIdentifierKind.Ticker, "SYNTH")]);
        reader.ResolveRecordedIdentifiersAsync(Arg.Any<RecordedIdentifierBatchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RecordedIdentifierBatch(at, at, [new(request.Identifiers[0], RecordedIdentifierStatus.NoMatch, [], null)]));
        await using var app = await CreateAppAsync(Substitute.For<ISecurityValidationService>(), permission, query);

        using var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.SecurityMasterResolveRecorded, request);

        response.StatusCode.Should().Be(status);
        if (status == HttpStatusCode.OK)
        {
            var batch = await response.Content.ReadFromJsonAsync<RecordedIdentifierBatch>();
            batch!.Results.Should().ContainSingle(r => r.Status == RecordedIdentifierStatus.NoMatch);
        }
        else
            await reader.DidNotReceiveWithAnyArgs().ResolveRecordedIdentifiersAsync(default!, default);
    }

    [Fact]
    public async Task RecordedBatch_NoReader_RefusesFallbackToLatestProjection()
    {
        await using var app = await CreateAppAsync(Substitute.For<ISecurityValidationService>());
        var request = new RecordedIdentifierBatchRequest(DateTimeOffset.UtcNow, [new(SecurityIdentifierKind.Ticker, "SYNTH")]);

        using var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.SecurityMasterResolveRecorded, request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData(UserPermission.ViewSecurityMaster, "?activeOn=2020-06-01&take=2", HttpStatusCode.OK)]
    [InlineData(UserPermission.ViewSecurityMaster, "?activeOn=2020-06-01&after=7e57d004-2b97-4e7a-b45f-5387367791cd", HttpStatusCode.BadRequest)]
    [InlineData(UserPermission.ViewSecurityMaster, "?activeOn=2020-06-01&knownOn=2999-01-01T00:00:00Z", HttpStatusCode.BadRequest)]
    [InlineData(UserPermission.None, "?activeOn=2020-06-01", HttpStatusCode.Forbidden)]
    public async Task Universe_IsPermissioned_AndKeepsTheTwoClocksApart(UserPermission permission, string queryString, HttpStatusCode status)
    {
        var query = Substitute.For<ContractsSecurityMasterQueryService, ISecurityUniverseReader>();
        var reader = (ISecurityUniverseReader)query;
        var on = new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero);
        reader.ReadUniverseAsync(Arg.Any<SecurityUniverseRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityUniversePage(on, DateTimeOffset.UtcNow, null, 1,
                [new(Guid.NewGuid(), "Delisted Corp", "Equity", "USD", on.AddYears(-5), on.AddYears(1), [], 2)], null,
                [new(SecurityUniverseExclusionReason.AlreadyEnded, 3)], ["Only loaded securities appear."]));
        await using var app = await CreateAppAsync(Substitute.For<ISecurityValidationService>(), permission, query);

        using var response = await app.GetTestClient().GetAsync(UiApiRoutes.SecurityMasterUniverse + queryString);

        response.StatusCode.Should().Be(status);
        if (status != HttpStatusCode.OK)
        {
            await reader.DidNotReceiveWithAnyArgs().ReadUniverseAsync(default!, default);
            return;
        }

        (await response.Content.ReadAsStringAsync()).Should().Contain("AlreadyEnded").And.Contain("Delisted Corp");
        await reader.Received(1).ReadUniverseAsync(Arg.Is<SecurityUniverseRequest>(request =>
            request.ActiveOn.Instant == on && request.KnownOn.Instant > on && request.Take == 2), Arg.Any<CancellationToken>());
    }

    private static async Task<WebApplication> CreateAppAsync(
        ISecurityValidationService validationService,
        UserPermission permissions = UserPermission.ModifySecurityMaster,
        ContractsSecurityMasterQueryService? queryService = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(queryService ?? Substitute.For<ContractsSecurityMasterQueryService>());
        builder.Services.AddSingleton(validationService);
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterConflictService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterIngestStatusService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterImportService>());
        builder.Services.AddSingleton(Substitute.For<ISecurityMasterEventStore>());

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.MapSecurityMasterEndpoints(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        await app.StartAsync();
        return app;
    }
}
