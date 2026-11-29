using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

public sealed class IntercompanyAgreementEndpointTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Create_DerivesTenantAndActorFromSession_NotBodyFields()
    {
        var command = Command();
        var service = Substitute.For<IIntercompanyAgreementService>();
        IntercompanyAgreementCallContext? actual = null;
        service.CreateAsync(Arg.Any<IntercompanyAgreementCallContext>(), command, Arg.Any<CancellationToken>())
            .Returns(Result(command)).AndDoes(callInfo => { var context = callInfo.ArgAt<IntercompanyAgreementCallContext>(0); actual = context; });
        await using var app = await CreateAppAsync(service);
        var body = JsonSerializer.SerializeToElement(command, JsonOptions).EnumerateObject()
            .ToDictionary(item => item.Name, item => (object?)item.Value);
        body["tenantId"] = "foreign-tenant";
        body["actor"] = "forged-approver";

        var response = await app.GetTestClient().PostAsJsonAsync("/api/fund-structure/intercompany-agreements", body);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        actual.Should().Be(new IntercompanyAgreementCallContext("tenant-a", "operator-a"));
    }

    [Fact]
    public async Task MissingTenantAndCompany_DeniesBeforeInvokingRegistry()
    {
        var service = Substitute.For<IIntercompanyAgreementService>();
        await using var app = await CreateAppAsync(service, includeScope: false);

        var response = await app.GetTestClient().GetAsync("/api/fund-structure/intercompany-agreements");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task UnconfiguredRegistry_ReturnsUnavailable_WithoutLocalFallback()
    {
        await using var app = await CreateAppAsync(null);

        var response = await app.GetTestClient().GetAsync("/api/fund-structure/intercompany-agreements");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task ReadOnlyPermission_MasksMutationCapabilities_AndCannotCreate()
    {
        var command = Command();
        var service = Substitute.For<IIntercompanyAgreementService>();
        service.ListAsync(Arg.Any<IntercompanyAgreementCallContext>(), Arg.Any<IntercompanyAgreementQueryDto>(), Arg.Any<CancellationToken>())
            .Returns(new IntercompanyAgreementListDto([Detail(command.AgreementId)], null) { CanCreate = true });
        await using var app = await CreateAppAsync(service, permissions: UserPermission.ManageDirectLending);

        var response = await app.GetTestClient().GetAsync("/api/fund-structure/intercompany-agreements");
        var list = await response.Content.ReadFromJsonAsync<IntercompanyAgreementListDto>(JsonOptions);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        list!.CanCreate.Should().BeFalse();
        list.ReferencePostingSupported.Should().BeFalse();
        list.Items.Single().Capabilities.CanApprove.Should().BeFalse();
        list.Items.Single().Capabilities.CanEdit.Should().BeFalse();
        (await app.GetTestClient().PostAsJsonAsync("/api/fund-structure/intercompany-agreements", command))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RouteBodyIdentityMismatch_IsRejectedBeforeChangingAnotherAgreement()
    {
        var service = Substitute.For<IIntercompanyAgreementService>();
        var command = Command();
        await using var app = await CreateAppAsync(service);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"/api/fund-structure/intercompany-agreements/{Guid.NewGuid()}/proposals/{command.ProposalId}/submit", command);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        service.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task JournalCoverage_RequiresLedgerPermissionInAdditionToAgreementAccess()
    {
        var service = Substitute.For<IIntercompanyAgreementService>();
        await using var app = await CreateAppAsync(service);

        var response = await app.GetTestClient().GetAsync(
            $"/api/fund-structure/intercompany-agreements/{Guid.NewGuid()}/journal-lines?ledgerBookId={Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task JournalCoverage_ForeignBookOwnershipLooksUnknown_AndDoesNotQuerySourceLines()
    {
        var detail = Detail(Guid.NewGuid());
        var bookId = Guid.NewGuid();
        var service = Substitute.For<IIntercompanyAgreementService>();
        service.GetAsync(Arg.Any<IntercompanyAgreementCallContext>(), detail.AgreementId,
            Arg.Any<DateOnly?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(detail);
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(bookId, "foreign-fund", detail.PartyOneId, FundStructureNodeKindDto.Entity,
                "Foreign book", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync("foreign-fund", Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership("foreign-fund", "foreign-tenant", "foreign-company"));
        await using var app = await CreateAppAsync(service, permissions: UserPermission.AdminMaintenance,
            configure: services => { services.AddSingleton(ledger); services.AddSingleton(tenancy); });

        var response = await app.GetTestClient().GetAsync(
            $"/api/fund-structure/intercompany-agreements/{detail.AgreementId}/journal-lines?ledgerBookId={bookId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _ = ledger.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("APPROVE")]
    [InlineData("approve/")]
    public async Task ApiKeyPrincipal_CannotApproveEvenWithManagementPermission(string action)
    {
        var service = Substitute.For<IIntercompanyAgreementService>();
        var command = Command();
        await using var app = await CreateAppAsync(service, apiKey: true);

        var response = await app.GetTestClient().PostAsJsonAsync(
            $"/api/fund-structure/intercompany-agreements/{command.AgreementId}/proposals/{command.ProposalId}/{action}", command);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("missing", HttpStatusCode.NotFound)]
    [InlineData("conflict", HttpStatusCode.Conflict)]
    [InlineData("forbidden", HttpStatusCode.Forbidden)]
    [InlineData("validation", HttpStatusCode.BadRequest)]
    public async Task DomainFailures_UseStableHttpStatus(string failure, HttpStatusCode expected)
    {
        Exception exception = failure switch
        {
            "missing" => new IntercompanyAgreementNotFoundException(),
            "conflict" => new IntercompanyAgreementConflictException("Changed version"),
            "forbidden" => new IntercompanyAgreementForbiddenException("Independent reviewer required"),
            _ => new IntercompanyAgreementValidationException("Invalid terms")
        };
        var service = Substitute.For<IIntercompanyAgreementService>();
        service.CreateAsync(Arg.Any<IntercompanyAgreementCallContext>(), Arg.Any<IntercompanyAgreementCommandDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(exception);
        await using var app = await CreateAppAsync(service);

        var response = await app.GetTestClient().PostAsJsonAsync("/api/fund-structure/intercompany-agreements", Command());

        response.StatusCode.Should().Be(expected);
    }

    private static IntercompanyAgreementCommandDto Command() => new(Guid.NewGuid(), Guid.NewGuid(), 0, Guid.NewGuid());

    private static IntercompanyAgreementDetailDto Detail(Guid id) => new(id, 1, "IC-1", "Synthetic agreement",
        Guid.NewGuid(), "Lender", Guid.NewGuid(), "Borrower", IntercompanyAgreementTypeDto.Loan, "USD",
        new DateOnly(2026, 1, 1), IntercompanyAgreementStatusDto.Unapproved, null, null, [], [], [],
        new(true, true, true, true, true, true, true));

    private static IntercompanyAgreementCommandResultDto Result(IntercompanyAgreementCommandDto command)
    {
        var detail = Detail(command.AgreementId);
        return new(detail, new(command.CommandId, "Create", "synthetic-hash", "operator-a", DateTimeOffset.UtcNow, 1, detail));
    }

    private static async Task<WebApplication> CreateAppAsync(IIntercompanyAgreementService? service,
        bool includeScope = true, bool apiKey = false, UserPermission permissions = UserPermission.ManageFundStructure,
        Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        if (service is not null)
            builder.Services.AddSingleton(service);
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items[LoginSessionMiddleware.CurrentUserKey] = "operator-a";
            http.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            if (includeScope)
            {
                http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-a";
                http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-a";
            }
            if (apiKey)
                http.Items["CurrentUserIsApiKey"] = true;
            await next(http);
        });
        app.MapIntercompanyAgreementEndpoints(JsonOptions);
        await app.StartAsync();
        return app;
    }
}
