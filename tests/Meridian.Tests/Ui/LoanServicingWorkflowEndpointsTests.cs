using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.Api;
using Meridian.Contracts.DirectLending;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>
/// The loan servicing journey the browser loan book drives, over HTTP: set up, activate, draw, accrue,
/// review and record a payment, reconcile, and explain a difference.
/// </summary>
[Collection("Sequential")]
public sealed class LoanServicingWorkflowEndpointsTests
{
    private static readonly DateOnly Start = new(2026, 3, 22);

    [Fact]
    public async Task Servicing_FromSetupToExplainedDifference_RecordsWhatWasReviewed()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var loanId = await CreateActiveLoanAsync(client);
        (await PostAsync(client, $"/api/loans/{loanId}/drawdowns", new BookDrawdownRequest(200_000m, Start, Start, "draw-1"))).EnsureSuccessStatusCode();
        (await PostAsync(client, $"/api/loans/{loanId}/accruals/daily", new PostDailyAccrualRequest(Start.AddDays(1)))).EnsureSuccessStatusCode();

        var payment = new ApplyMixedPaymentRequest(5_000m, Start.AddDays(2), null, "wire-1");
        var preview = await ReadAsync<LoanPaymentPreviewDto>(await client.PostAsJsonAsync($"/api/loans/{loanId}/payments/preview", payment));
        preview.BalancesBefore.PrincipalOutstanding.Should().Be(200_000m);
        preview.Resolution.Breakdown.ToInterest.Should().Be(44.44m);
        preview.Warnings.Should().BeEmpty();
        (await client.GetFromJsonAsync<List<CashTransactionDto>>($"/api/loans/{loanId}/cash-transactions"))
            .Should().NotContain(item => item.TransactionType == "MixedPayment", "a preview records nothing");

        var recorded = await ReadAsync<LoanServicingStateDto>(await PostAsync(client, $"/api/loans/{loanId}/payments", payment));
        recorded.Balances.Should().Be(preview.BalancesAfter, "the preview uses the payment command's decision");
        recorded.AvailableToDraw.Should().Be(preview.AvailableToDrawAfter);
        var allocations = await client.GetFromJsonAsync<List<PaymentAllocationDto>>($"/api/loans/{loanId}/payment-allocations");
        allocations!.Sum(item => item.AllocatedAmount).Should().Be(5_000m, "allocations account for all of the cash");

        var repeated = await ReadAsync<LoanPaymentPreviewDto>(await client.PostAsJsonAsync($"/api/loans/{loanId}/payments/preview", payment));
        repeated.Warnings.Should().ContainSingle(item => item.Code == LoanPaymentPreviewWarningCodes.ReferenceAlreadyRecorded);

        client.DefaultRequestHeaders.Add("X-Command-Id", Guid.NewGuid().ToString());
        var run = await ReadAsync<ReconciliationRunDto>(await client.PostAsJsonAsync($"/api/loans/{loanId}/reconcile", new ReconcileLoanRequest(0m, 0)));
        var results = await client.GetFromJsonAsync<List<ReconciliationResultDto>>($"/api/reconciliation/{run.ReconciliationRunId}/results");
        var exceptions = await client.GetFromJsonAsync<List<ReconciliationExceptionDto>>("/api/reconciliation/exceptions");
        var exception = exceptions!.First(item => results!.Any(result => result.ReconciliationResultId == item.ReconciliationResultId));
        var route = $"/api/reconciliation/exceptions/{exception.ExceptionId}/resolve";

