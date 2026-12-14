using System.Text.Json;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Contracts.Reconciliation;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static IReadOnlyList<string> ReconciliationAssignmentOperators(
        HttpContext context, ReconciliationBreakQueueScope scope)
        => context.RequestServices.GetService<UserProfileRegistry>()?.GetCompanyOperators(
            scope.CompanyId, UserPermission.AdminMaintenance | UserPermission.ManageDirectLending | UserPermission.ModifySecurityMaster) ?? [];

    private static ReconciliationBreakQueueItem ProjectCaseCommandAvailability(
        ReconciliationBreakQueueItem item,
        HttpContext context)
    {
        var identified = TryResolveCurrentUser(context, out var actor);
        var statement = string.Equals(item.SourceType, "statement", StringComparison.OrdinalIgnoreCase);
        return item with
        {
            Measures = item.Measures?.Select(measure => measure.WithComparisonBasis(statement)).ToArray(),
            PermittedCommands = FileReconciliationBreakQueueRepository.GetPermittedCommands(
                item,
                actor,
                identified && CanMutateReconciliationBreakQueue(context),
                EndpointAuthorization.DeriveActionOriginFromPrincipal(context) == OperationsActionOriginDto.HumanOperator,
                HasGovernedWorkflowReopenPermission(context))
        };
    }

    private static async Task<IResult> ApplyReconciliationCaseworkEndpointAsync(
        string breakId,
        ReconciliationCaseworkCommand request,
        HttpContext context,
        JsonSerializerOptions jsonOptions)
    {
        if (!CanMutateReconciliationBreakQueue(context))
        {
            return EndpointHelpers.Forbidden();
        }

        if (!TryResolveReconciliationBreakQueueScope(context, out var queueScope))
        {
            return EndpointHelpers.Forbidden();
        }

        if (!string.Equals(request.BreakId, breakId, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { error = "BreakId in body must match route parameter." });
        }

        if (!TryResolveCurrentUser(context, out var currentUser))
        {
            return Results.Unauthorized();
        }

        if (request.Action == ReconciliationCaseworkAction.Assign && request.Handoff is not null &&
            !string.IsNullOrWhiteSpace(request.Assignee) &&
            !string.Equals(request.Assignee.Trim(), currentUser, StringComparison.Ordinal) &&
            !ReconciliationAssignmentOperators(context, queueScope).Contains(request.Assignee.Trim(), StringComparer.Ordinal))
        {
            return Results.BadRequest(new { error = "Select an active operator in this company or route to a team." });
        }

        var casework = context.RequestServices.GetService<IStatementReconciliationCaseworkHandoffService>();
        if (casework is null)
        {
            return Results.Problem(
                "Authoritative reconciliation casework handoff is not registered.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        // Authentication proves the executing operator. Origin and privilege are always derived
        // server-side; independent approval evidence remains an explicit retained input and is
        // normalized here before the repository validates its presence and actor separation.
        // Origin is derived from the principal, not narrowed against the body: this handler is
        // already authoritative over Actor and Source, and the origin is part of that same identity.
        // It used to hardcode HumanOperator, which stamped an API-key caller as a human and
        // satisfied the very gate that exists to stop a service credential performing a material
        // action (#2673); deriving it closes that without handing the browser the label.
        var trusted = request with
        {
            Actor = currentUser,
            Source = "workstation-reconciliation-casework",
            ActionOrigin = EndpointAuthorization.DeriveActionOriginFromPrincipal(context),
            Privileged = HasGovernedWorkflowReopenPermission(context),
            ApprovalActor = NormalizeOptional(request.ApprovalActor),
            ApprovalReference = NormalizeOptional(request.ApprovalReference)
        };
        if (ClaimsCorrection(trusted.Action) &&
            await FindAdjustmentResolutionBlockerAsync(context, queueScope, [breakId], context.RequestAborted,
                trusted.Action == ReconciliationCaseworkAction.Resolve ? trusted.ResolutionCode : null,
                checkPostingEvidence: trusted.Action is ReconciliationCaseworkAction.Resolve or ReconciliationCaseworkAction.SignOff).ConfigureAwait(false) is { } adjustmentBlocker)
        {
            return ApiProblemDetails.Conflict(context, adjustmentBlocker);
        }
        try
        {
            var transition = await casework.ApplyAsync(queueScope, trusted, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(ToReconciliationCaseworkOperationResult(transition, context), jsonOptions);
        }
        catch (StatementReconciliationCaseworkHandoffException exception)
        {
            return Results.Problem(
                detail: $"{exception.Code}: {exception.Message}",
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Statement reconciliation casework handoff failed");
        }
    }

    private static async Task<IResult> ApplyReconciliationBulkEndpointAsync(
        ReconciliationBulkCaseworkRequest request,
        HttpContext context,
        JsonSerializerOptions jsonOptions)
    {
        if (!CanMutateReconciliationBreakQueue(context))
        {
            return EndpointHelpers.Forbidden();
        }

        if (!TryResolveReconciliationBreakQueueScope(context, out var queueScope))
        {
            return EndpointHelpers.Forbidden();
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return Results.BadRequest(new { error = "Idempotency key is required." });
        }

        if (request.BreakIds is null || request.BreakIds.Count > request.MaxCaseCount)
        {
            return Results.BadRequest(new { error = $"Bulk action exceeds max case count {request.MaxCaseCount}." });
        }

        if (!TryResolveCurrentUser(context, out var currentUser))
        {
            return Results.Unauthorized();
        }

        var casework = context.RequestServices.GetService<IStatementReconciliationCaseworkHandoffService>();
        if (casework is null)
        {
            return Results.Problem(
                "Authoritative reconciliation casework handoff is not registered.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        var trusted = request with
        {
            Actor = currentUser,
            Source = "workstation-reconciliation-bulk-casework",
            // "Assign to me" names the authenticated operator, as the single-case review route does.
            Assignee = request.AssignToCurrentOperator && request.Action == ReconciliationCaseworkAction.Assign
                ? currentUser
                : request.Assignee,
            AssignToCurrentOperator = false,
            RequireReviewedPreview = !request.DryRun,
            // Derived from the principal -- see the single-case handler above (#2673).
            ActionOrigin = EndpointAuthorization.DeriveActionOriginFromPrincipal(context),
            ApprovalActor = NormalizeOptional(request.ApprovalActor),
            ApprovalReference = NormalizeOptional(request.ApprovalReference)
        };
        if (ClaimsCorrection(trusted.Action) &&
            await FindAdjustmentResolutionBlockerAsync(context, queueScope, trusted.BreakIds, context.RequestAborted,
                trusted.Action == ReconciliationCaseworkAction.Resolve ? trusted.ResolutionCode : null,
                checkPostingEvidence: trusted.Action is ReconciliationCaseworkAction.Resolve or ReconciliationCaseworkAction.SignOff).ConfigureAwait(false) is { } adjustmentBlocker)
        {
            return ApiProblemDetails.Conflict(context, adjustmentBlocker);
        }
        try
        {
            var result = await casework.ApplyBulkAsync(queueScope, trusted, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(ProjectBulkAvailability(result, context), jsonOptions);
        }
        catch (StatementReconciliationCaseworkHandoffException exception)
        {
            return Results.Problem(
                detail: $"{exception.Code}: {exception.Message}",
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Statement reconciliation bulk handoff failed");
        }
    }

    private static ReconciliationBulkCaseworkResult ProjectBulkAvailability(
        ReconciliationBulkCaseworkResult result, HttpContext context)
        => result with
        {
            Results = result.Results.Select(row => row.Item is null ? row
                : row with { Item = ProjectCaseCommandAvailability(row.Item, context) }).ToArray()
        };

    private static ReconciliationCaseworkOperationResult ToReconciliationCaseworkOperationResult(
        ReconciliationBreakQueueTransitionResult transition, HttpContext context)
        => new(
            transition.Status.ToString(),
            transition.Item is null ? null : ProjectCaseCommandAvailability(transition.Item, context),
            transition.Outcome,
            transition.Error,
            transition.ErrorCode.ToString(),
            transition.Validation?.MissingFields);

}
