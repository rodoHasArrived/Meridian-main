using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Theory]
    [InlineData("capture")]
    [InlineData("preview")]
    [InlineData("create")]
    public async Task ClosePreparation_ReadOnlyCallerCannotMutateTemplatesOrPlans(string operation)
    {
        var fixture = new ClosePreparationEndpointFixture();
        await using var app = await CreateAppAsync(fixture.Register,
            mapLedgerApi: true, currentUserPermissions: UserPermission.ViewLedgerReports);

        using var response = await fixture.PostAsync(app.GetTestClient(), operation);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fixture.Preparation.ReceivedCalls().Should().BeEmpty();
        fixture.Close.ReceivedCalls().Should().BeEmpty();
        fixture.Books.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("capture", null, null)]
    [InlineData("preview", null, null)]
    [InlineData("create", null, null)]
    [InlineData("capture", "tenant-test", null)]
    [InlineData("preview", "tenant-test", null)]
    [InlineData("create", "tenant-test", null)]
    public async Task ClosePreparation_RequiresTrustedTenantAndCompany(
        string operation, string? tenantId, string? companyId)
    {
        var fixture = new ClosePreparationEndpointFixture();
        await using var app = await CreateAppAsync(fixture.Register,
            mapLedgerApi: true, currentUserPermissions: UserPermission.ManageLedgerReports,
            currentUserTenantId: tenantId, currentUserCompanyId: companyId);

        using var response = await fixture.PostAsync(app.GetTestClient(), operation);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fixture.Preparation.ReceivedCalls().Should().BeEmpty();
        fixture.Close.ReceivedCalls().Should().BeEmpty();
        fixture.Books.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("capture")]
    [InlineData("preview")]
    [InlineData("create")]
    public async Task ClosePreparation_MissingAuthenticatedActorCannotUseClientActor(string operation)
    {
        var fixture = new ClosePreparationEndpointFixture();
        await using var app = await CreateAppAsync(fixture.Register,
            mapLedgerApi: true, currentUserPermissions: UserPermission.ManageLedgerReports,
            currentUserName: "");

        using var response = await fixture.PostAsync(app.GetTestClient(), operation);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fixture.Preparation.ReceivedCalls().Should().BeEmpty();
        fixture.Close.ReceivedCalls().Should().BeEmpty();
        fixture.Books.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ClosePreparation_AllWritesUseAuthenticatedActorAndScope()
    {
        var fixture = new ClosePreparationEndpointFixture();
        fixture.AllowPreparation();
        await using var app = await CreateAppAsync(fixture.Register,
            mapLedgerApi: true, currentUserPermissions: UserPermission.ManageLedgerReports,
            currentUserName: "authenticated-accountant");
        var client = app.GetTestClient();

        foreach (var operation in new[] { "capture", "preview", "create" })
        {
            using var response = await fixture.PostAsync(client, operation);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        _ = fixture.Preparation.Received(1).CaptureTemplateAsync(
            Arg.Is<CaptureClosePlanTemplateRequestDto>(request => request.Actor == "authenticated-accountant"),
            "authenticated-accountant", "tenant-test", "tenant-test", Arg.Any<CancellationToken>());
        _ = fixture.Preparation.Received(1).PreviewAsync(
            Arg.Is<PreviewClosePreparationRequestDto>(request => request.Actor == "authenticated-accountant"),
            "authenticated-accountant", "tenant-test", "tenant-test", Arg.Any<CancellationToken>());
        _ = fixture.Preparation.Received(1).CreateAsync(
            Arg.Is<CreatePreparedClosePlanRequestDto>(request => request.Actor == "authenticated-accountant"),
            "authenticated-accountant", "tenant-test", "tenant-test", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("create")]
    public async Task ClosePreparation_ForeignTargetBookIsDeniedBeforePreparation(string operation)
    {
        var fixture = new ClosePreparationEndpointFixture(foreignTarget: true);
        await using var app = await CreateAppAsync(fixture.Register,
            mapLedgerApi: true, currentUserPermissions: UserPermission.ManageLedgerReports);

        using var response = await fixture.PostAsync(app.GetTestClient(), operation);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _ = fixture.Preparation.DidNotReceive().PreviewAsync(
            Arg.Any<PreviewClosePreparationRequestDto>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        _ = fixture.Preparation.DidNotReceive().CreateAsync(
            Arg.Any<CreatePreparedClosePlanRequestDto>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ClosePreparation_StalePreviewIsReportedAsConflict()
    {
        var fixture = new ClosePreparationEndpointFixture();
        fixture.Preparation.CreateAsync(
                Arg.Any<CreatePreparedClosePlanRequestDto>(), "ops-user", "tenant-test", "tenant-test",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ClosePreparationPreviewStaleException("The preparation preview is stale. Preview again."));
        await using var app = await CreateAppAsync(fixture.Register,
            mapLedgerApi: true, currentUserPermissions: UserPermission.ManageLedgerReports);

        using var response = await fixture.PostAsync(app.GetTestClient(), "create");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("preview is stale");
        (await response.Content.ReadAsStringAsync()).Should().Contain("PREPARATION_PREVIEW_STALE");
    }

    private sealed class ClosePreparationEndpointFixture
    {
        private readonly ClosePeriodPlanDto _sourcePlan;
        private readonly ClosePlanTemplateDto _template;
        private readonly ClosePreparationPreviewDto _preview;
        private readonly IFundProfileTenancyRegistry _registry = Substitute.For<IFundProfileTenancyRegistry>();

        public IAccountingClosePreparationService Preparation { get; } = Substitute.For<IAccountingClosePreparationService>();
        public IAccountingCloseManagementService Close { get; } = Substitute.For<IAccountingCloseManagementService>();
        public ILedgerBookService Books { get; } = Substitute.For<ILedgerBookService>();

        public ClosePreparationEndpointFixture(bool foreignTarget = false)
        {
            var sourceWorkflowId = Guid.NewGuid();
            var accountId = Guid.NewGuid();
            var sourceBookId = Guid.NewGuid();
            var now = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
            var sourceBook = new LedgerBookDto(sourceBookId, "fund-source", accountId,
                FundStructureNodeKindDto.Account, "Source book", "USD", now, now);
            var targetBook = sourceBook with
            {
                LedgerBookId = Guid.NewGuid(),
                FundProfileId = foreignTarget ? "fund-foreign" : "fund-source",
                DisplayName = "Target book"
            };
            var sourcePeriod = new LedgerPeriodDto(Guid.NewGuid(), sourceBookId, 2026, 9, "2026-09",
                new(2026, 9, 1), new(2026, 9, 30), LedgerPeriodStatusDto.HardClosed, now, now, 4);
            var targetPeriod = new LedgerPeriodDto(Guid.NewGuid(), targetBook.LedgerBookId, 2026, 10, "2026-10",
                new(2026, 10, 1), new(2026, 10, 31), LedgerPeriodStatusDto.Open, now, null, 1);
            _sourcePlan = BuildScopedClosePlan(sourceWorkflowId, sourceBookId, accountId) with
            {
                PeriodId = sourcePeriod.PeriodId.ToString("D"),
                PeriodStart = sourcePeriod.StartDate,
                PeriodEnd = sourcePeriod.EndDate,
                WorkflowId = sourceWorkflowId,
                FundAccountId = accountId
            };
            _template = new(Guid.NewGuid(), 1, "Monthly close", sourceWorkflowId, sourceBookId,
                sourcePeriod.PeriodId.ToString("D"), accountId, sourceBook.FundProfileId,
                sourceBook.AccountingPolicyId, sourceBook.AccountingPolicyVersion, _sourcePlan.MaterialityPolicy,
                new("weekdays", "1", [0, 6], []), [], now, "template-owner", []);
            _preview = new(Guid.NewGuid(), _template.TemplateId, 1, sourceWorkflowId, targetBook, targetPeriod,
                _template.Calendar, [], [], false, true, now, now.AddMinutes(30));

            Close.GetPeriodPlanScopedAsync(sourceWorkflowId,
                "tenant-test", "tenant-test", Arg.Any<CancellationToken>()).Returns(_sourcePlan);
            Books.GetBookAsync(sourceBookId, Arg.Any<CancellationToken>()).Returns(sourceBook);
            Books.GetBookAsOfAsync(sourceBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(sourceBook);
            Books.GetBookAsync(targetBook.LedgerBookId, Arg.Any<CancellationToken>()).Returns(targetBook);
            Books.GetBookAsOfAsync(targetBook.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(targetBook);
            Books.ListPeriodsAsync(Arg.Is<LedgerPeriodQuery>(query => query.LedgerBookId == sourceBookId),
                Arg.Any<CancellationToken>()).Returns([sourcePeriod]);
            Books.ListPeriodsAsync(Arg.Is<LedgerPeriodQuery>(query => query.LedgerBookId == targetBook.LedgerBookId),
                Arg.Any<CancellationToken>()).Returns([targetPeriod]);
            _registry.ResolveAsync("fund-source", Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership("fund-source", "tenant-test", "tenant-test"));
            _registry.ResolveAsync("fund-foreign", Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership("fund-foreign", "tenant-foreign", "tenant-foreign"));
            Preparation.GetTemplateAsync(_template.TemplateId, 1,
                Arg.Any<CancellationToken>()).Returns(_template);
            Preparation.GetPreviewAsync(_preview.PreviewId,
                Arg.Any<CancellationToken>()).Returns(_preview);
        }

        public void Register(IServiceCollection services)
        {
            services.AddSingleton(Preparation);
            services.AddSingleton(Close);
            services.AddSingleton(Books);
            services.AddSingleton(Substitute.For<ILedgerJournalStore>());
            services.AddSingleton(_registry);
        }

        public void AllowPreparation()
        {
            Preparation.CaptureTemplateAsync(Arg.Any<CaptureClosePlanTemplateRequestDto>(),
                Arg.Any<string>(), "tenant-test", "tenant-test", Arg.Any<CancellationToken>()).Returns(_template);
            Preparation.PreviewAsync(Arg.Any<PreviewClosePreparationRequestDto>(),
                Arg.Any<string>(), "tenant-test", "tenant-test", Arg.Any<CancellationToken>()).Returns(_preview);
            Preparation.CreateAsync(Arg.Any<CreatePreparedClosePlanRequestDto>(),
                    Arg.Any<string>(), "tenant-test", "tenant-test", Arg.Any<CancellationToken>())
                .Returns(new PreparedClosePlanResultDto(Guid.NewGuid(), _template.TemplateId, 1,
                    _sourcePlan.WorkflowId!.Value, _preview.TargetBook.LedgerBookId, _preview.TargetPeriod.PeriodId,
                    _preview.CreatedAtUtc, "authenticated-accountant", false, _sourcePlan with { IsPeriodLocked = false }, []));
        }

        public Task<HttpResponseMessage> PostAsync(HttpClient client, string operation)
        {
            const string forgedScope = "?tenantId=forged-tenant&companyId=forged-company";
            return operation switch
            {
                "capture" => client.PostAsJsonAsync(UiApiRoutes.LedgerCloseManagementTemplates + forgedScope,
                    new CaptureClosePlanTemplateRequestDto(_template.SourceWorkflowId, "Monthly close", [],
                        _template.Calendar, Actor: "forged-actor"), ServerJsonOptions),
                "preview" => client.PostAsJsonAsync(UiApiRoutes.LedgerCloseManagementPreparationPreview + forgedScope,
                    new PreviewClosePreparationRequestDto(_template.TemplateId, 1, _preview.TargetBook.LedgerBookId,
                        _preview.TargetPeriod.PeriodId, [], Actor: "forged-actor"), ServerJsonOptions),
                "create" => client.PostAsJsonAsync(UiApiRoutes.LedgerCloseManagementPreparationCreate + forgedScope,
                    new CreatePreparedClosePlanRequestDto(_preview.PreviewId, "stable-retry-key", "forged-actor"), ServerJsonOptions),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
        }
    }
}
