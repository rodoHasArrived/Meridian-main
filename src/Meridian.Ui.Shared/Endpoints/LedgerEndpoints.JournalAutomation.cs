using Meridian.Identity.Auth;
using System.Globalization;
using System.Text.Json;
using Meridian.Application.Accounting;
using Meridian.Contracts.Api;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// Maps the automated journal-intake routes (daily valuation, corporate-action dividends,
    /// fee-schedule accruals, capital-call issuance and funding, and period-close closing
    /// entries) that project source evidence or closed-period trial balances into governed
    /// manual journal workbench drafts.
    /// </summary>
    private static void MapJournalAutomationEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        MapRecurringJournalEndpoints(app, jsonOptions);
        app.MapGet(UiApiRoutes.LedgerJournalAutomationMonthlySchedules, async (HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var store = context.RequestServices.GetService<IAutomatedJournalScheduleStore>();
            if (store is null)
            {
                return ServiceUnavailable();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var scheduleId = context.Request.Query["scheduleId"].ToString();
            var schedules = (await store.ListAsync(context.RequestAborted).ConfigureAwait(false))
                .Where(item => string.IsNullOrWhiteSpace(scheduleId) || string.Equals(
                    item.ScheduleId,
                    scheduleId.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                .Where(item => string.Equals(
                    item.TenantId,
                    tenantContext.TenantId,
                    StringComparison.OrdinalIgnoreCase))
                .Where(item => string.Equals(
                    item.CompanyId,
                    tenantContext.CompanyId,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Results.Json(schedules, jsonOptions);
        })
        .WithName("ListLedgerJournalAutomationMonthlySchedules").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<IReadOnlyList<AutomatedJournalScheduleWorkItem>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationMonthlySchedules, async (AutomatedJournalScheduleWorkItem request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            // Source-linked reversals require the dedicated accountant permission and exact
            // retained book ownership checks. The generic monthly route cannot grant that authority.
            if (request.Kind == AutomatedJournalScheduleKind.PeriodEndMarkReversal || request.PeriodAdjustment is not null)
                return Results.BadRequest(new { error = "Use the governed period-adjustments/schedule-mark-reversal route for source-linked reversal schedules." });

            var store = context.RequestServices.GetService<IAutomatedJournalScheduleStore>();
            if (store is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var existing = await store.GetAsync(request.ScheduleId, context.RequestAborted).ConfigureAwait(false);
                if (existing is not null &&
                    (!string.Equals(existing.TenantId, tenantContext.TenantId, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(existing.CompanyId, tenantContext.CompanyId, StringComparison.OrdinalIgnoreCase)))
                {
                    return EndpointHelpers.Forbidden();
                }

                if (existing?.State == AutomatedJournalScheduleStateDto.Running)
                {
                    return ApiProblemDetails.Conflict(
                        context,
                        $"Automated journal schedule '{existing.ScheduleId}' is Running and cannot be reconfigured until its durable claim completes or resumes.");
                }

                if (existing is not null && request.Version != existing.Version)
                {
                    return ApiProblemDetails.VersionConflict(
                        context,
                        $"Automated journal schedule '{existing.ScheduleId}' version is stale. Expected {request.Version}, current {existing.Version}.",
                        resourceId: existing.ScheduleId,
                        expectedVersion: request.Version.ToString(CultureInfo.InvariantCulture),
                        currentVersion: existing.Version.ToString(CultureInfo.InvariantCulture));
                }

                if (existing is not null && existing.JournalEntryIds.Count > 0)
                {
                    var draftStore = context.RequestServices.GetService<IManualJournalEntryDraftStore>();
                    if (draftStore is null)
                    {
                        return ServiceUnavailable();
                    }

                    foreach (var journalEntryId in existing.JournalEntryIds)
                    {
                        var draft = await draftStore.GetAsync(
                            existing.FundProfileId,
                            journalEntryId,
                            context.RequestAborted,
                            existing.TenantId,
                            existing.CompanyId).ConfigureAwait(false);
                        if (draft is null || draft.Status is ManualJournalEntryStatusDto.Draft or
                            ManualJournalEntryStatusDto.NeedsFix or
                            ManualJournalEntryStatusDto.Submitted or
                            ManualJournalEntryStatusDto.Approved)
                        {
                            return ApiProblemDetails.Conflict(
                                context,
                                $"Automated journal schedule '{existing.ScheduleId}' cannot be re-armed while retained draft '{journalEntryId:D}' is pending. Post or reject the current draft before rearming.");
                        }
                    }
                }

                var actor = ResolveMutationActor(context, request.Actor);
                var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System)
                    .GetUtcNow()
                    .ToUniversalTime();
                var runHistory = existing?.RunHistory ?? [];
                if (existing is not null)
                {
                    var summary = $"Monthly {request.Kind} work was deliberately re-armed by {actor} after configuration review.";
                    var rearm = new AutomatedJournalScheduleRunHistory(
                        RunKey: FormattableString.Invariant(
                            $"rearm|{existing.ScheduleId.Trim().ToLowerInvariant()}|v{existing.Version + 1}|{request.PeriodId.Trim().ToLowerInvariant()}"),
                        ScheduledForUtc: existing.ScheduledForUtc ?? now,
                        StartedAtUtc: now,
                        CompletedAtUtc: now,
                        State: AutomatedJournalScheduleStateDto.Scheduled,
                        Summary: summary,
                        PeriodId: request.PeriodId,
                        PeriodStart: request.PeriodStart,
                        PeriodEnd: request.PeriodEnd,
                        HistoryKind: AutomatedJournalScheduleHistoryKind.Rearm,
                        Actor: actor,
                        PreviousVersion: existing.Version,
                        ResultVersion: checked(existing.Version + 1));
                    runHistory = runHistory.Append(rearm).ToArray();
                }

                var saved = await store.SaveAsync(request with
                {
                    Actor = actor,
                    CreatedBy = existing?.CreatedBy ?? existing?.Actor ?? actor,
                    LastConfiguredBy = actor,
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId,
                    State = AutomatedJournalScheduleStateDto.Scheduled,
                    LastRunAtUtc = existing?.LastRunAtUtc,
                    LastScheduledForUtc = null,
                    JournalEntryIds = [],
                    LastSummary = existing is null
                        ? $"Monthly {request.Kind} work is scheduled."
                        : $"Monthly {request.Kind} work was deliberately re-armed by {actor} after configuration review.",
                    EvidenceLinks = [],
                    Blockers = [],
                    RunHistory = runHistory,
                    CapitalAccountReconciliation = null,
                    ShortDividendAcknowledgements = StampAcknowledgements(request, existing, actor, now)
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(saved, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (AutomatedJournalScheduleConcurrencyException ex)
            {
                // Canonical optimistic-concurrency contract: the exception's version data reaches
                // the client instead of being flattened into the message text.
                return ApiProblemDetails.VersionConflict(
                    context,
                    ex.Message,
                    resourceId: ex.ScheduleId,
                    expectedVersion: ex.ExpectedVersion.ToString(CultureInfo.InvariantCulture),
                    currentVersion: ex.ActualVersion.ToString(CultureInfo.InvariantCulture));
            }
            catch (InvalidOperationException)
            {
                return EndpointHelpers.Forbidden();
            }
        })
        .WithName("ConfigureLedgerJournalAutomationMonthlySchedule").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalScheduleWorkItem>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationMonthlyRunDue, async (HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var worker = context.RequestServices.GetService<AutomatedJournalScheduledWorker>();
            if (worker is null)
            {
                return ServiceUnavailable();
            }

            var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var result = await worker.RunDueForScopeAsync(
                timeProvider.GetUtcNow(),
                tenantContext.TenantId,
                tenantContext.CompanyId,
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("RunDueLedgerJournalAutomationMonthlySchedules").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalScheduledBatchResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapGet(UiApiRoutes.LedgerJournalAutomationDailyMarkToMarketSchedules, async (HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var source = context.RequestServices.GetService<IDailyValuationPortfolioSource>();
            if (source is null)
            {
                return ServiceUnavailable();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var schedules = (await source.ListAsync(context.RequestAborted).ConfigureAwait(false))
                .Where(item => string.Equals(
                    item.TenantId,
                    tenantContext.TenantId,
                    StringComparison.OrdinalIgnoreCase))
                .Where(item => string.Equals(
                    item.CompanyId,
                    tenantContext.CompanyId,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Results.Json(schedules, jsonOptions);
        })
        .WithName("ListLedgerJournalAutomationDailyMarkToMarketSchedules").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<IReadOnlyList<DailyValuationScheduleWorkItem>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationDailyMarkToMarketSchedules, async (DailyValuationScheduleWorkItem request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var source = context.RequestServices.GetService<IDailyValuationPortfolioSource>();
            if (source is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var existing = await source.GetAsync(request.ScheduleId, context.RequestAborted).ConfigureAwait(false);
                if (existing is not null &&
                    (!string.Equals(existing.TenantId, tenantContext.TenantId, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(existing.CompanyId, tenantContext.CompanyId, StringComparison.OrdinalIgnoreCase)))
                {
                    return EndpointHelpers.Forbidden();
                }

                if (existing is not null && existing.JournalEntryIds.Count > 0)
                {
                    var draftStore = context.RequestServices.GetService<IManualJournalEntryDraftStore>();
                    if (draftStore is null)
                    {
                        return ServiceUnavailable();
                    }

                    foreach (var journalEntryId in existing.JournalEntryIds)
                    {
                        var draft = await draftStore.GetAsync(
                            existing.FundProfileId,
                            journalEntryId,
                            context.RequestAborted,
                            existing.TenantId,
                            existing.CompanyId).ConfigureAwait(false);
                        if (draft is null || draft.Status is ManualJournalEntryStatusDto.Draft or
                            ManualJournalEntryStatusDto.NeedsFix or
                            ManualJournalEntryStatusDto.Submitted or
                            ManualJournalEntryStatusDto.Approved)
                        {
                            return ApiProblemDetails.Conflict(
                                context,
                                $"Daily valuation schedule '{existing.ScheduleId}' cannot be reconfigured while retained batch draft '{journalEntryId:D}' is pending. Post or reject the current batch first.");
                        }
                    }
                }

                var actor = ResolveMutationActor(context, request.Actor);
                var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                var saved = await source.SaveAsync(request with
                {
                    Actor = actor,
                    CreatedBy = existing?.CreatedBy ?? existing?.Actor ?? actor,
                    LastConfiguredBy = actor,
                    Exclusions = StampExclusions(request, existing, actor, now),
                    ExcludedHoldings = [],
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId,
                    State = DailyValuationScheduleStateDto.Scheduled,
                    LastRunAtUtc = existing?.LastRunAtUtc,
                    LastScheduledForUtc = null,
                    JournalEntryId = null,
                    JournalEntryIds = [],
                    BatchCorrelationId = null,
                    LastSummary = $"Daily valuation is scheduled for {request.NextRunAtUtc:O}.",
                    EvidenceLinks = [],
                    Blockers = []
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(saved, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException)
            {
                return EndpointHelpers.Forbidden();
            }
        })
        .WithName("ConfigureLedgerJournalAutomationDailyMarkToMarketSchedule").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<DailyValuationScheduleWorkItem>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationDailyMarkToMarketRunDue, async (HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var worker = context.RequestServices.GetService<DailyValuationScheduledWorker>();
            if (worker is null)
            {
                return ServiceUnavailable();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var result = await worker.RunDueForScopeAsync(
                timeProvider.GetUtcNow(),
                tenantContext.TenantId,
                tenantContext.CompanyId,
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("RunDueLedgerJournalAutomationDailyMarkToMarketSchedules").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<DailyValuationScheduledBatchResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationDailyMarkToMarketBatchLifecycle, async (
            DailyValuationBatchLifecycleRequestDto request,
            HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = context.RequestServices.GetService<DailyValuationBatchLifecycleService>();
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await service.ApproveAndPostAsync(new DailyValuationBatchLifecycleRequestDto(
                    ScheduleId: request.ScheduleId,
                    FundProfileId: request.FundProfileId,
                    Actor: ResolveMutationActor(context, request.Actor),
                    Notes: request.Notes,
                    EvidenceLinks: request.EvidenceLinks,
                    // Derived alongside Actor and tenant scope. This batch approves and posts
                    // journal entries through a service that gates them on RequireHumanOperator, so
                    // an origin taken from the body would let a service credential satisfy the very
                    // control that exists to require a human (#2673).
                    ActionOrigin: EndpointAuthorization.ResolveTrustedActionOrigin(context, request.ActionOrigin),
                    TenantId: tenantContext.TenantId,
                    CompanyId: tenantContext.CompanyId)
                { HoldingConfirmations = request.HoldingConfirmations ?? [] }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("ApproveAndPostLedgerJournalAutomationDailyMarkToMarketBatch").RequirePermission(UserPermission.AdminMaintenance)
        .Produces<DailyValuationBatchLifecycleResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationDailyMarkToMarketPreview, async (HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                // Schedule previews round-trip the workstation's string-valued confidence enum.
                // Use the same JSON contract as the schedule response, not the host's numeric-enum defaults.
                var request = await context.Request.ReadFromJsonAsync<RunDailyMarkToMarketDraftIntakeRequest>(
                    jsonOptions, context.RequestAborted).ConfigureAwait(false);
                if (request is null)
                    return Results.BadRequest(new { error = "A daily valuation preview request is required." });
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!string.IsNullOrWhiteSpace(request.ScheduleId))
                {
                    var source = context.RequestServices.GetService<IDailyValuationPortfolioSource>();
                    var positions = context.RequestServices.GetService<DailyValuationPositionService>();
                    if (source is null || positions is null)
                        return ServiceUnavailable();
                    var schedule = await source.GetAsync(request.ScheduleId, context.RequestAborted).ConfigureAwait(false);
                    if (schedule is null)
                        return Results.NotFound();
                    if (!string.Equals(schedule.TenantId, tenantContext.TenantId, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(schedule.CompanyId, tenantContext.CompanyId, StringComparison.OrdinalIgnoreCase))
                        return EndpointHelpers.Forbidden();
                    if (schedule.FundProfileId != request.FundProfileId || schedule.LedgerBookId != request.LedgerBookId ||
                        schedule.PeriodId != request.PeriodId || schedule.EntityId != request.EntityId ||
                        !string.Equals(schedule.Currency, request.Currency, StringComparison.OrdinalIgnoreCase))
                        return ApiProblemDetails.Conflict(context, "Preview scope does not match the retained valuation schedule.");
                    var resolved = await positions.ResolveConfiguredAsync(schedule, request.AsOf, context.RequestAborted).ConfigureAwait(false);
                    if (!resolved.IsReady)
                        return ApiProblemDetails.Conflict(context, string.Join(" ", resolved.Blockers));
                    request = request with { Positions = resolved.Positions, Exclusions = schedule.Exclusions };
                }
                var result = await runner.PreviewDailyMarkToMarketAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "The daily valuation preview request contains invalid JSON or confidence." });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationDailyMarkToMarketPreview").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Accepts<RunDailyMarkToMarketDraftIntakeRequest>("application/json")
        .Produces<ValuationFreshnessPreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationDailyMarkToMarketIntake, async (RunDailyMarkToMarketDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunDailyMarkToMarketIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationDailyMarkToMarketIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<DailyMarkToMarketIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationValuationMarkCorrections, async (ValuationMarkCorrectionRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            // Composed per request from the same provider registry the valuation run prices from.
            // Without a price source there is nothing to compare posted marks against, so the
            // route reports itself unavailable instead of calling every mark "unavailable".
            var corrections = context.RequestServices.GetService<ValuationMarkCorrectionService>();
            if (corrections is null
                && context.RequestServices.GetService<ProviderRegistry>() is { } providerRegistry
                && context.RequestServices.GetService<IManualJournalEntryDraftStore>() is { } draftStore)
            {
                corrections = new ValuationMarkCorrectionService(
                    draftStore,
                    new RegisteredHistoricalCloseMarkPriceSource(providerRegistry),
                    context.RequestServices.GetService<TimeProvider>());
            }

            if (corrections is null)
            {
                return ServiceUnavailable("Valuation mark correction checks require the historical provider registry and the manual journal draft store.");
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var report = await corrections.CheckAsync(request with
                {
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(report, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("CheckLedgerJournalAutomationValuationMarkCorrections").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<ValuationMarkCorrectionReport>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationDividendIntake, async (RunDividendDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunDividendIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationDividendIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationFeeAccrualIntake, async (RunFeeAccrualDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunFeeAccrualIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId,
                    EvidenceRetainedAtUtc = null,
                    CapitalAccountReconciliation = null
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationFeeAccrualIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationCapitalCallIssuanceIntake, async (RunCapitalCallIssuanceDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunCapitalCallIssuanceIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationCapitalCallIssuanceIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationCapitalCallFundingIntake, async (RunCapitalCallFundingDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunCapitalCallFundingIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationCapitalCallFundingIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationCapitalCallDefaultInterestIntake, async (RunCapitalCallDefaultInterestDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunCapitalCallDefaultInterestIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationCapitalCallDefaultInterestIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationDistributionIntake, async (RunDistributionDeclarationDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunDistributionDeclarationIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationDistributionIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationPeriodCloseIntake, async (RunPeriodCloseDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunPeriodCloseIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationPeriodCloseIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Queues a reviewed short borrow fee or payment in lieu as a governed draft; the journal is
        // projected server-side from the retained instruction against the authoritative short lot.
        app.MapPost(UiApiRoutes.LedgerJournalAutomationShortCarryIntake, async (RunShortCarryDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunShortCarryIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationShortCarryIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Queues a soft-closed period's tiered profit allocation from retained earnings to partners'
        // capital as a governed adjusting draft; the allocation is capped at posted retained earnings.
        app.MapPost(UiApiRoutes.LedgerJournalAutomationPartnershipWaterfallIntake, async (RunPartnershipWaterfallDraftIntakeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var runner = context.RequestServices.GetService<AutomatedJournalIntakeRunner>();
            if (runner is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var result = await runner.RunPartnershipWaterfallIntakeAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("RunLedgerJournalAutomationPartnershipWaterfallIntake").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AutomatedJournalIntakeRunResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    /// <summary>As <see cref="StampAcknowledgements"/>, for the holdings a valuation schedule excludes.</summary>
    private static DailyValuationExclusionDto[] StampExclusions(
        DailyValuationScheduleWorkItem request, DailyValuationScheduleWorkItem? existing, string actor, DateTimeOffset now)
        => request.Exclusions
            .Select(item => existing?.Exclusions.FirstOrDefault(retained =>
                    retained with { AuthorizedBy = null, AuthorizedAtUtc = null } == item with { AuthorizedBy = null, AuthorizedAtUtc = null })
                ?? item with { AuthorizedBy = actor, AuthorizedAtUtc = now })
            .ToArray();

    /// <summary>
    /// A new or changed acknowledgement is stamped with the authenticated actor and the server's time;
    /// one that is unchanged keeps the stamp it was first retained with.
    /// </summary>
    private static ShortDividendAcknowledgement[] StampAcknowledgements(
        AutomatedJournalScheduleWorkItem request, AutomatedJournalScheduleWorkItem? existing, string actor, DateTimeOffset now)
        => request.ShortDividendAcknowledgements
            .Select(item => existing?.ShortDividendAcknowledgements.FirstOrDefault(retained =>
                    retained with { AcknowledgedBy = null, AcknowledgedAtUtc = null } == item with { AcknowledgedBy = null, AcknowledgedAtUtc = null })
                ?? item with { AcknowledgedBy = actor, AcknowledgedAtUtc = now })
            .ToArray();
}
