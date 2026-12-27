using System.Text.Json;
using Meridian.Application.DirectLending;
using Meridian.Identity.Auth;
using Meridian.Contracts.Api;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.CashFlows;
using Meridian.Ui.Shared.Serialization;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Maps loan queries and governed direct-lending mutations with permission and rate-limit checks.
/// </summary>
public static partial class DirectLendingEndpoints
{
    public static void MapDirectLendingEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var requireViewDirectLending = EndpointAuthorization.RequireAny(
            UserPermission.ViewDirectLending,
            UserPermission.ManageDirectLending);
        var requireManageDirectLending = EndpointAuthorization.Require(UserPermission.ManageDirectLending);

        var group = app.MapGroup("/api/loans")
            .WithTags("Direct Lending")
            .AddEndpointFilter(requireViewDirectLending);
        var mutationGroup = app.MapGroup("/api/loans")
            .WithTags("Direct Lending")
            .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
            .AddEndpointFilter(requireViewDirectLending);

        // SEC-001: every loan route exposes or mutates direct-lending contracts, so the group requires
        // at least a direct-lending view permission. Mutation routes additionally require
        // ManageDirectLending below. Routes mapped directly on the app (outside this group) attach the
        // same gates explicitly.
        group.RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);
        mutationGroup.RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);
        group.MapContractualCashFlowRuns("/{subjectId:guid}/projections/contractual-runs", ContractualCashFlowSubjectKinds.Loan,
            UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, jsonOptions);
        group.MapGet("/{subjectId:guid}/projections/contractual-runs", (Guid subjectId, HttpContext context)
                => ContractualCashFlowRunEndpoints.ListRunsAsync(context, ContractualCashFlowSubjectKinds.Loan, subjectId, jsonOptions))
            .WithContractualCashFlowRunListMetadata(ContractualCashFlowSubjectKinds.Loan, UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        group.MapPost("/{loanId:guid}/facility/preview", async (Guid loanId, FacilityPreviewRequest request, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
                return ServiceUnavailable();

            var now = DateTimeOffset.UtcNow;
            var loan = await service.GetLoanAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            if (loan is null)
                return Results.NotFound();
            var history = await service.GetHistoryAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            try
            {
                var result = FacilityPreviewCalculator.Calculate(loan, history, request, now);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["facility"] = [ex.Message] });
            }
            catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or OverflowException)
            {
                return Results.BadRequest("Cannot project the supplied amounts or retained servicing evidence.");
            }
        })
        .WithName("PreviewLoanFacility")
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .Produces<FacilityPreview>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound);

        group.MapPost("/{loanId:guid}/projections/preview", async (Guid loanId, ContractualCashFlowRequest? request, HttpContext context) =>
        {
            if (request is null)
                return Results.BadRequest("A projection request is required.");
            var preview = context.RequestServices.GetService<IContractualCashFlowPreviewService>();
            if (preview is null)
                return ServiceUnavailable();
            try
            {
                var result = await preview.PreviewLoanAsync(loanId, request, context.RequestAborted).ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["projection"] = [ex.Message] });
            }
        })
        .WithName("PreviewContractualLoanCashFlows")
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .Produces<ContractualCashFlowResult>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound);

        mutationGroup.MapPost("/", async (JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<CreateLoanRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var detail = await service.CreateLoanAsync(request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(detail, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("CreateLoan")
        .Produces<LoanContractDetailDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var detail = await service.GetLoanAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return detail is null ? Results.NotFound() : Results.Json(detail, jsonOptions);
        })
        .WithName("GetLoan")
        .Produces<LoanContractDetailDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{loanId:guid}/projections/contract", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var detail = await service.GetContractProjectionAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return detail is null ? Results.NotFound() : Results.Json(detail, jsonOptions);
        })
        .WithName("GetLoanContractProjection")
        .Produces<LoanContractDetailDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{loanId:guid}/history", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var history = await service.GetHistoryAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(history, jsonOptions);
        })
        .WithName("GetLoanHistory")
        .Produces<IReadOnlyList<LoanEventLineageDto>>(StatusCodes.Status200OK);

        mutationGroup.MapPost("/{loanId:guid}/rebuild-state", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var snapshot = await service.RebuildStateFromHistoryAsync(loanId, context.RequestAborted).ConfigureAwait(false);
                return snapshot is null ? Results.NotFound() : Results.Json(snapshot, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("RebuildLoanState")
        .Produces<LoanAggregateSnapshotDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}/terms-versions", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var versions = await service.GetTermsVersionsAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(versions, jsonOptions);
        })
        .WithName("GetLoanTermsVersions")
        .Produces<IReadOnlyList<LoanTermsVersionDto>>(StatusCodes.Status200OK);

        group.MapGet("/{loanId:guid}/projections/terms-versions", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var versions = await service.GetTermsVersionProjectionsAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(versions, jsonOptions);
        })
        .WithName("GetLoanTermsVersionProjections")
        .Produces<IReadOnlyList<LoanTermsVersionDto>>(StatusCodes.Status200OK);

        mutationGroup.MapPut("/{loanId:guid}/terms", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<AmendLoanTermsRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var detail = await service.AmendTermsAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return detail is null ? Results.NotFound() : Results.Json(detail, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("AmendLoanTerms")
        .Produces<LoanContractDetailDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/activate", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ActivateLoanRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var detail = await service.ActivateLoanAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return detail is null ? Results.NotFound() : Results.Json(detail, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("ActivateLoan")
        .Produces<LoanContractDetailDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}/servicing-state", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var servicing = await service.GetServicingStateAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
        })
        .WithName("GetLoanServicingState")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{loanId:guid}/projections/servicing", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var servicing = await service.GetServicingProjectionAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
        })
        .WithName("GetLoanServicingProjection")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{loanId:guid}/projections/drawdown-lots", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var lots = await service.GetDrawdownLotProjectionsAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(lots, jsonOptions);
        })
        .WithName("GetLoanDrawdownLotProjections")
        .Produces<IReadOnlyList<DrawdownLotDto>>(StatusCodes.Status200OK);

        group.MapGet("/{loanId:guid}/projections/revisions", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var revisions = await service.GetServicingRevisionProjectionsAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(revisions, jsonOptions);
        })
        .WithName("GetLoanServicingRevisionProjections")
        .Produces<IReadOnlyList<ServicingRevisionDto>>(StatusCodes.Status200OK);

        group.MapGet("/{loanId:guid}/projections/accruals", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var accruals = await service.GetAccrualEntryProjectionsAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(accruals, jsonOptions);
        })
        .WithName("GetLoanAccrualEntryProjections")
        .Produces<IReadOnlyList<DailyAccrualEntryDto>>(StatusCodes.Status200OK);

        mutationGroup.MapPost("/{loanId:guid}/drawdowns", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<BookDrawdownRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.BookDrawdownAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("BookLoanDrawdown")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/rate-resets", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ApplyRateResetRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ApplyRateResetAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("ApplyLoanRateReset")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/payments/principal", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ApplyPrincipalPaymentRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ApplyPrincipalPaymentAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("ApplyLoanPrincipalPayment")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/accruals/daily", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<PostDailyAccrualRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var entry = await service.PostDailyAccrualAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return entry is null ? Results.NotFound() : Results.Json(entry, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("PostDailyLoanAccrual")
        .Produces<DailyAccrualEntryDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/payments", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ApplyMixedPaymentRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ApplyMixedPaymentAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        // Read-only: the same aggregate decision the payment command records, returned without recording it.
        app.MapPost(UiApiRoutes.DirectLendingPaymentPreview, async (Guid loanId, ApplyMixedPaymentRequest request, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
                return ServiceUnavailable();
            var contract = await service.GetLoanAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            var servicing = await service.GetServicingStateAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            if (contract is null || servicing is null)
                return Results.NotFound();
            var cash = await service.GetCashTransactionsAsync(loanId, context.RequestAborted).ConfigureAwait(false);
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            try
            {
                return Results.Json(LoanPaymentPreviewCalculator.Calculate(contract, servicing, cash, request,
                    DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime)), jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("PreviewLoanPayment")
        .WithTags("Direct Lending")
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending)
        .AddEndpointFilter(requireViewDirectLending)
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .Produces<LoanPaymentPreviewDto>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound);

        group.MapGet("/{loanId:guid}/cash-transactions", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetCashTransactionsAsync(loanId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        });

        group.MapGet("/{loanId:guid}/payment-allocations", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetPaymentAllocationsAsync(loanId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        });

        mutationGroup.MapPost("/{loanId:guid}/fees", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<AssessFeeRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.AssessFeeAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}/fee-balances", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetFeeBalancesAsync(loanId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        });

        group.MapGet("/operations", async (Guid? ledgerBookId, HttpContext context) =>
        {
            var operationsService = context.RequestServices.GetService<DirectLendingOperationsReadService>();
            if (operationsService is null)
            {
                return ServiceUnavailable();
            }

            return Results.Json(await operationsService.GetOperationsAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetDirectLendingOperations")
        .Produces<DirectLendingOperationsReadModelDto>(StatusCodes.Status200OK);

        mutationGroup.MapPost("/servicer-statements/preview", (JsonElement body, HttpContext context) =>
            SubmitStatementAsync(body, jsonOptions, context, previewOnly: true))
        .Produces(StatusCodes.Status403Forbidden)
        .WithName("PreviewServicerStatement")
        .Produces<ServicerStatementPreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/servicer-statements/import", (JsonElement body, HttpContext context) =>
            SubmitStatementAsync(body, jsonOptions, context, previewOnly: false))
        .Produces(StatusCodes.Status403Forbidden)
        .Produces<ServicerStatementImportResultDto>(StatusCodes.Status409Conflict)
        .WithName("ImportServicerStatement")
        .Produces<ServicerStatementImportResultDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/servicer-statements/loan-numbers", async (HttpContext context) =>
        {
            var service = ResolveServicerStatementService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.ListServicerLoanNumbersAsync(context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetServicerLoanNumbers")
        .Produces<IReadOnlyList<ServicerLoanNumberDto>>(StatusCodes.Status200OK);

        mutationGroup.MapDelete("/servicer-statements/loan-numbers", async (string? servicer, string? number, HttpContext context) =>
        {
            var service = ResolveServicerStatementService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (string.IsNullOrWhiteSpace(servicer) || string.IsNullOrWhiteSpace(number))
            {
                return Results.Problem("Both the servicer name and the servicer loan number are required.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (EndpointAuthorization.IsNonSessionPrincipal(context) || !EndpointAuthorization.TryResolveActor(context, out _))
                return ForbiddenStatement();

            try
            {
                var removed = await service.RemoveServicerLoanNumberAsync(servicer, number, context.RequestAborted).ConfigureAwait(false);
                return removed ? Results.NoContent() : Results.NotFound();
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("RemoveServicerLoanNumber")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/servicer-statements/{batchId:guid}", async (Guid batchId, HttpContext context) =>
        {
            var service = ResolveServicerStatementService(context);
            var batch = service is null ? null : await service.GetBatchAsync(batchId, context.RequestAborted).ConfigureAwait(false);
            return batch is null ? Results.NotFound() : Results.Json(batch, jsonOptions);
        })
        .WithName("GetServicerStatementBatch")
        .Produces<ServicerStatementPreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/servicer-statements/{batchId:guid}/rows", async (Guid batchId, HttpContext context) =>
        {
            var service = ResolveServicerStatementService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetRowsAsync(batchId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetServicerStatementRows")
        .Produces<IReadOnlyList<ServicerStatementRowDto>>(StatusCodes.Status200OK);

        mutationGroup.MapPost("/servicer-statements/{batchId:guid}/apply", (Guid batchId, JsonElement body, HttpContext context) =>
            RunServicerCommandAsync<ServicerStatementApplyRequestDto>(body, jsonOptions, context, async (request, metadata, actor) =>
            {
                var service = ResolveServicerStatementService(context);
                if (service is null)
                    return ServiceUnavailable();
                if (!CanDispatchServicerPayment(context))
                    return Results.Problem("Durable loan servicing is required to apply remittances on this host.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                if (request.RowIds is null || request.RowIds.Any(string.IsNullOrWhiteSpace) ||
                    request.DefaultMode is { } mode && !Enum.IsDefined(mode))
                    return Results.BadRequest("Select valid row IDs and a supported application mode.");

                var result = await service.ApplyAsync(batchId, request with { AppliedBy = actor }, metadata, context.RequestAborted)
                    .ConfigureAwait(false);
                return result.Status switch
                {
                    "NotFound" => Results.NotFound(),
                    "Forbidden" => ForbiddenStatement(),
                    "Conflict" or "ReviewRequired" => Results.Json(result, jsonOptions, statusCode: StatusCodes.Status409Conflict),
                    _ => Results.Json(result, jsonOptions)
                };
            }))
        .WithName("ApplyServicerStatementRows")
        .Produces(StatusCodes.Status503ServiceUnavailable)
        .Produces<ServicerStatementApplyResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status409Conflict)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/servicer-statements/{batchId:guid}/rows/{rowId}/apply-outcome", (
            Guid batchId, string rowId, JsonElement body, HttpContext context) =>
            RunServicerCommandAsync<ServicerStatementApplyOutcomeRequestDto>(body, jsonOptions, context, async (request, _, actor) =>
            {
                var service = ResolveServicerStatementService(context);
                if (service is null)
                    return ServiceUnavailable();
                if (string.IsNullOrWhiteSpace(request.Note))
                    return Results.BadRequest("Say what the loan's servicing history showed.");

                var batch = await service.ResolveApplyOutcomeAsync(
                    batchId, rowId, request.WasApplied, actor, request.Note, context.RequestAborted,
                    request.AttemptId, request.ExpectedVersion, request.Evidence).ConfigureAwait(false);
                return batch is null ? Results.NotFound() : Results.Json(batch, jsonOptions);
            }))
        .WithName("ResolveServicerStatementApplyOutcome")
        .Accepts<ServicerStatementApplyOutcomeRequestDto>("application/json")
        .Produces<ServicerStatementPreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/servicer-statements/reviews", async (HttpContext context) =>
        {
            var service = ResolveServicerStatementService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.ListReviewsAsync(context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("ListOpenServicerRemittanceReviews")
        .Produces<IReadOnlyList<ServicerRemittanceReviewDto>>()
        .RequireWorkstationTenantCompanyScope();

        group.MapGet("/servicer-statements/reviews/{reviewId:guid}", async (Guid reviewId, HttpContext context) =>
        {
            var service = ResolveServicerStatementService(context);
            if (service is null)
                return ServiceUnavailable();
            var review = await service.GetReviewAsync(reviewId, context.RequestAborted).ConfigureAwait(false);
            return review is null ? Results.NotFound() : Results.Json(review, jsonOptions);
        })
        .WithName("GetServicerRemittanceReview")
        .Produces<ServicerRemittanceReviewDto>()
        .Produces(StatusCodes.Status404NotFound)
        .RequireWorkstationTenantCompanyScope();

        mutationGroup.MapPost("/servicer-statements/reviews/{reviewId:guid}", (Guid reviewId, JsonElement body, HttpContext context) =>
            RunServicerCommandAsync<ServicerRemittanceReviewRequestDto>(body, jsonOptions, context, async (request, _, actor) =>
            {
                var service = ResolveServicerStatementService(context);
                if (service is null)
                    return ServiceUnavailable();
                if (string.IsNullOrWhiteSpace(request.Decision) || string.IsNullOrWhiteSpace(request.Evidence) ||
                    string.IsNullOrWhiteSpace(request.Note) || request.ExpectedVersion <= 0)
                    return Results.BadRequest("Provide a decision, current version, evidence and rationale.");

                var result = await service.ReviewAsync(reviewId, request, actor, context.RequestAborted).ConfigureAwait(false);
                return StatementResult(result, jsonOptions, StatusCodes.Status200OK);
            }))
        .WithName("ReviewServicerRemittance")
        .Accepts<ServicerRemittanceReviewRequestDto>("application/json")
        .Produces<ServicerStatementImportResultDto>()
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}/collateral", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetCollateralAsync(loanId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetLoanCollateral")
        .Produces<IReadOnlyList<CollateralDto>>(StatusCodes.Status200OK);

        mutationGroup.MapPost("/{loanId:guid}/collateral", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<AddCollateralRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.AddCollateralAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("AddLoanCollateral")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/collateral/remove", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<RemoveCollateralRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.RemoveCollateralAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("RemoveLoanCollateral")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPut("/{loanId:guid}/collateral/value", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<UpdateCollateralValueRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.UpdateCollateralValueAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("UpdateLoanCollateralValue")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/status-transitions", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<TransitionLoanStatusRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.TransitionLoanStatusAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("TransitionLoanStatus")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/pik", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<TogglePikRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.TogglePikAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("ToggleLoanPik")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        // PIK capitalization and floating-rate reset scheduling
        // (docs/engineering/blueprints/direct-lending-pik-capitalization-and-rate-resets.md).
        mutationGroup.MapPost("/index-fixings", async (JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<RecordIndexFixingRequest>(body, jsonOptions, context, out var request, out _, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var fixing = await service.RecordIndexFixingAsync(request!, context.RequestAborted).ConfigureAwait(false);
                return fixing is null ? Results.NotFound() : Results.Json(fixing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("RecordDirectLendingIndexFixing")
        .Produces<DirectLendingIndexFixingDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/index-fixings", async (string? index, DateOnly? from, DateOnly? to, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var fixings = await service.GetIndexFixingsAsync(index, from, to, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(fixings, jsonOptions);
        })
        .WithName("GetDirectLendingIndexFixings")
        .Produces<IReadOnlyList<DirectLendingIndexFixingDto>>(StatusCodes.Status200OK);

        mutationGroup.MapPost("/{loanId:guid}/rate-resets/scheduled", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ApplyScheduledRateResetRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ApplyScheduledRateResetAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("ApplyScheduledLoanRateReset")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status422UnprocessableEntity)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/pik/capitalizations", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<CapitalizePikRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.CapitalizePikAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("CapitalizeLoanPik")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}/schedules/servicing", async (Guid loanId, DateOnly? from, DateOnly? to, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var start = from ?? DateOnly.FromDateTime(DateTime.UtcNow);
            var end = to ?? start.AddYears(1);
            try
            {
                var preview = await service.GetServicingSchedulePreviewAsync(loanId, start, end, context.RequestAborted).ConfigureAwait(false);
                return preview is null ? Results.NotFound() : Results.Json(preview, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["window"] = [ex.Message] });
            }
        })
        .WithName("GetLoanServicingSchedulePreview")
        .Produces<LoanServicingSchedulePreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        mutationGroup.MapPost("/{loanId:guid}/restructures", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<RestructureLoanRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var contract = await service.RestructureLoanAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return contract is null ? Results.NotFound() : Results.Json(contract, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("RestructureLoan")
        .Produces<LoanContractDetailDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/amortization/discount-premium", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<AmortizeDiscountPremiumRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.AmortizeDiscountPremiumAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("AmortizeLoanDiscountPremium")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/writeoffs", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ApplyWriteOffRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ApplyWriteOffAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        // PRD-115 increment 7: governed like the other direct-lending mutations (permission, rate
        // limit, fund-scoped tenancy, command-id idempotency).
        mutationGroup.MapPost("/{loanId:guid}/unapplied-cash/apply", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ApplyUnappliedCashRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ApplyUnappliedCashAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("ApplyLoanUnappliedCash")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        // PRD-115 increment 7: governed like the other direct-lending mutations (permission, rate
        // limit, fund-scoped tenancy, command-id idempotency).
        mutationGroup.MapPost("/{loanId:guid}/unapplied-cash/refund", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<RefundUnappliedCashRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.RefundUnappliedCashAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("RefundLoanUnappliedCash")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/prepayment-penalties", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ChargePrepaymentPenaltyRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ChargePrepaymentPenaltyAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .WithName("ChargeLoanPrepaymentPenalty")
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/prepayment-penalty", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            if (!TryBindCommand<ChargePrepaymentPenaltyRequest>(body, jsonOptions, context, out var request, out var metadata, out var error))
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var servicing = await service.ChargePrepaymentPenaltyAsync(loanId, request!, metadata, context.RequestAborted).ConfigureAwait(false);
                return servicing is null ? Results.NotFound() : Results.Json(servicing, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .Produces<LoanServicingStateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound)
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/projections", async (Guid loanId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var metadata = MergeMetadata(null, context);
            if (metadata.CommandId is null || metadata.CommandId == Guid.Empty)
                return Results.Problem("A non-empty X-Command-Id UUID is required for a retryable projection command.", statusCode: StatusCodes.Status400BadRequest);

            // ADR-014: Use source-generated context to eliminate reflection overhead.
            var request = JsonSerializer.Deserialize(body.GetRawText(), DirectLendingJsonContext.Default.RequestProjectionRunRequest);
            try
            {
                var projection = await service.RequestProjectionAsync(loanId, request?.ProjectionAsOf, context.RequestAborted, metadata).ConfigureAwait(false);
                return Results.Json(projection, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}/projections", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetProjectionsAsync(loanId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        });

        app.MapGet("/api/projections/{projectionRunId:guid}/flows", async (Guid projectionRunId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetProjectedCashFlowsAsync(projectionRunId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        group.MapGet("/{loanId:guid}/journals", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetJournalsAsync(loanId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        });

        app.MapPost("/api/journals/{journalEntryId:guid}/post", async (Guid journalEntryId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var entry = await service.PostJournalAsync(journalEntryId, context.RequestAborted).ConfigureAwait(false);
                return entry is null ? Results.NotFound() : Results.Json(entry, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .RequirePermission(UserPermission.ManageDirectLending);

        mutationGroup.MapPost("/{loanId:guid}/reconcile", async (Guid loanId, ReconcileLoanRequest? request, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var metadata = MergeMetadata(null, context);
            if (metadata.CommandId is null || metadata.CommandId == Guid.Empty)
                return Results.Problem("A non-empty X-Command-Id UUID is required for a retryable reconciliation command.", statusCode: StatusCodes.Status400BadRequest);

            try
            {
                var run = request is null
                    ? await service.ReconcileAsync(loanId, context.RequestAborted, metadata).ConfigureAwait(false)
                    : await service.ReconcileAsync(loanId, request, context.RequestAborted, metadata).ConfigureAwait(false);
                return run is null ? Results.NotFound() : Results.Json(run, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequirePermission(UserPermission.ManageDirectLending);

        // Read-only: composes retained projection runs, receipts and the latest reconciliation run. It never
        // requests a projection, reconciles, opens a case or posts, so it needs only the view permission.
        app.MapGet(UiApiRoutes.DirectLendingObligations, async (Guid loanId, DateOnly? asOf, int? horizonDays, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
                return ServiceUnavailable();
            var horizon = horizonDays ?? LoanObligationFulfillmentReader.DefaultHorizonDays;
            if (horizon is < 0 or > DirectLendingServicingScheduleSupport.MaxPreviewDays)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["horizonDays"] = ["The horizon must be between 0 and 3660 calendar days."] });
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var now = clock.GetUtcNow();
            var view = await LoanObligationFulfillmentReader.ReadAsync(service, loanId,
                asOf ?? DateOnly.FromDateTime(now.UtcDateTime), horizon, now, context.RequestAborted).ConfigureAwait(false);
            return view is null ? Results.NotFound() : Results.Json(view, jsonOptions);
        })
        .WithName("GetDirectLendingObligations")
        .WithTags("Direct Lending")
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending)
        .AddEndpointFilter(requireViewDirectLending)
        .Produces<LoanObligationFulfillmentDto>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound);

        // Read-only: the same per-loan obligation views placed on one dated list across the book. A loan that
        // cannot be read is listed as such rather than counted as zero.
        app.MapGet(UiApiRoutes.DirectLendingObligationAgenda, async (DateOnly? asOf, int? horizonDays, int? dueSoonDays, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
                return ServiceUnavailable();
            var horizon = horizonDays ?? LoanObligationFulfillmentReader.DefaultHorizonDays;
            var dueSoon = dueSoonDays ?? LoanObligationAgendaReader.DefaultDueSoonDays;
            var errors = new Dictionary<string, string[]>();
            if (horizon is < 0 or > DirectLendingServicingScheduleSupport.MaxPreviewDays)
                errors["horizonDays"] = ["The horizon must be between 0 and 3660 calendar days."];
            if (dueSoon is < 0 or > LoanObligationAgendaReader.MaxDueSoonDays)
                errors["dueSoonDays"] = [$"The due-soon window must be between 0 and {LoanObligationAgendaReader.MaxDueSoonDays} calendar days."];
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var now = clock.GetUtcNow();
            var agenda = await LoanObligationAgendaReader.ReadAsync(service,
                asOf ?? DateOnly.FromDateTime(now.UtcDateTime), horizon, dueSoon, now, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(agenda, jsonOptions);
        })
        .WithName("GetDirectLendingObligationAgenda")
        .WithTags("Direct Lending")
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending)
        .AddEndpointFilter(requireViewDirectLending)
        .Produces<LoanObligationAgendaDto>().Produces(StatusCodes.Status400BadRequest);
        MapLoanSecurityDriftEndpoint(app, requireViewDirectLending, jsonOptions);

        group.MapGet("/{loanId:guid}/reconciliation-runs", async (Guid loanId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetReconciliationRunsAsync(loanId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        });

        app.MapGet("/api/reconciliation/{runId:guid}/results", async (Guid runId, HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetReconciliationResultsAsync(runId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        app.MapGet("/api/reconciliation/exceptions", async (HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetReconciliationExceptionsAsync(context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        app.MapPost("/api/reconciliation/exceptions/{exceptionId:guid}/resolve", async (Guid exceptionId, JsonElement body, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            // ADR-014: Use source-generated context to eliminate reflection overhead.
            var request = JsonSerializer.Deserialize(body.GetRawText(), DirectLendingJsonContext.Default.ResolveReconciliationExceptionRequest);
            if (request is null)
            {
                return Results.Problem("Resolution request body is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            // The resolution names the signed-in operator, not a name supplied in the request.
            if (EndpointAuthorization.TryResolveActor(context, out var actor))
                request = request with { AssignedTo = actor };

            try
            {
                var result = await service.ResolveReconciliationExceptionAsync(exceptionId, request, context.RequestAborted).ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .RequirePermission(UserPermission.ManageDirectLending);

        app.MapPost("/api/servicer-reports", (JsonElement body, HttpContext context) =>
            RunServicerCommandAsync<CreateServicerReportBatchRequest>(body, jsonOptions, context, async (request, metadata, _) =>
            {
                var service = ResolveService(context);
                if (service is null)
                    return ServiceUnavailable();
                if (request.TransactionLines is { Count: > 0 } || request.PositionLines is not { Count: > 0 } ||
                    request.PositionLines.Any(line => line is null || line.LoanId == Guid.Empty) ||
                    string.Equals(request.ReportType?.Trim(), "Mixed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(request.ReportType?.Trim(), "Remittance", StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest("Submit remittances separately through the servicer statement import route.");
                if (!CanAccessPositions(context, request.PositionLines.Select(line => line.LoanId)))
                    return ForbiddenStatement();

                var batch = await service.CreateServicerReportBatchAsync(request, metadata, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(batch, jsonOptions, statusCode: StatusCodes.Status201Created);
            }))
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .RequirePermission(UserPermission.ManageDirectLending);

        app.MapGet("/api/servicer-reports/{batchId:guid}", async (Guid batchId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null || !await CanReadReportAsync(context, service, batchId).ConfigureAwait(false))
                return Results.NotFound();
            var batch = await service.GetServicerReportBatchAsync(batchId, context.RequestAborted).ConfigureAwait(false);
            return batch is null ? Results.NotFound() : Results.Json(batch, jsonOptions);
        })
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        app.MapGet("/api/servicer-reports/{batchId:guid}/position-lines", async (Guid batchId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null || !await CanReadReportAsync(context, service, batchId).ConfigureAwait(false))
                return Results.NotFound();
            return Results.Json(await service.GetServicerPositionLinesAsync(batchId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        app.MapGet("/api/servicer-reports/{batchId:guid}/transaction-lines", async (Guid batchId, HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null || !await CanReadReportAsync(context, service, batchId).ConfigureAwait(false))
                return Results.NotFound();
            return Results.Json(await service.GetServicerTransactionLinesAsync(batchId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        app.MapGet("/api/loans/rebuild-checkpoints", async (HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetRebuildCheckpointsAsync(context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        app.MapGet(UiApiRoutes.DirectLendingPortfolioSummary, async (HttpContext context) =>
        {
            var service = ResolveService(context);
            return service is null
                ? ServiceUnavailable()
                : Results.Json(await service.GetPortfolioSummaryAsync(context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetPortfolioSummary")
        .Produces<LoanPortfolioSummaryDto>(StatusCodes.Status200OK)
        .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending);

        app.MapPost("/api/loans/rebuild-all", async (HttpContext context) =>
        {
            var service = ResolveService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var snapshots = await service.RebuildAllAsync(context.RequestAborted).ConfigureAwait(false);
                return Results.Json(snapshots, jsonOptions);
            }
            catch (DirectLendingCommandException ex)
            {
                return ToProblem(ex);
            }
        })
        .AddEndpointFilter(requireManageDirectLending)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.DirectLendingMutationRateLimitPolicy)
        .RequirePermission(UserPermission.ManageDirectLending);
    }

    private static IDirectLendingService? ResolveService(HttpContext context) =>
        context.RequestServices.GetService<IDirectLendingService>();

    private static IDirectLendingServicerStatementService? ResolveServicerStatementService(HttpContext context) =>
        context.RequestServices.GetService<IDirectLendingServicerStatementService>();

    private static IResult ServiceUnavailable() =>
        Results.Problem("Direct lending service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

    private static IResult ToProblem(DirectLendingCommandException exception)
        => Results.Problem(exception.Message, statusCode: exception.Error.Code switch
        {
            DirectLendingErrorCode.NotFound => StatusCodes.Status404NotFound,
            DirectLendingErrorCode.ConcurrencyConflict or DirectLendingErrorCode.Conflict => StatusCodes.Status409Conflict,
            DirectLendingErrorCode.FixingMissing or DirectLendingErrorCode.NegativeInterestUnsupported
                or DirectLendingErrorCode.SecurityCurrencyMismatch => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status400BadRequest
        });

    private static bool TryBindCommand<TCommand>(
        JsonElement body,
        JsonSerializerOptions jsonOptions,
        HttpContext context,
        out TCommand? command,
        out DirectLendingCommandMetadataDto metadata,
        out string? error)
    {
        error = null;

        // ADR-014 note: DirectLendingCommandEnvelope<TCommand> and TCommand are open-generic type
        // parameters resolved at runtime. System.Text.Json source generators require concrete types
        // known at compile time and cannot generate metadata for open generics. Reflection-based
        // deserialization is therefore unavoidable here and is accepted as a documented exception.
        var envelope = JsonSerializer.Deserialize<DirectLendingCommandEnvelope<TCommand>>(body.GetRawText(), jsonOptions);
        if (envelope is not null && envelope.Command is not null)
        {
            command = envelope.Command;
            metadata = MergeMetadata(envelope.Metadata, context);
            return true;
        }

        // ADR-014 note: Same open-generic constraint applies here — TCommand is not statically known.
        command = JsonSerializer.Deserialize<TCommand>(body.GetRawText(), jsonOptions);
        if (command is null)
        {
            metadata = MergeMetadata(metadata: null, context);
            error = $"Request body could not be deserialized as {typeof(TCommand).Name} or DirectLendingCommandEnvelope<{typeof(TCommand).Name}>.";
            return false;
        }

        metadata = MergeMetadata(metadata: null, context);
        return true;
    }

    private static DirectLendingCommandMetadataDto MergeMetadata(DirectLendingCommandMetadataDto? metadata, HttpContext context)
        => new(
            CommandId: metadata?.CommandId ?? TryParseGuidHeader(context, "X-Command-Id"),
            CorrelationId: metadata?.CorrelationId ?? TryParseGuidHeader(context, "X-Correlation-Id"),
            CausationId: metadata?.CausationId ?? TryParseGuidHeader(context, "X-Causation-Id"),
            SourceSystem: metadata?.SourceSystem ?? context.Request.Headers["X-Source-System"].ToString(),
            ReplayFlag: false);

    private static Guid? TryParseGuidHeader(HttpContext context, string headerName)
        => Guid.TryParse(context.Request.Headers[headerName].ToString(), out var value) ? value : null;
}
