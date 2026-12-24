using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Meridian.Application.Composition;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Identity.Auth;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.DirectLending;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

[Collection("Sequential")]
public sealed class DirectLendingEndpointsTests
{
    [Fact]
    public async Task FacilityPreview_ReadsVersionedTermsAndRejectsStaleDraftWithoutWriting()
    {
        var service = new InMemoryDirectLendingService();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service));
        using var client = app.GetTestClient();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        var route = $"/api/loans/{loan.LoanId}/facility/preview";
        var request = new FacilityPreviewRequest(loan.EffectiveDate);
        using var response = await client.PostAsJsonAsync(route, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await response.Content.ReadFromJsonAsync<FacilityPreview>();
        preview!.Reference.Borrower.Should().Be(loan.Borrower);
        preview.UnusedCommitment.Should().Be(loan.CurrentTerms.CommitmentAmount);
        preview.AvailableToDraw.Should().Be(0m, "activation has not occurred");
        var stale = new FacilityDraft(1, "old", 100m, loan.EffectiveDate, loan.EffectiveDate, 0m, "Test");
        using var rejected = await client.PostAsJsonAsync(route, request with { Draft = stale });
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await service.GetHistoryAsync(loan.LoanId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Reconcile_OptionalTolerancesAreRetainedAndChangedRetryConflicts()
    {
        var service = new InMemoryDirectLendingService();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service));
        using var client = app.GetTestClient();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        client.DefaultRequestHeaders.Add("X-Command-Id", Guid.NewGuid().ToString());
        var route = $"/api/loans/{loan.LoanId}/reconcile";
        var request = new ReconcileLoanRequest(0.01m, 1);
        using var response = await client.PostAsJsonAsync(route, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var run = await response.Content.ReadFromJsonAsync<ReconciliationRunDto>();
        run!.AmountTolerance.Should().Be(0.01m);
        run.DateToleranceDays.Should().Be(1);
        using var retry = await client.PostAsJsonAsync(route, request);
        (await retry.Content.ReadFromJsonAsync<ReconciliationRunDto>()).Should().Be(run);
        using var conflict = await client.PostAsJsonAsync(route, new ReconcileLoanRequest(0.02m, 1));
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await service.GetReconciliationRunsAsync(loan.LoanId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Obligations_ReadsRetainedRecordsWithoutMutation_AndValidatesTheWindow()
    {
        var service = new InMemoryDirectLendingService();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service));
        using var client = app.GetTestClient();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());

        using var unavailable = await client.GetAsync($"/api/loans/{loan.LoanId}/obligations?asOf=2026-06-30&horizonDays=30");
        unavailable.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = await unavailable.Content.ReadFromJsonAsync<LoanObligationFulfillmentDto>();
        view!.Status.Should().Be("Unavailable");
        view.AsOf.Should().Be(new DateOnly(2026, 6, 30));
        view.HorizonDays.Should().Be(30);
        (await service.GetProjectionsAsync(loan.LoanId)).Should().BeEmpty("the read never requests a projection");
        (await service.GetReconciliationRunsAsync(loan.LoanId)).Should().BeEmpty();

        using var badWindow = await client.GetAsync($"/api/loans/{loan.LoanId}/obligations?horizonDays=5000");
        badWindow.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var missing = await client.GetAsync($"/api/loans/{Guid.NewGuid()}/obligations");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SecurityDrift_ListsUnlinkedLoans_NeedsTheSecurityMaster_AndALendingPermission()
    {
        var service = new InMemoryDirectLendingService();
        await using (var app = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service)
            .AddSingleton(Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>())))
        {
            var loan = await service.CreateLoanAsync(BuildCreateRequest());
            var report = await app.GetTestClient().GetFromJsonAsync<LoanSecurityDriftReportDto>("/api/loans/security-drift");
            report!.LoansCompared.Should().Be(0);
            report.LoansNotCompared.Should().Be(1);
            report.Loans.Should().ContainSingle().Which.LoanId.Should().Be(loan.LoanId);
        }

        await using (var withoutMaster = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service)))
            (await withoutMaster.GetTestClient().GetAsync("/api/loans/security-drift")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        await using var denied = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service), UserPermission.ViewStrategies);
        (await denied.GetTestClient().GetAsync("/api/loans/security-drift")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ObligationAgenda_ListsUnprojectedLoansWithoutMutation_AndValidatesTheWindows()
    {
        var service = new InMemoryDirectLendingService();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service));
        using var client = app.GetTestClient();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());

        using var response = await client.GetAsync("/api/loans/obligations/agenda?asOf=2026-06-30&horizonDays=30&dueSoonDays=5");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var agenda = await response.Content.ReadFromJsonAsync<LoanObligationAgendaDto>();
        agenda!.AsOf.Should().Be(new DateOnly(2026, 6, 30));
        agenda.HorizonDays.Should().Be(30);
        agenda.DueSoonDays.Should().Be(5);
        agenda.Status.Should().Be("Unavailable", "the only loan has no projection, which is not the same as nothing due");
        agenda.Items.Should().BeEmpty();
        agenda.Loans.Should().ContainSingle().Which.LoanId.Should().Be(loan.LoanId);
        (await service.GetProjectionsAsync(loan.LoanId)).Should().BeEmpty("the agenda never requests a projection");
        (await service.GetReconciliationRunsAsync(loan.LoanId)).Should().BeEmpty();

        using var badHorizon = await client.GetAsync("/api/loans/obligations/agenda?horizonDays=5000");
        badHorizon.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var badDueSoon = await client.GetAsync("/api/loans/obligations/agenda?dueSoonDays=91");
        badDueSoon.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DerivedWrites_ExhaustOwnedLimiter_Return429WithRetryAfterWithoutExtraMutation()
    {
        using var quiet = new Meridian.Tests.Application.Composition.ProductionEnvironmentQuietScope();
        using var bypass = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MDC_DISABLE_RATE_LIMIT", "true");
        var service = new InMemoryDirectLendingService();
        var cashFlows = Substitute.For<IContractualCashFlowPreviewService>();
        var runs = Substitute.For<IContractualCashFlowRunStore>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IDirectLendingService>(service);
            services.AddSingleton(cashFlows);
            services.AddSingleton(runs);
        }, forceRateLimit: true);
        var client = app.GetTestClient();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        client.DefaultRequestHeaders.Add("X-Command-Id", Guid.NewGuid().ToString());
        var request = new RequestProjectionRunRequest(new DateOnly(2026, 6, 30), null, null, null);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var accepted = await client.PostAsJsonAsync($"/api/loans/{loan.LoanId}/projections", request);
            accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        // Derived writes and contractual calculation/retention routes share the same owned budget.
        using var rejected = await client.PostAsync($"/api/loans/{loan.LoanId}/reconcile", null);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        rejected.Headers.RetryAfter.Should().NotBeNull();
        rejected.Headers.RetryAfter!.Delta.Should().NotBeNull();
        rejected.Headers.RetryAfter.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        (await service.GetProjectionsAsync(loan.LoanId)).Should().ContainSingle();
        (await service.GetReconciliationRunsAsync(loan.LoanId)).Should().BeEmpty();

        var cashFlowRequest = new ContractualCashFlowRequest(new(2026, 6, 30),
            new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero));
        using var rejectedPreview = await client.PostAsJsonAsync(
            $"/api/loans/{loan.LoanId}/projections/preview", cashFlowRequest);
        using var rejectedRetention = await client.PostAsJsonAsync(
            $"/api/loans/{loan.LoanId}/projections/contractual-runs",
            new CreateContractualCashFlowRunRequest(Guid.NewGuid(), cashFlowRequest));
        foreach (var response in new[] { rejectedPreview, rejectedRetention })
        {
            response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter!.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        }
        cashFlows.ReceivedCalls().Should().BeEmpty("throttling precedes calculation");
        runs.ReceivedCalls().Should().BeEmpty("throttling precedes retained-evidence reads or writes");
    }

    [Fact]
    public async Task ContractualRuns_ListRetainedPacketsForTheLoanToViewers()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        var request = new ContractualCashFlowRequest(new(2026, 6, 30), new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero));
        var contract = new ContractualCashFlowContract(new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1), "USD",
            [new("main", 1000, 3, Meridian.Contracts.SecurityMaster.DayCountConvention.Actual365, 0.10m)]);
        var run = new ContractualCashFlowRun(Guid.NewGuid(), ContractualCashFlowSubjectKinds.Loan, loan.LoanId, request.KnowledgeCutoff,
            contract, request, ContractualCashFlowEngine.Calculate(contract, request), "operator-a");
        var runs = Substitute.For<IContractualCashFlowRunStore>();
        runs.ListAsync(ContractualCashFlowSubjectKinds.Loan, loan.LoanId, Arg.Any<CancellationToken>())
            .Returns(new ContractualCashFlowRunListing[] { new(run.RunId, run, null) });
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IDirectLendingService>(service);
            services.AddSingleton(runs);
        }, permissions: UserPermission.ViewDirectLending);
        var client = app.GetTestClient();

        using var response = await client.GetAsync($"/api/loans/{loan.LoanId}/projections/contractual-runs");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var summaries = await response.Content.ReadFromJsonAsync<ContractualCashFlowRunSummary[]>(new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        summaries!.Should().ContainSingle().Which.Should().Match<ContractualCashFlowRunSummary>(s => s.RunId == run.RunId && s.Verified && s.Actor == "operator-a");
        (await client.GetAsync($"/api/loans/{Guid.NewGuid()}/projections/contractual-runs")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-command-id")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task DerivedRuns_WithoutValidCommandIdentity_RejectBeforeMutation(string? commandId)
    {
        var service = new InMemoryDirectLendingService();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service));
        var client = app.GetTestClient();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        if (commandId is not null)
            client.DefaultRequestHeaders.Add("X-Command-Id", commandId);
        var projection = await client.PostAsJsonAsync($"/api/loans/{loan.LoanId}/projections", new RequestProjectionRunRequest(new DateOnly(2026, 6, 30), null, null, null));
        projection.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var reconciliation = await client.PostAsync($"/api/loans/{loan.LoanId}/reconcile", null);
        reconciliation.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await service.GetProjectionsAsync(loan.LoanId)).Should().BeEmpty();
        (await service.GetReconciliationRunsAsync(loan.LoanId)).Should().BeEmpty();
    }

    [Fact]
    public async Task DerivedRuns_RetryWithCommandHeader_RetainsRunsAndRejectsChangedProjectionDate()
    {
        var service = new InMemoryDirectLendingService();
        await using var app = await CreateAppAsync(services => services.AddSingleton<IDirectLendingService>(service));
        var client = app.GetTestClient();
        var loan = await service.CreateLoanAsync(BuildCreateRequest());
        client.DefaultRequestHeaders.Add("X-Command-Id", Guid.NewGuid().ToString());
        var route = $"/api/loans/{loan.LoanId}";
        var request = new RequestProjectionRunRequest(new DateOnly(2026, 6, 30), null, null, null);
        var first = await client.PostAsJsonAsync($"{route}/projections", request);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var projection = await first.Content.ReadFromJsonAsync<ProjectionRunDto>();
        var retry = await client.PostAsJsonAsync($"{route}/projections", request);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await retry.Content.ReadFromJsonAsync<ProjectionRunDto>()).Should().Be(projection);
        (await service.GetProjectionsAsync(loan.LoanId)).Should().ContainSingle();
        var changed = await client.PostAsJsonAsync($"{route}/projections", new RequestProjectionRunRequest(new DateOnly(2026, 7, 1), null, null, null));
        changed.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var reconciliation = await client.PostAsync($"{route}/reconcile", null);
        reconciliation.StatusCode.Should().Be(HttpStatusCode.OK);
        var run = await reconciliation.Content.ReadFromJsonAsync<ReconciliationRunDto>();
        var reconciliationRetry = await client.PostAsync($"{route}/reconcile", null);
        reconciliationRetry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await reconciliationRetry.Content.ReadFromJsonAsync<ReconciliationRunDto>()).Should().Be(run);
        (await service.GetReconciliationRunsAsync(loan.LoanId)).Should().ContainSingle();
    }

    [Fact]
    public async Task DirectLendingEndpoints_ShouldCreateAndFetchLoanLifecycle()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
        });

        var client = app.GetTestClient();
        var createRequest = BuildCreateRequest();

        var createResponse = await client.PostAsJsonAsync("/api/loans", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var created = await createResponse.Content.ReadFromJsonAsync<LoanContractDetailDto>();
        created.Should().NotBeNull();
        created!.Status.Should().Be(LoanStatus.Draft);

        var activateResponse = await client.PostAsJsonAsync($"/api/loans/{created.LoanId}/activate", new ActivateLoanRequest(new DateOnly(2026, 3, 22)));
        activateResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var drawdownResponse = await client.PostAsJsonAsync(
            $"/api/loans/{created.LoanId}/drawdowns",
            new BookDrawdownRequest(200_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), "wire-9"));
        drawdownResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var drawdownState = await drawdownResponse.Content.ReadFromJsonAsync<LoanServicingStateDto>();
        drawdownState.Should().NotBeNull();
        drawdownState!.Balances.PrincipalOutstanding.Should().Be(200_000m);

        var accrualResponse = await client.PostAsJsonAsync(
            $"/api/loans/{created.LoanId}/accruals/daily",
            new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)));
        accrualResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var penaltyResponse = await client.PostAsJsonAsync(
            $"/api/loans/{created.LoanId}/prepayment-penalties",
            new ChargePrepaymentPenaltyRequest(200_000m, new DateOnly(2026, 3, 24), "prepay-rebuild"));
        penaltyResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var accrual = await accrualResponse.Content.ReadFromJsonAsync<DailyAccrualEntryDto>();
        accrual.Should().NotBeNull();
        accrual!.InterestAmount.Should().Be(44.44m); // 44.4444 rounded to cents

        var getLoan = await client.GetFromJsonAsync<LoanContractDetailDto>($"/api/loans/{created.LoanId}");
        getLoan.Should().NotBeNull();
        getLoan!.Status.Should().Be(LoanStatus.Active);

        var contractProjection = await client.GetFromJsonAsync<LoanContractDetailDto>($"/api/loans/{created.LoanId}/projections/contract");
        contractProjection.Should().NotBeNull();
        contractProjection!.CurrentTermsVersion.Should().Be(1);

        var servicing = await client.GetFromJsonAsync<LoanServicingStateDto>($"/api/loans/{created.LoanId}/servicing-state");
        servicing.Should().NotBeNull();
        servicing!.AccrualEntries.Should().ContainSingle();

        var servicingProjection = await client.GetFromJsonAsync<LoanServicingStateDto>($"/api/loans/{created.LoanId}/projections/servicing");
        servicingProjection.Should().NotBeNull();
        servicingProjection!.Balances.PrincipalOutstanding.Should().Be(200_000m);
        servicingProjection.AccrualEntries.Should().ContainSingle();

        var projectedLots = await client.GetFromJsonAsync<List<DrawdownLotDto>>($"/api/loans/{created.LoanId}/projections/drawdown-lots");
        projectedLots.Should().NotBeNull();
        projectedLots!.Should().ContainSingle();
        projectedLots[0].OriginalPrincipal.Should().Be(200_000m);

        var projectedRevisions = await client.GetFromJsonAsync<List<ServicingRevisionDto>>($"/api/loans/{created.LoanId}/projections/revisions");
        projectedRevisions.Should().NotBeNull();
        projectedRevisions!.Should().HaveCount(3);

        var projectedAccruals = await client.GetFromJsonAsync<List<DailyAccrualEntryDto>>($"/api/loans/{created.LoanId}/projections/accruals");
        projectedAccruals.Should().NotBeNull();
        projectedAccruals!.Should().ContainSingle();

        var history = await client.GetFromJsonAsync<List<LoanEventLineageDto>>($"/api/loans/{created.LoanId}/history");
        history.Should().NotBeNull();
        history!.Should().HaveCount(5);
        history.Select(static item => item.EventType).Should().ContainInOrder(
            "loan.created",
            "loan.activated",
            "loan.drawdown-booked",
            "loan.daily-accrual-posted",
            "loan.prepayment-penalty-charged");
        history.All(static item => item.CommandId.HasValue).Should().BeTrue();
        history.All(static item => item.CorrelationId.HasValue).Should().BeTrue();
        history.All(static item => item.ReplayFlag is false).Should().BeTrue();

        var rebuildResponse = await client.PostAsync($"/api/loans/{created.LoanId}/rebuild-state", content: null);
        rebuildResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var rebuilt = await rebuildResponse.Content.ReadFromJsonAsync<LoanAggregateSnapshotDto>();
        rebuilt.Should().NotBeNull();
        rebuilt!.AggregateVersion.Should().Be(5);
        rebuilt.Servicing.Balances.PenaltyAccruedUnpaid.Should().Be(4_000m);
        rebuilt.Servicing.AccrualEntries.Should().ContainSingle();

        var termsVersions = await client.GetFromJsonAsync<List<LoanTermsVersionDto>>($"/api/loans/{created.LoanId}/terms-versions");
        termsVersions.Should().NotBeNull();
        termsVersions!.Should().ContainSingle();

        var termsProjection = await client.GetFromJsonAsync<List<LoanTermsVersionDto>>($"/api/loans/{created.LoanId}/projections/terms-versions");
        termsProjection.Should().NotBeNull();
        termsProjection!.Should().ContainSingle();
    }

    [Fact]
    public async Task DirectLendingEndpoints_ShouldReturnNotFoundForUnknownLoan()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
        });

        var client = app.GetTestClient();
        var missingId = Guid.NewGuid();

        var getResponse = await client.GetAsync($"/api/loans/{missingId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var servicingResponse = await client.GetAsync($"/api/loans/{missingId}/servicing-state");
        servicingResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DirectLendingEndpoints_ShouldIgnoreIngressReplayFlagMetadataInHistory()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
        });

        var client = app.GetTestClient();
        var commandId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var causationId = Guid.NewGuid();

        var createEnvelope = new DirectLendingCommandEnvelope<CreateLoanRequest>(
            BuildCreateRequest(),
            new DirectLendingCommandMetadataDto(
                CommandId: commandId,
                CorrelationId: correlationId,
                CausationId: causationId,
                SourceSystem: "ops-audit-test",
                ReplayFlag: true));

        var createResponse = await client.PostAsJsonAsync("/api/loans", createEnvelope);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var created = await createResponse.Content.ReadFromJsonAsync<LoanContractDetailDto>();
        created.Should().NotBeNull();

        var history = await client.GetFromJsonAsync<List<LoanEventLineageDto>>($"/api/loans/{created!.LoanId}/history");
        history.Should().NotBeNull();
        history!.Should().ContainSingle();
        history[0].CommandId.Should().Be(commandId);
        history[0].CorrelationId.Should().Be(correlationId);
        history[0].CausationId.Should().Be(causationId);
        history[0].SourceSystem.Should().Be("ops-audit-test");
        history[0].ReplayFlag.Should().BeFalse();
    }

    [Fact]
    public async Task DirectLendingEndpoints_ShouldExposeCollateralStatusPikRestructureAndAmortizationParity()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
        });

        var client = app.GetTestClient();
        var createResponse = await client.PostAsJsonAsync("/api/loans", BuildCreateRequest());
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<LoanContractDetailDto>();
        created.Should().NotBeNull();

        var loanId = created!.LoanId;
        (await client.PostAsJsonAsync($"/api/loans/{loanId}/activate", new ActivateLoanRequest(new DateOnly(2026, 3, 22))))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(
            $"/api/loans/{loanId}/drawdowns",
            new BookDrawdownRequest(400_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), "wire-10")))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var collateralResponse = await client.PostAsJsonAsync(
            $"/api/loans/{loanId}/collateral",
            new AddCollateralRequest(CollateralType.RealEstate, "Phoenix industrial property", 650_000m, CurrencyCode.USD, new DateOnly(2026, 4, 1)));
        collateralResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var collateralState = await collateralResponse.Content.ReadFromJsonAsync<LoanServicingStateDto>();
        collateralState.Should().NotBeNull();
        var collateral = collateralState!.Collateral.Should().ContainSingle().Subject;

        var collateralList = await client.GetFromJsonAsync<List<CollateralDto>>($"/api/loans/{loanId}/collateral");
        collateralList.Should().NotBeNull();
        collateralList!.Should().ContainSingle(item => item.CollateralId == collateral.CollateralId);

        var updateResponse = await client.PutAsJsonAsync(
            $"/api/loans/{loanId}/collateral/value",
            new UpdateCollateralValueRequest(collateral.CollateralId, 700_000m, new DateOnly(2026, 5, 1)));
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<LoanServicingStateDto>();
        updated!.Collateral!.Single().EstimatedValue.Should().Be(700_000m);

        var statusResponse = await client.PostAsJsonAsync(
            $"/api/loans/{loanId}/status-transitions",
            new TransitionLoanStatusRequest(LoanStatus.Workout, "Covenant breach notice", new DateOnly(2026, 5, 2)));
        statusResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await statusResponse.Content.ReadFromJsonAsync<LoanServicingStateDto>())!.Status.Should().Be(LoanStatus.Workout);

        var pikResponse = await client.PostAsJsonAsync(
            $"/api/loans/{loanId}/pik",
            new TogglePikRequest(true, new DateOnly(2026, 5, 3), "Borrower cash sweep approved"));
        pikResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await pikResponse.Content.ReadFromJsonAsync<LoanServicingStateDto>())!.IsPikToggled.Should().BeTrue();

        var restructureResponse = await client.PostAsJsonAsync(
            $"/api/loans/{loanId}/restructures",
            new RestructureLoanRequest(
                RestructuringType.MaturityExtension,
                "Approved workout extension",
                new DateOnly(2026, 5, 4),
                created.CurrentTerms with { MaturityDate = new DateOnly(2030, 3, 22) }));
        restructureResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await restructureResponse.Content.ReadFromJsonAsync<LoanContractDetailDto>())!
            .CurrentTerms.MaturityDate.Should().Be(new DateOnly(2030, 3, 22));

        var amortizationResponse = await client.PostAsJsonAsync(
            $"/api/loans/{loanId}/amortization/discount-premium",
            new AmortizeDiscountPremiumRequest(new DateOnly(2026, 5, 5)));
        amortizationResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var operations = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
        operations.Should().NotBeNull();
        var coverage = operations!.CollateralCoverage.Should().ContainSingle(row => row.LoanId == loanId).Subject;
        coverage.CollateralValue.Should().Be(700_000m);

        // JPY 100,000,000 is worth well under a million dollars. Counted at face it would lift coverage
        // of this USD loan more than a hundredfold.
        (await client.PostAsJsonAsync($"/api/loans/{loanId}/collateral",
            new AddCollateralRequest(CollateralType.RealEstate, "Tokyo property", 100_000_000m, CurrencyCode.JPY, new DateOnly(2026, 5, 6))))
            .EnsureSuccessStatusCode();
        var mixed = (await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations"))!
            .CollateralCoverage.Single(row => row.LoanId == loanId);
        mixed.CollateralValue.Should().Be(700_000m);
        mixed.CoverageRatio.Should().Be(coverage.CoverageRatio);
        mixed.Detail.Should().Contain("JPY 100,000,000.00").And.Contain("not counted");
        operations.CovenantStatusPosture.Should().ContainSingle(row => row.LoanId == loanId && row.PikEnabled);
    }

    [Fact]
    public async Task DirectLendingOperationsReadService_ShouldScopeJournalEvidenceToSelectedLedgerBook()
    {
        var selectedLedgerBookId = Guid.NewGuid();
        var otherLedgerBookId = Guid.NewGuid();
        var loanId = Guid.NewGuid();
        var borrower = new BorrowerInfoDto(Guid.NewGuid(), "Contoso Borrower LLC", Guid.NewGuid());
        var terms = BuildCreateRequest() with { LoanId = loanId, Borrower = borrower };
        var summary = new LoanSummaryDto(
            loanId,
            terms.FacilityName,
            borrower.BorrowerId,
            borrower.BorrowerName,
            LoanStatus.Active,
            terms.Terms.BaseCurrency,
            terms.Terms.CommitmentAmount,
            100_000m,
            25m,
            0m,
            900_000m,
            terms.Terms.OriginationDate,
            terms.Terms.MaturityDate,
            new DateOnly(2026, 3, 24),
            null);
        var portfolio = new LoanPortfolioSummaryDto(
            1,
            1,
            0,
            0,
            0,
            summary.CommitmentAmount,
            summary.PrincipalOutstanding,
            summary.InterestAccruedUnpaid,
            summary.PenaltyAccruedUnpaid,
            summary.AvailableToDraw,
            0m,
            [summary]);
        var contract = new LoanContractDetailDto(
            loanId,
            terms.FacilityName,
            borrower,
            LoanStatus.Active,
            terms.EffectiveDate,
            terms.EffectiveDate,
            null,
            1,
            terms.Terms,
            [new LoanTermsVersionDto(1, "terms-hash", terms.Terms, "create", null, DateTimeOffset.UtcNow)]);
        var servicing = new LoanServicingStateDto(
            loanId,
            LoanStatus.Active,
            terms.Terms.CommitmentAmount,
            100_000m,
            900_000m,
            new OutstandingBalancesDto(100_000m, 25m, 0m, 0m, 0m),
            [],
            null,
            new DateOnly(2026, 3, 24),
            null,
            1,
            [],
            [],
            []);
        var journals = new[]
        {
            BuildJournal(loanId, selectedLedgerBookId, JournalEntryStatus.Posted),
            BuildJournal(loanId, otherLedgerBookId, JournalEntryStatus.Draft)
        };

        var directLending = Substitute.For<IDirectLendingService>();
        directLending.GetPortfolioSummaryAsync(Arg.Any<CancellationToken>()).Returns(portfolio);
        directLending.GetLoanAsync(loanId, Arg.Any<CancellationToken>()).Returns(contract);
        directLending.GetServicingStateAsync(loanId, Arg.Any<CancellationToken>()).Returns(servicing);
        directLending.GetJournalsAsync(loanId, Arg.Any<CancellationToken>()).Returns(journals);
        directLending.GetReconciliationRunsAsync(loanId, Arg.Any<CancellationToken>()).Returns([]);
        directLending.GetProjectionsAsync(loanId, Arg.Any<CancellationToken>()).Returns([]);
        directLending.GetReconciliationExceptionsAsync(Arg.Any<CancellationToken>()).Returns([]);
        var service = new DirectLendingOperationsReadService(directLending);

        var selected = await service.GetOperationsAsync(selectedLedgerBookId);
        var mismatched = await service.GetOperationsAsync(Guid.NewGuid());

        selected.LedgerBookId.Should().Be(selectedLedgerBookId);
        selected.Journals.Should().ContainSingle(row =>
            row.LoanId == loanId &&
            row.PostedCount == 1 &&
            row.DraftCount == 0);
        selected.Evidence.Should().ContainSingle(row =>
            row.LoanId == loanId &&
            row.EvidenceType == "Journals" &&
            row.Label == "1 journal(s)");
        selected.CloseBlockers.Should().NotContain(row => row.BlockerType == "LedgerBookScope");

        mismatched.Journals.Should().ContainSingle(row =>
            row.LoanId == loanId &&
            row.PostedCount == 0 &&
            row.DraftCount == 0);
        mismatched.CloseBlockers.Should().ContainSingle(row =>
            row.LoanId == loanId &&
            row.BlockerType == "LedgerBookScope" &&
            row.Severity == "Critical");
    }

    [Theory]
    [InlineData("loanId")]
    [InlineData("securityId")]
    public async Task DirectLendingEndpoints_ShouldPreviewImportAndApplyServicerStatementRows(string identifierColumn)
    {
        var loan = BuildCreateRequest();
        await using var app = await CreateServicerAppAsync(loan.LoanId!.Value);
        using var client = app.GetTestClient();
        var securityId = Guid.Parse("27d48044-c555-424e-b130-0c893e3fedfa");
        var terms = loan.Terms with
        {
            SecurityMasterReference = new DirectLendingSecurityMasterReferenceDto(
                securityId, "DL-TERM", "test-fixture", "approval", "ledger-map")
        };
        var createResponse = await client.PostAsJsonAsync("/api/loans", loan with { Terms = terms });
        var created = await createResponse.Content.ReadFromJsonAsync<LoanContractDetailDto>();
        created.Should().NotBeNull();
        var loanId = created!.LoanId;

        (await client.PostAsJsonAsync($"/api/loans/{loanId}/activate", new ActivateLoanRequest(new DateOnly(2026, 3, 22))))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/api/loans/{loanId}/drawdowns", new BookDrawdownRequest(100_000m, new DateOnly(2026, 3, 22), new DateOnly(2026, 3, 24), "wire-servicer")))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var reportedId = identifierColumn == "securityId" ? securityId : loanId;
        var request = new ServicerStatementImportRequestDto(
            ServicerStatementKind.Remittance,
            "Northwind Servicer",
            new DateOnly(2026, 4, 30),
            "csv",
            "remittance.csv",
            $"rowId,kind,{identifierColumn},statementDate,effectiveDate,grossAmount,principalAmount,interestAmount,feeAmount,penaltyAmount,currency,externalRef,applyMode,sourceEventId\n" +
            $"REM-1,Remittance,{reportedId:D},2026-04-30,2026-04-30,10500.00,10000.00,500.00,0.00,0.00,USD,remit-1,ApplyMixedPayment,PAY-0001",
            ImportedBy: "ops-user",
            FundAccountId: "fund-direct-lending",
            CashAccountId: "cash-operating",
            SourceBindingId: "northwind",
            SourceAccountId: "collections");

        var previewResponse = await client.PostAsJsonAsync("/api/loans/servicer-statements/preview", request);
        previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await previewResponse.Content.ReadFromJsonAsync<ServicerStatementPreviewDto>();
        preview.Should().NotBeNull();
        preview!.ReadyToApplyRowCount.Should().Be(1);
        preview.Issues.Should().NotContain(issue => issue.Severity == "Error");

        var importResponse = await client.PostAsJsonAsync("/api/loans/servicer-statements/import", request);
        importResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var imported = await importResponse.Content.ReadFromJsonAsync<ServicerStatementImportResultDto>();
        imported.Should().NotBeNull();
        imported!.Preview.Rows.Should().ContainSingle(row => row.Status == ServicerStatementRowStatus.ReadyToApply);

        var applyResponse = await client.PostAsJsonAsync(
            $"/api/loans/servicer-statements/{imported.BatchId:D}/apply",
            new ServicerStatementApplyRequestDto(["REM-1"], ServicerStatementApplyMode.ApplyMixedPayment, "ops-user", "Reviewed servicer remittance."));
        applyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var applied = await applyResponse.Content.ReadFromJsonAsync<ServicerStatementApplyResultDto>();
        applied.Should().NotBeNull();
        applied!.AppliedRowCount.Should().Be(1);

        var servicing = await client.GetFromJsonAsync<LoanServicingStateDto>($"/api/loans/{loanId}/servicing-state");
        servicing.Should().NotBeNull();
        servicing!.Balances.PrincipalOutstanding.Should().Be(90_000m);

        var operations = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
        operations.Should().NotBeNull();
        operations!.ServicerStatements.Should().ContainSingle(row =>
            row.BatchId == imported.BatchId &&
            row.AppliedRowCount == 1 &&
            row.EvidenceRoute == $"/api/loans/servicer-statements/{imported.BatchId:D}");

        var wrongBook = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>(
            $"/api/loans/operations?ledgerBookId={Guid.NewGuid():D}");
        wrongBook!.ServicerStatements.Should().BeEmpty();

        // A transport retry with a different locator is still the same event.
        (await client.PostAsJsonAsync("/api/loans/servicer-statements/import",
            request with { RawPayload = request.RawPayload!.Replace("REM-1,", "REM-2,", StringComparison.Ordinal) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/loans/servicer-statements/preview",
            request with { SourceAccountId = "forged" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var corrected = request with
        {
            RawPayload = request.RawPayload!.Replace("10500.00,10000.00", "10600.00,10100.00", StringComparison.Ordinal)
        };
        using var rejected = await client.PostAsJsonAsync("/api/loans/servicer-statements/import", corrected);
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var correction = await rejected.Content.ReadFromJsonAsync<ServicerStatementImportResultDto>();
        correction!.Preview.Rows.Single().Identity!.Disposition.Should().Be("AppliedCorrection");
        var afterCorrection = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
        afterCorrection!.CloseBlockers.Should().ContainSingle(row =>
            row.Route == $"/api/loans/servicer-statements/reviews/{correction.ReviewId:D}");
        afterCorrection.ServicerStatements.Should().ContainSingle(row => row.AppliedRowCount == 1);

        client.DefaultRequestHeaders.Add("X-Test-Company", "another-company");
        (await client.GetAsync(imported.EvidenceRoute)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/servicer-reports/{imported.BatchId:D}/transaction-lines"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        var other = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
        other!.ServicerStatements.Should().BeEmpty();
    }

    [Fact]
    public void ServicerSourcePolicy_RechecksCompanyTenantBookAndActorForEveryRequest()
    {
        var loan = Guid.NewGuid();
        var book = Guid.NewGuid();
        var binding = new ServicerSourceBinding("tenant", "company", "provider", "external-account",
            "fund", "cash", [loan], LedgerBookId: book, AuthorizedActors: ["reviewer", "loader"],
            TrustedSubmitters: ["loader"]);
        var caller = new ServicerSourceCaller("tenant", "company", "loader", book);
        ServicerSourceCaller? current = caller;
        var policy = new ServicerSourcePolicy([binding], () => current);
        var source = policy.Resolve(null, null);
        source!.StableEventIds.Should().BeTrue();
        source.Allows(loan, "fund", "cash").Should().BeTrue();
        source.Allows(loan, "fund", "other").Should().BeFalse();
        source.Allows(Guid.NewGuid(), "fund", "cash").Should().BeFalse();
        policy.Resolve("provider", null).Should().BeNull();
        policy.Resolve("provider", "EXTERNAL-ACCOUNT").Should().BeNull();

        current = caller with { Actor = "reviewer" };
        policy.Resolve("provider", "external-account")!.StableEventIds.Should().BeFalse();
        current = caller with { Actor = "unknown" };
        policy.Resolve(null, null).Should().BeNull();
        current = caller with { LedgerBookId = Guid.NewGuid() };
        policy.Resolve(null, null).Should().BeNull();
        current = caller with { TenantId = "another-tenant" };
        policy.Resolve(null, null).Should().BeNull();
        current = caller with { EntityId = "another-entity" };
        policy.Resolve(null, null).Should().BeNull();
        current = null;
        policy.Resolve(null, null).Should().BeNull();
    }

    [Theory]
    [InlineData("/api/loans/servicer-statements/import", """{"kind":1,"Kind":0}""")]
    [InlineData("/api/loans/servicer-statements/import", """{"command":{"rows":[{"sourceEventId":"A","SourceEventID":"B"}]}}""")]
    [InlineData("/api/loans/servicer-statements/preview", """{"rows":[{"grossAmount":10,"GrossAmount":20}]}""")]
    [InlineData("/api/loans/servicer-statements/preview", """{"command":{"rows":[{"loanId":"bad-guid"}]}}""")]
    [InlineData("/api/loans/servicer-statements/28a16db3-0415-4411-8086-07a7ef647358/rows/R1/apply-outcome", """{"note":"Missing explicit outcome"}""")]
    [InlineData("/api/servicer-reports", """{"transactionLines":[{}],"positionLines":[{"loanId":"28a16db3-0415-4411-8086-07a7ef647358"}]}""")]
    [InlineData("/api/servicer-reports", """{"command":{"reportType":"Position","transactionLines":[{}]},"metadata":{"replayFlag":true}}""")]
    public async Task ServicerRoutes_RejectAmbiguousOrBypassingInputBeforeAdmission(string path, string json)
    {
        await using var app = await CreateServicerAppAsync(Guid.NewGuid());
        using var client = app.GetTestClient();
        using var body = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(path, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ServicerReports_AllowPositionOnlyAndHideEvidenceOutsideAuthorizedCompany()
    {
        var loanId = Guid.NewGuid();
        await using var app = await CreateServicerAppAsync(loanId);
        using var client = app.GetTestClient();
        var request = new CreateServicerReportBatchRequest("Northwind", "Position", "CSV", new DateOnly(2026, 4, 30),
            "position.csv", null, null, [new(loanId, 500m, null, null, null, null, null, null, null, "{}")], null);
        client.DefaultRequestHeaders.Add("X-Source-System", "spoofed-operator");
        using var result = await client.PostAsJsonAsync("/api/servicer-reports", request);
        result.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = await result.Content.ReadFromJsonAsync<ServicerReportBatchDto>();
        batch!.LoadedBy.Should().Be("integration-user");
        var path = $"/api/servicer-reports/{batch.ServicerReportBatchId:D}";
        (await client.GetAsync(path + "/position-lines")).StatusCode.Should().Be(HttpStatusCode.OK);

        client.DefaultRequestHeaders.Add("X-Test-Company", "another-company");
        (await client.PostAsJsonAsync("/api/servicer-reports", request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync(path + "/position-lines")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ServicerApply_ProductionHostRefusesProcessOnlyServicing()
    {
        var loan = BuildCreateRequest();
        await using var app = await CreateServicerAppAsync(loan.LoanId!.Value, Environments.Production);
        using var client = app.GetTestClient();
        (await client.PostAsJsonAsync("/api/loans", loan)).StatusCode.Should().Be(HttpStatusCode.Created);
        var request = CreateRemittance(loan.LoanId.Value);
        using var result = await client.PostAsJsonAsync("/api/loans/servicer-statements/import", request);
        result.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = await result.Content.ReadFromJsonAsync<ServicerStatementImportResultDto>();
        using var apply = await client.PostAsJsonAsync(batch!.EvidenceRoute + "/apply",
            new ServicerStatementApplyRequestDto(["R1"]));
        apply.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetFromJsonAsync<ServicerStatementPreviewDto>(batch.EvidenceRoute))!.ReadyToApplyRowCount.Should().Be(1);
    }

    [Fact]
    public async Task ServicerReview_RequiresAuthorizedCorroborationAndRecordsTheSessionActor()
    {
        var loan = BuildCreateRequest();
        await using var app = await CreateServicerAppAsync(loan.LoanId!.Value);
        using var client = app.GetTestClient();
        (await client.PostAsJsonAsync("/api/loans", loan)).StatusCode.Should().Be(HttpStatusCode.Created);
        client.DefaultRequestHeaders.Add("X-Test-Actor", "manual-operator");
        var request = CreateRemittance(loan.LoanId.Value) with
        {
            ImportedBy = "integration-user",
            SourceBindingId = "northwind",
            SourceAccountId = "collections"
        };

        using var result = await client.PostAsJsonAsync("/api/loans/servicer-statements/import", new { command = request });
        result.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var held = await result.Content.ReadFromJsonAsync<ServicerStatementImportResultDto>();
        held!.BatchId.Should().BeEmpty();
        held.ReviewId.Should().NotBeNull();
        held.Preview.Rows.Single().Identity!.Disposition.Should().Be("IdentityReview");
        const string queue = "/api/loans/servicer-statements/reviews";
        var path = $"{queue}/{held.ReviewId:D}";
        (await client.GetFromJsonAsync<ServicerRemittanceReviewDto[]>(queue)).Should()
            .ContainSingle(row => row.ReviewId == held.ReviewId);
        var operations = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
        operations!.CloseBlockers.Should().ContainSingle(row => row.Route == path && row.Detail.Contains("IdentityReview"));
        var review = await client.GetFromJsonAsync<ServicerRemittanceReviewDto>(path);
        var decision = new ServicerRemittanceReviewRequestDto(
            "ConfirmDistinct", review!.ExpectedVersion, "bank-receipt-42", "Verified against independent collection evidence.");

        client.DefaultRequestHeaders.Add("X-Test-Company", "another-company");
        (await client.GetFromJsonAsync<ServicerRemittanceReviewDto[]>(queue)).Should().BeEmpty();
        (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(path, decision)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        client.DefaultRequestHeaders.Remove("X-Test-Company");
        (await client.PostAsJsonAsync(path, decision with { ExpectedVersion = review.ExpectedVersion + 1 }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(path, decision with { Evidence = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(path, decision)).StatusCode.Should().Be(HttpStatusCode.OK);
        var receipt = await client.GetFromJsonAsync<ServicerRemittanceReviewDto>(path);
        receipt!.Actor.Should().Be("manual-operator");
        receipt.Decision.Should().Be("ConfirmDistinct");
        (await client.GetFromJsonAsync<ServicerRemittanceReviewDto[]>(queue)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServicerReview_ApprovedFacilityCorrectionRetainsOriginalAndReleasesCloseHold(bool revokeNumber)
    {
        var first = BuildCreateRequest();
        var second = BuildCreateRequest();
        await using var app = await CreateServicerAppAsync(first.LoanId!.Value, secondLoanId: second.LoanId!.Value);
        using var client = app.GetTestClient();
        (await client.PostAsJsonAsync("/api/loans", first)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync("/api/loans", second)).StatusCode.Should().Be(HttpStatusCode.Created);

        const string endpoint = "/api/loans/servicer-statements";
        var request = CreateRemittance(first.LoanId.Value);
        if (revokeNumber)
        {
            request = request with
            {
                RawPayload = request.RawPayload!.Replace("rowId,loanId", "rowId,servicerLoanNumber,loanId", StringComparison.Ordinal)
                    .Replace("R1,", "R1,SVC-01,", StringComparison.Ordinal)
            };
        }
        using var accepted = await client.PostAsJsonAsync(endpoint + "/import", request);
        accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        var original = await accepted.Content.ReadFromJsonAsync<ServicerStatementImportResultDto>();
        if (revokeNumber)
        {
            using var removed = await client.DeleteAsync(endpoint + "/loan-numbers?servicer=Northwind&number=SVC-01");
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
            var revoked = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
            revoked!.CloseBlockers.Should().ContainSingle(row => row.Route == original!.EvidenceRoute);
        }
        using var conflict = await client.PostAsJsonAsync(endpoint + "/import", CreateRemittance(second.LoanId.Value));
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var held = await conflict.Content.ReadFromJsonAsync<ServicerStatementImportResultDto>();
        held!.Preview.Rows.Single().Identity!.Disposition.Should().Be("AttributionConflict");
        var before = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
        before!.CloseBlockers.Should().ContainSingle(row => row.Route == original!.EvidenceRoute);

        var decision = new ServicerRemittanceReviewRequestDto("AcceptReplacement", held.ExpectedVersion!.Value,
            "correction-letter-42", "Servicer confirmed the receiving facility.");
        using var resolved = await client.PostAsJsonAsync($"{endpoint}/reviews/{held.ReviewId:D}", decision);
        resolved.StatusCode.Should().Be(HttpStatusCode.OK);
        var replacement = await resolved.Content.ReadFromJsonAsync<ServicerStatementImportResultDto>();
        replacement!.Preview.Rows.Single().LoanId.Should().Be(second.LoanId);
        replacement.Preview.AppliedRowCount.Should().Be(0);
        var originalBatch = await client.GetFromJsonAsync<ServicerStatementPreviewDto>(original!.EvidenceRoute);
        originalBatch!.Rows.Single().Identity!.Disposition.Should().Be("Superseded");
        var after = await client.GetFromJsonAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations");
        after!.CloseBlockers.Should().NotContain(row => row.Route == original.EvidenceRoute);
    }

    private static ServicerStatementImportRequestDto CreateRemittance(Guid loanId)
        => new(ServicerStatementKind.Remittance, "Northwind",
            new DateOnly(2026, 4, 30), "csv", "remittance.csv",
            "rowId,loanId,effectiveDate,grossAmount,principalAmount,currency,sourceEventId,applyMode\n" +
            $"R1,{loanId:D},2026-04-30,50,50,USD,PAY-1,ApplyPrincipalPayment",
            FundAccountId: "fund-direct-lending", CashAccountId: "cash-operating");

    private static Task<WebApplication> CreateServicerAppAsync(
        Guid loanId, string environmentName = "Development", Guid? secondLoanId = null)
        => CreateAppAsync(services =>
        {
            var binding = new ServicerSourceBinding("tenant", "company", "northwind", "collections",
                "fund-direct-lending", "cash-operating", secondLoanId.HasValue ? [loanId, secondLoanId.Value] : [loanId],
                AuthorizedActors: ["integration-user", "manual-operator"], TrustedSubmitters: ["integration-user"]);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MERIDIAN_DIRECT_LENDING_SERVICER_SOURCES"] = JsonSerializer.Serialize(new[] { binding }, JsonSerializerOptions.Web)
            }).Build();
            services.AddHttpContextAccessor();
            services.AddSingleton<IWorkstationTenantContextAccessor, HttpContextWorkstationTenantContextAccessor>();
            services.AddSingleton<IServicerSourcePolicy>(sp =>
                WorkstationServiceCollectionExtensions.CreateServicerSourcePolicy(sp, new CompositionConfiguration(configuration)));
            services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
            services.AddSingleton<IDirectLendingServicerStatementService, DirectLendingServicerStatementService>();
        }, environmentName: environmentName, configureRequest: context =>
        {
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = context.Request.Headers["X-Test-Company"].FirstOrDefault() ?? "company";
        });

    [Fact]
    public async Task DirectLendingEndpoints_PortfolioRequiresDirectLendingViewOrManagePermission()
    {
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>(),
            UserPermission.None);

        var response = await app.GetTestClient().GetAsync("/api/loans/portfolio");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task DirectLendingEndpoints_EveryMutationUsesOwnedRateLimitPolicy()
    {
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>());

        var mutationEndpoints = app.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods
                .Any(method => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)) == true)
            .ToArray();

        mutationEndpoints.Should().NotBeEmpty();
        mutationEndpoints
            .Select(endpoint => endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName)
            .Should()
            .OnlyContain(policyName => policyName == UiEndpoints.DirectLendingMutationRateLimitPolicy);
    }

    [Theory]
    [InlineData("development-enforced")]
    [InlineData("production")]
    [InlineData("production-posture")]
    [InlineData("packaged")]
    [InlineData("customer")]
    [InlineData("staging")]
    public async Task DirectLendingLimiter_ExhaustionReturnsRetryAfterWithoutApplyingRejectedCommand(string mode)
    {
        using var quiet = new Meridian.Tests.Application.Composition.ProductionEnvironmentQuietScope();
        using var bypass = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MDC_DISABLE_RATE_LIMIT", mode == "development-enforced" ? "false" : "true");
        using var packaged = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MDC_PACKAGED_BUILD", mode == "packaged" ? "true" : null);
        using var customer = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_CUSTOMER_BUILD", mode == "customer" ? "true" : null);
        var environment = mode == "production" ? Environments.Production
            : mode == "staging" ? Environments.Staging : Environments.Development;
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>();
            if (mode == "production-posture")
                services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);
        }, environmentName: environment);
        using var client = app.GetTestClient();
        Guid acceptedLoanId = default;
        for (var index = 0; index < 20; index++)
        {
            var request = BuildCreateRequest();
            acceptedLoanId = request.LoanId!.Value;
            using var accepted = await client.PostAsJsonAsync("/api/loans", request);
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var rejectedRequest = BuildCreateRequest();
        using var rejected = await client.PostAsJsonAsync("/api/loans", rejectedRequest);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        rejected.Headers.RetryAfter.Should().NotBeNull();
        rejected.Headers.RetryAfter!.Delta.Should().NotBeNull();
        rejected.Headers.RetryAfter.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero)
            .And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
        var service = app.Services.GetRequiredService<IDirectLendingService>();
        (await service.GetLoanAsync(rejectedRequest.LoanId!.Value)).Should().BeNull(
            "throttling must happen before the loan command is applied");
        using var read = await client.GetAsync($"/api/loans/{acceptedLoanId}");
        read.StatusCode.Should().Be(HttpStatusCode.OK, "mutation exhaustion must not consume the read path");

        // Login middleware authenticates the principal before the production limiter. Another
        // authenticated operator has an independent command budget on the same loopback host.
        client.DefaultRequestHeaders.Add("X-Test-Actor", "second-operator");
        using var secondOperator = await client.PostAsJsonAsync("/api/loans", rejectedRequest);
        secondOperator.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectLendingLimiter_UsesResolvedActorAcrossAddressesAndPrincipalIdentities(bool hasAuthenticatedPrincipal)
    {
        using var quiet = new Meridian.Tests.Application.Composition.ProductionEnvironmentQuietScope();
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>(),
            forceRateLimit: true,
            configureRequest: context =>
            {
                var address = context.Request.Headers["X-Test-Address"].ToString();
                context.Connection.RemoteIpAddress = IPAddress.Parse(address);
                // API-key and optional local authentication can resolve the trusted actor in
                // context.Items without authenticating a ClaimsPrincipal. The resolved actor
                // must also take precedence when a separate principal identity is present.
                context.User = new ClaimsPrincipal(hasAuthenticatedPrincipal
                    ? new ClaimsIdentity([new Claim(ClaimTypes.Name, address)], "test-session")
                    : new ClaimsIdentity());
            });
        using var client = app.GetTestClient();
        for (var index = 1; index <= 20; index++)
        {
            client.DefaultRequestHeaders.Remove("X-Test-Address");
            client.DefaultRequestHeaders.Add("X-Test-Address", $"192.0.2.{index}");
            using var accepted = await client.PostAsJsonAsync("/api/loans", BuildCreateRequest());
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        client.DefaultRequestHeaders.Remove("X-Test-Address");
        client.DefaultRequestHeaders.Add("X-Test-Address", "192.0.2.21");
        var rejectedRequest = BuildCreateRequest();
        using var rejected = await client.PostAsJsonAsync("/api/loans", rejectedRequest);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            "changing the remote address or principal must not multiply the resolved actor's budget");
        rejected.Headers.RetryAfter!.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero);
        var service = app.Services.GetRequiredService<IDirectLendingService>();
        (await service.GetLoanAsync(rejectedRequest.LoanId!.Value)).Should().BeNull();

        client.DefaultRequestHeaders.Add("X-Test-Actor", "second-operator");
        using var secondOperator = await client.PostAsJsonAsync("/api/loans", rejectedRequest);
        secondOperator.StatusCode.Should().Be(HttpStatusCode.Created,
            "distinct resolved actors behind the same address must retain independent budgets");
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    public async Task DirectLendingLimiter_ExplicitDevelopmentOverrideRetainsTestWorkflow(string environmentName)
    {
        using var quiet = new Meridian.Tests.Application.Composition.ProductionEnvironmentQuietScope();
        using var bypass = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MDC_DISABLE_RATE_LIMIT", "true");
        using var packaged = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MDC_PACKAGED_BUILD", null);
        using var customer = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MERIDIAN_CUSTOMER_BUILD", null);
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>(),
            environmentName: environmentName);
        using var client = app.GetTestClient();
        for (var index = 0; index < 21; index++)
        {
            using var accepted = await client.PostAsJsonAsync("/api/loans", BuildCreateRequest());
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        }
    }

    [Fact]
    public async Task DirectLendingLimiter_RemovingDevelopmentOverrideCannotReuseUnlimitedActorPartition()
    {
        using var quiet = new Meridian.Tests.Application.Composition.ProductionEnvironmentQuietScope();
        using var bypass = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MDC_DISABLE_RATE_LIMIT", "true");
        using var packaged = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MDC_PACKAGED_BUILD", null);
        using var customer = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MERIDIAN_CUSTOMER_BUILD", null);
        await using var app = await CreateAppAsync(
            services => services.AddSingleton<IDirectLendingService, InMemoryDirectLendingService>());
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Actor", "direct-lending-global");
        using var bypassed = await client.PostAsJsonAsync("/api/loans", BuildCreateRequest());
        bypassed.StatusCode.Should().Be(HttpStatusCode.Created);

        Environment.SetEnvironmentVariable("MDC_DISABLE_RATE_LIMIT", "false");
        for (var index = 0; index < 20; index++)
        {
            using var accepted = await client.PostAsJsonAsync("/api/loans", BuildCreateRequest());
            accepted.StatusCode.Should().Be(HttpStatusCode.Created);
        }
        using var rejected = await client.PostAsJsonAsync("/api/loans", BuildCreateRequest());
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            "an actor name must never collide with the cached unlimited development partition");
    }

    [Theory]
    [InlineData("production", false)]
    [InlineData("production-posture", false)]
    [InlineData("packaged", false)]
    [InlineData("customer", false)]
    [InlineData("staging", false)]
    [InlineData("missing-policy", false)]
    [InlineData("development", true)]
    [InlineData("Test", true)]
    public async Task GlobalApiLimiter_UsesTheSameDeploymentOverridePolicy(string mode, bool shouldBypass)
    {
        using var quiet = new Meridian.Tests.Application.Composition.ProductionEnvironmentQuietScope();
        using var bypass = new Meridian.Tests.Application.Composition.EnvironmentVariableScope("MDC_DISABLE_RATE_LIMIT", "true");
        using var packaged = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MDC_PACKAGED_BUILD", mode == "packaged" ? "true" : null);
        using var customer = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_CUSTOMER_BUILD", mode == "customer" ? "true" : null);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = mode == "production" ? Environments.Production
                : mode == "staging" ? Environments.Staging : mode == "Test" ? "Test" : Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddMeridianApiProblemDetails();
        if (mode != "missing-policy")
            builder.Services.AddMutationRateLimiter();
        // Deliberately declare posture after registering the limiter: late composition must not
        // preserve a development bypass captured earlier in startup.
        if (mode == "production-posture")
            builder.Services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);
        await using var app = builder.Build();
        app.UseMiddleware<ApiKeyRateLimitMiddleware>();
        var handled = 0;
        app.MapGet("/api/rate-probe", () =>
        {
            Interlocked.Increment(ref handled);
            return Results.Ok();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        for (var index = 0; index < 120; index++)
        {
            using var accepted = await client.GetAsync("/api/rate-probe");
            accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        using var response = await client.GetAsync("/api/rate-probe");
        response.StatusCode.Should().Be(shouldBypass ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests);
        handled.Should().Be(shouldBypass ? 121 : 120);
        if (!shouldBypass)
        {
            response.Headers.RetryAfter!.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero);
            response.Headers.GetValues("X-RateLimit-Limit").Should().Equal("120");
            response.Headers.GetValues("X-RateLimit-Remaining").Should().Equal("0");
        }
    }

    private static async Task<WebApplication> CreateAppAsync(
        Action<IServiceCollection> configureServices,
        UserPermission permissions = UserPermission.ViewDirectLending | UserPermission.ManageDirectLending,
        string environmentName = "Development",
        bool forceRateLimit = false,
        Action<HttpContext>? configureRequest = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environmentName
        });
        builder.WebHost.UseTestServer();
        configureServices(builder.Services);
        builder.Services.AddSingleton<DirectLendingOperationsReadService>();
        builder.Services.AddMutationRateLimiter(forceEnable: forceRateLimit);

        var app = builder.Build();

        // SEC-001: direct-lending routes now require ViewDirectLending/ManageDirectLending. This
        // standalone host has no LoginSessionMiddleware, so seed the manage permission directly into
        // the request context (the same context.Items injection used by the production middleware)
        // to keep these lifecycle tests exercising the handlers.
        app.Use(async (context, next) =>
        {
            var actor = context.Request.Headers["X-Test-Actor"].FirstOrDefault() ?? "integration-user";
            context.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, actor)], "test-session"));
            context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.Admin;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] =
                permissions;
            configureRequest?.Invoke(context);
            await next();
        });

        app.UseRateLimiter();
        app.MapDirectLendingEndpoints(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        await app.StartAsync();
        return app;
    }

    private static CreateLoanRequest BuildCreateRequest() =>
        new(
            LoanId: Guid.NewGuid(),
            FacilityName: "Contoso Unitranche",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Contoso Borrower LLC", Guid.NewGuid()),
            EffectiveDate: new DateOnly(2026, 3, 22),
            Terms: new DirectLendingTermsDto(
                OriginationDate: new DateOnly(2026, 3, 22),
                MaturityDate: new DateOnly(2028, 3, 22),
                CommitmentAmount: 1_000_000m,
                BaseCurrency: CurrencyCode.USD,
                RateTypeKind: RateTypeKind.Fixed,
                FixedAnnualRate: 0.08m,
                InterestIndexName: null,
                SpreadBps: null,
                FloorRate: null,
                CapRate: null,
                DayCountBasis: DayCountBasis.Act360,
                PaymentFrequency: PaymentFrequency.Quarterly,
                AmortizationType: AmortizationType.InterestOnly,
                CommitmentFeeRate: 0.03m,
                DefaultRateSpreadBps: 200m,
                PrepaymentAllowed: true,
                CovenantsJson: "{\"interestCoverage\": \">= 2.0x\"}",
                PrepaymentPenaltyRate: 0.02m));

    private static JournalEntryDto BuildJournal(
        Guid loanId,
        Guid ledgerBookId,
        JournalEntryStatus status)
    {
        var dimensionsJson = JsonSerializer.Serialize(
            new { ledgerBookId },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new JournalEntryDto(
            Guid.NewGuid(),
            loanId,
            new DateOnly(2026, 3, 24),
            new DateOnly(2026, 3, 24),
            Guid.NewGuid(),
            "loan.drawdown-booked",
            "Primary",
            "Drawdown funding",
            DateTimeOffset.UtcNow,
            status == JournalEntryStatus.Posted ? DateTimeOffset.UtcNow : null,
            status,
            [
                new JournalLineDto(Guid.NewGuid(), 1, "LoanPrincipal", 100_000m, 0m, CurrencyCode.USD, dimensionsJson),
                new JournalLineDto(Guid.NewGuid(), 2, "Cash", 0m, 100_000m, CurrencyCode.USD, dimensionsJson)
            ]);
    }
}