        (await client.PostAsJsonAsync(route, new ResolveReconciliationExceptionRequest(" ", ""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var resolution = new ResolveReconciliationExceptionRequest("Early voluntary payment", "someone-else");
        var resolved = await ReadAsync<ReconciliationExceptionDto>(await client.PostAsJsonAsync(route, resolution));
        resolved.AssignedTo.Should().Be("loan-operator", "the signed-in operator is recorded, not a supplied name");
        (await ReadAsync<ReconciliationExceptionDto>(await client.PostAsJsonAsync(route, resolution))).Should().Be(resolved, "a repeat returns the retained resolution");
        (await client.PostAsJsonAsync(route, resolution with { ResolutionNote = "Different reason" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Activate_IsRefusedOnceServicing_ButARetryReturnsTheOriginal()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var commandId = Guid.NewGuid();
        var loanId = await CreateActiveLoanAsync(client, commandId);

        var retry = await PostAsync(client, $"/api/loans/{loanId}/activate", new ActivateLoanRequest(Start), commandId);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        var second = await PostAsync(client, $"/api/loans/{loanId}/activate", new ActivateLoanRequest(Start.AddDays(30)));
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetFromJsonAsync<LoanContractDetailDto>($"/api/loans/{loanId}"))!.ActivationDate.Should().Be(Start);
    }

    [Fact]
    public async Task PaymentPreview_ReportsExcessAndReviewConditions_AndRefusesInvalidInput()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var loanId = await CreateActiveLoanAsync(client);
        (await PostAsync(client, $"/api/loans/{loanId}/drawdowns", new BookDrawdownRequest(1_000m, Start, Start, null))).EnsureSuccessStatusCode();
        var route = $"/api/loans/{loanId}/payments/preview";

        var excess = await ReadAsync<LoanPaymentPreviewDto>(await client.PostAsJsonAsync(route, new ApplyMixedPaymentRequest(1_500m, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)), null, null)));
        excess.Resolution.UnappliedAmount.Should().Be(500m);
        excess.BalancesAfter.UnappliedCash.Should().Be(500m);
        excess.Warnings.Should().ContainSingle(item => item.Code == LoanPaymentPreviewWarningCodes.FutureDated);

        (await client.PostAsJsonAsync(route, new ApplyMixedPaymentRequest(0m, Start, null, null))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(route, new ApplyMixedPaymentRequest(1.001m, Start, null, null))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"/api/loans/{Guid.NewGuid()}/payments/preview", new ApplyMixedPaymentRequest(1m, Start, null, null))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Adjustments_ApplyServerRules_AndKeepEachRefusalReadable()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var draft = BuildLoan();
        (await PostAsync(client, "/api/loans", draft)).EnsureSuccessStatusCode();
        (await PostAsync(client, $"/api/loans/{draft.LoanId}/status-transitions", new TransitionLoanStatusRequest(LoanStatus.Active, "skip activation", Start)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "only activation sets the activation date");

        var route = $"/api/loans/{await CreateActiveLoanAsync(client)}";
        (await PostAsync(client, $"{route}/drawdowns", new BookDrawdownRequest(1_000m, Start, Start, null))).EnsureSuccessStatusCode();
        (await ReadAsync<LoanServicingStateDto>(await PostAsync(client, $"{route}/fees", new AssessFeeRequest("Late fee", 25m, Start, null)))).Balances.FeesAccruedUnpaid.Should().Be(25m);
        (await PostAsync(client, $"{route}/collateral", new AddCollateralRequest(CollateralType.Equipment, " ", 10m, CurrencyCode.USD, Start))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var secured = await ReadAsync<LoanServicingStateDto>(await PostAsync(client, $"{route}/collateral", new AddCollateralRequest(CollateralType.Equipment, "Press", 500m, CurrencyCode.USD, Start)));
        var revaluation = await client.PutAsJsonAsync($"{route}/collateral/value", new UpdateCollateralValueRequest(secured.Collateral!.Single().CollateralId, -1m, Start));
        revaluation.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        async Task<HttpStatusCode> TransitionAsync(LoanStatus status, string reason = "review")
            => (await PostAsync(client, $"{route}/status-transitions", new TransitionLoanStatusRequest(status, reason, Start))).StatusCode;
        (await TransitionAsync(LoanStatus.Closed)).Should().Be(HttpStatusCode.Conflict, "principal is outstanding");
        (await TransitionAsync(LoanStatus.Draft)).Should().Be(HttpStatusCode.Conflict);
        (await TransitionAsync(LoanStatus.Active)).Should().Be(HttpStatusCode.Conflict, "the loan is already active");
        (await TransitionAsync(LoanStatus.Workout, " ")).Should().Be(HttpStatusCode.BadRequest);
        (await TransitionAsync(LoanStatus.Workout)).Should().Be(HttpStatusCode.OK);

        (await PostAsync(client, $"{route}/payments", new ApplyMixedPaymentRequest(1_025m, Start, null, "payoff"))).EnsureSuccessStatusCode();
        (await TransitionAsync(LoanStatus.Closed)).Should().Be(HttpStatusCode.OK, "nothing is owed");
    }

    [Fact]
    public async Task Restructure_RefusesTermsReadBeforeSomeoneElseChangedThem()
    {
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();
        var route = $"/api/loans/{await CreateActiveLoanAsync(client)}";
        var read = (await client.GetFromJsonAsync<LoanContractDetailDto>(route))!;
        var mine = new RestructureLoanRequest(RestructuringType.MaturityExtension, "extend", Start, read.CurrentTerms with { MaturityDate = read.CurrentTerms.MaturityDate.AddYears(1) })
        { ExpectedTermsVersion = read.CurrentTermsVersion };

        (await PostAsync(client, $"{route}/restructures", mine with { Reason = "first" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PostAsync(client, $"{route}/restructures", mine)).StatusCode.Should().Be(HttpStatusCode.Conflict, "the terms it was based on have been replaced");
        (await PostAsync(client, $"{route}/restructures", mine with { ExpectedTermsVersion = read.CurrentTermsVersion + 1 })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(5, 0, "PIK interest")]
    [InlineData(0, 5, "prepaid interest")]
    [InlineData(0, 0, null)]
    public void Closing_CountsDeferredPikAndPrepaidInterest(int deferredPik, int prepaid, string? refusal)
    {
        var state = new LoanServicingStateDto(Guid.NewGuid(), LoanStatus.Active, 0m, 0m, 0m,
            new OutstandingBalancesDto(0m, 0m, 0m, 0m, 0m) { PrepaidInterest = prepaid }, [], null, null, null, 1, [], [], PikInterestAccruedUnpaid: deferredPik);
        var error = DirectLendingServiceSupport.ValidateStatusTransition(LoanStatus.Active, state, new TransitionLoanStatusRequest(LoanStatus.Closed, "paid off", Start));
        if (refusal is null)
            error.Should().BeNull();
        else
            error!.Message.Should().Contain(refusal);
    }

    [Fact]
    public async Task ViewPermission_AllowsThePreviewButNoCommand()
    {
        var service = new InMemoryDirectLendingService();
        var loan = await service.CreateLoanAsync(BuildLoan());
        await using var app = await CreateAppAsync(service, UserPermission.ViewDirectLending);
        using var client = app.GetTestClient();
        var payment = new ApplyMixedPaymentRequest(10m, Start, null, null);

        (await client.PostAsJsonAsync($"/api/loans/{loan.LoanId}/payments/preview", payment)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PostAsync(client, "/api/loans", BuildLoan())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(client, $"/api/loans/{loan.LoanId}/activate", new ActivateLoanRequest(Start))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(client, $"/api/loans/{loan.LoanId}/payments", payment)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync($"/api/journals/{Guid.NewGuid()}/post", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await service.GetHistoryAsync(loan.LoanId)).Should().ContainSingle();
    }

    /// <summary>
    /// The browser takes these paths from <see cref="UiApiRoutes"/> while the host maps most of them from
    /// group-relative literals, so a renamed route would otherwise break the screen without a failing build.
    /// </summary>
    [Fact]
    public async Task ServicingRouteConstants_AreAllMapped()
    {
        await using var app = await CreateAppAsync();
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Select(endpoint => "/" + endpoint.RoutePattern.RawText!.Trim('/')).ToHashSet(StringComparer.Ordinal);
        string[] names =
        [
            nameof(UiApiRoutes.DirectLendingLoans), nameof(UiApiRoutes.DirectLendingLoanById), nameof(UiApiRoutes.DirectLendingActivate),
            nameof(UiApiRoutes.DirectLendingServicingState), nameof(UiApiRoutes.DirectLendingDrawdowns), nameof(UiApiRoutes.DirectLendingDailyAccruals),
            nameof(UiApiRoutes.DirectLendingPayments), nameof(UiApiRoutes.DirectLendingPaymentPreview), nameof(UiApiRoutes.DirectLendingCashTransactions),
            nameof(UiApiRoutes.DirectLendingPaymentAllocations), nameof(UiApiRoutes.DirectLendingJournals), nameof(UiApiRoutes.DirectLendingJournalPost),
            nameof(UiApiRoutes.DirectLendingFees), nameof(UiApiRoutes.DirectLendingWriteOffs), nameof(UiApiRoutes.DirectLendingStatusTransitions),
            nameof(UiApiRoutes.DirectLendingRestructures), nameof(UiApiRoutes.DirectLendingPik), nameof(UiApiRoutes.DirectLendingCollateral),
            nameof(UiApiRoutes.DirectLendingCollateralValue), nameof(UiApiRoutes.DirectLendingCollateralRemove),
            nameof(UiApiRoutes.DirectLendingUnappliedCashApply), nameof(UiApiRoutes.DirectLendingUnappliedCashRefund),
            nameof(UiApiRoutes.DirectLendingProjections), nameof(UiApiRoutes.DirectLendingReconcile), nameof(UiApiRoutes.DirectLendingReconciliationRuns), nameof(UiApiRoutes.DirectLendingReconciliationResults),
            nameof(UiApiRoutes.DirectLendingReconciliationExceptions), nameof(UiApiRoutes.DirectLendingReconciliationExceptionResolve)
        ];
        names.Select(name => (string)typeof(UiApiRoutes).GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue()!)
            .Should().OnlyContain(route => mapped.Contains(route));
    }

    private static async Task<Guid> CreateActiveLoanAsync(HttpClient client, Guid? activationCommandId = null)
    {
        var request = BuildLoan();
        (await PostAsync(client, "/api/loans", request)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await PostAsync(client, $"/api/loans/{request.LoanId}/activate", new ActivateLoanRequest(Start), activationCommandId)).EnsureSuccessStatusCode();
        return request.LoanId!.Value;
    }

    /// <summary>Sends the metadata envelope the browser sends.</summary>
    private static Task<HttpResponseMessage> PostAsync<T>(HttpClient client, string route, T command, Guid? commandId = null)
        => client.PostAsJsonAsync(route, new DirectLendingCommandEnvelope<T>(command,
            new DirectLendingCommandMetadataDto(commandId ?? Guid.NewGuid(), null, null, "meridian.workstation", false)));

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static CreateLoanRequest BuildLoan() => new(
        Guid.NewGuid(), "Synthetic Senior Facility", new BorrowerInfoDto(Guid.NewGuid(), "Synthetic Borrower", null), Start,
        new DirectLendingTermsDto(Start, Start.AddYears(3), 1_000_000m, CurrencyCode.USD, RateTypeKind.Fixed, 0.08m, null, null, null, null,
            DayCountBasis.Act360, PaymentFrequency.Quarterly, AmortizationType.Bullet, null, null, true, null));

    private static async Task<WebApplication> CreateAppAsync(
        InMemoryDirectLendingService? service = null,
        UserPermission permissions = UserPermission.ViewDirectLending | UserPermission.ManageDirectLending)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IDirectLendingService>(service ?? new InMemoryDirectLendingService());
        builder.Services.AddSingleton<DirectLendingOperationsReadService>();
        builder.Services.AddMutationRateLimiter(forceEnable: false);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "loan-operator";
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "loan-operator")], "test-session"));
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.UseRateLimiter();
        app.MapDirectLendingEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
