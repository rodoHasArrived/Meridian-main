using Meridian.Application.Subscriptions.HoldingsMigration;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    private static void MapAccountingConfigurationEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerAccountingConfiguration, async (
            string? fundProfileId,
            Guid? ledgerBookId,
            HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var workspace = await service
                .GetWorkspaceAsync(fundProfileId, ledgerBookId, context.RequestAborted, tenantContext.TenantId, tenantContext.CompanyId)
                .ConfigureAwait(false);
            return Results.Json(WithPromotionApproverSeparation(workspace, context), jsonOptions);
        })
        .WithName("GetAccountingConfiguration").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingConfigurationWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationChart, async (UpsertChartOfAccountsNodeRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var result = await service.UpsertChartNodeAsync(WithAccessContext(request, context), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(WithPromotionApproverSeparation(result, context), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAccountingConfigurationChartNode").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingConfigurationWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationTemplates, async (UpsertJournalEntryTemplateRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var result = await service.UpsertTemplateAsync(WithAccessContext(request, context), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(WithPromotionApproverSeparation(result, context), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAccountingConfigurationTemplate").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingConfigurationWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRules, async (UpsertPostingRuleRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var result = await service.UpsertPostingRuleAsync(WithAccessContext(request, context), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(WithPromotionApproverSeparation(result, context), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAccountingConfigurationPostingRule").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingConfigurationWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRulePromotionApprovals, async (ApprovePostingRulePromotionRequest request, HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var result = await service.ApprovePostingRulePromotionAsync(WithAccessContext(request, context), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(WithPromotionApproverSeparation(result, context), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: StatusCodes.Status403Forbidden);
            }
        })
        .WithName("ApproveAccountingConfigurationPostingRulePromotion").RequirePermission(UserPermission.AdminMaintenance)
        .Produces<AccountingConfigurationWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRuleTestCases, async (UpsertAccountingRuleTestCaseRequest request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var result = await service.UpsertRuleTestCaseAsync(WithAccessContext(request, context), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(WithPromotionApproverSeparation(result, context), jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAccountingConfigurationPostingRuleTestCase").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingConfigurationWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPreview, async (PreviewJournalTemplateRequest request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
            {
                return EndpointHelpers.Forbidden();
            }

            var result = await service.PreviewTemplateAsync(request with
            {
                Actor = ResolveMutationActor(context, request.Actor),
                TenantId = tenantContext.TenantId,
                CompanyId = tenantContext.CompanyId
            }, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("PreviewAccountingConfigurationTemplate").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingJournalTemplatePreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        // SEC-005 slice 4c-iii: body-scoped fund EVALUATION (read-permission POST). The fund-scope read
        // gate above is fail-open; this adds the write/evaluate tenant gate so enforcement fails closed.
        .RequireFundScopedWriteTenant();

        app.MapPost("/api/portfolio/activity-exchange/stages/{stageId}/rows/{rowNumber:int}/journal-preview",
            async (string stageId, int rowNumber, string fundProfileId, Guid? ledgerBookId, string? entityId, HttpContext context) =>
            {
                var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!HasLedgerReadPermission(context) || !scope.HasTenantScope || !Meridian.Contracts.Tenancy.TenantReadPredicate.IsResolvedTenant(scope.CompanyId)
                    || string.IsNullOrWhiteSpace(scope.Actor) || string.IsNullOrWhiteSpace(fundProfileId)
                    || !await IsBodyFundScopeAccessibleAsync(context, scope, fundProfileId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();

                var rules = ResolveAccountingConfigurationService(context);
                if (rules is null)
                    return ServiceUnavailable();
                var exchange = context.RequestServices.GetRequiredService<AccountActivityExchangeService>();
                var ct = context.RequestAborted;
                try
                {
                    var stage = await exchange.GetStageAsync(scope.TenantId!, scope.CompanyId!, stageId, ct);
                    var row = stage?.Rows.SingleOrDefault(r => r.RowNumber == rowNumber);
                    if (stage is null || row is null)
                        return Results.NotFound();
                    if (row.JournalPreview is not { ReviewReason: null, JournalLines.Count: > 0 } draft
                        || row.Classification != ActivityRegisterClassification.New || stage.AccountId is null)
                        return Results.Conflict("Only a new, reconciled activity can generate an originating journal.");
                    var register = await exchange.GetRegisterAsync(scope.TenantId!, scope.CompanyId!,
                        stage.SourceSystem, stage.AccountId, ct);
                    if (register.HeadHash != stage.RegisterHeadHash)
                        return Results.Conflict("Activity changed. Restage before generating a journal.");

                    var workspace = await rules.GetWorkspaceAsync(fundProfileId, ledgerBookId, ct, scope.TenantId, scope.CompanyId);
                    return Results.Json(AccountingConfigurationService.PreviewMeasuredActivity(workspace, draft,
                        row.TradeDate!.Value, scope.Actor, new LedgerDimensionSetDto(FundId: fundProfileId, EntityId: entityId),
                        row.InstrumentId, stage.StageHash + "/" + rowNumber), jsonOptions);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            })
            .WithName("PreviewAccountActivityJournal")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
            .RequireFundScopedWriteTenant();

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRuleDryRun, async (RuleDryRunRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
                {
                    return EndpointHelpers.Forbidden();
                }

                var result = await service.DryRunPostingRuleAsync(request with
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
        })
        .WithName("DryRunAccountingConfigurationPostingRule").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<RuleDryRunResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant();

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRuleCandidates, async (PostingRuleJournalCandidateRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingPostingCandidateService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
                {
                    return EndpointHelpers.Forbidden();
                }

                var result = await service
                    .BuildCandidateAsync(request with
                    {
                        Actor = ResolveMutationActor(context, request.Actor),
                        TenantId = tenantContext.TenantId,
                        CompanyId = tenantContext.CompanyId
                    }, context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("BuildAccountingConfigurationPostingRuleCandidate").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<PostingRuleJournalCandidateResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant();

        app.MapPost(UiApiRoutes.LedgerAssetAccountingEventProjections, async (ProjectAssetAccountingEventRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAssetAccountingEventSpineService(context);
            if (service is null)
            {
                return ServiceUnavailable("Asset accounting event spine service is not registered.");
            }

            try
            {
                if (request.Scope is null)
                    return Results.BadRequest(new { error = "Asset accounting projection scope is required." });

                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.Scope.FundProfileId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();

                var result = await service.ProjectAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    Scope = request.Scope with
                    {
                        TenantId = tenantContext.TenantId,
                        CompanyId = tenantContext.CompanyId
                    },
                    FactorPaydown = WithTenantScope(request.FactorPaydown, tenantContext)
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions, statusCode: result.WasReplay
                    ? StatusCodes.Status200OK
                    : StatusCodes.Status201Created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("ProjectAssetAccountingEventSpine").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AssetAccountingEventSpineAppendResultDto>(StatusCodes.Status200OK)
        .Produces<AssetAccountingEventSpineAppendResultDto>(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAssetAccountingEventLifecycle, async (AppendAssetAccountingLifecycleStageRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context))
                return EndpointHelpers.Forbidden();

            var service = ResolveAssetAccountingEventSpineService(context);
            if (service is null)
                return ServiceUnavailable("Asset accounting event spine service is not registered.");

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();

                var result = await service.AppendLifecycleStageAsync(request with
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
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("AppendAssetAccountingEventLifecycleStage").RequirePermission(UserPermission.AdminMaintenance)
        .Produces<AssetAccountingEventSpineAppendResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationAssetAccountingCandidates, async (AssetAccountingPostingCandidateRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAssetAccountingEventSpineService(context);
            if (service is null)
            {
                return ServiceUnavailable("Asset accounting event spine service is not registered.");
            }

            try
            {
                if (request.Scope is null)
                {
                    return Results.BadRequest(new { error = "Asset accounting candidate scope is required." });
                }

                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.Scope.FundProfileId).ConfigureAwait(false))
                {
                    return EndpointHelpers.Forbidden();
                }

                ManualJournalEntryWorkbenchService? bondReview = null;
                if (request.EventKind == AssetAccountingEventKindDto.Acquisition &&
                    request.LotMutation?.Acquisition?.SettlementConsideration is not null)
                {
                    if (!ManualJournalEntryWorkbenchService.IsSupportedBondAcquisitionIntake(request.LotMutation))
                        return Results.BadRequest(new { error = "Bond acquisition review supports Long face-value same-currency settlements only." });
                    bondReview = ResolveManualJournalEntryWorkbenchService(context) as ManualJournalEntryWorkbenchService;
                    if (bondReview is null)
                        return ServiceUnavailable("The governed bond acquisition review workflow is unavailable.");
                }

                var result = await service
                    .BuildPostingCandidateAsync(request with
                    {
                        Actor = ResolveMutationActor(context, request.Actor),
                        Scope = request.Scope with
                        {
                            TenantId = tenantContext.TenantId,
                            CompanyId = tenantContext.CompanyId
                        },
                        LotMutation = request.LotMutation is { FactorPaydown: { } factorPaydown } lotMutation
                            ? lotMutation with { FactorPaydown = WithTenantScope(factorPaydown, tenantContext) }
                            : request.LotMutation
                    }, context.RequestAborted)
                    .ConfigureAwait(false);
                if (bondReview is not null)
                    await bondReview.SaveAssetAccountingDraftAsync(result, ResolveMutationActor(context, request.Actor),
                        context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("BuildAssetAccountingEventSpinePostingCandidate").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AssetAccountingPostingCandidateDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRuleCandidatePosts, async (PostPostingRuleJournalCandidateRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context) ||
                !EndpointAuthorization.TryResolveActor(context, out var actor) || string.IsNullOrWhiteSpace(actor))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingPostingCandidatePostService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                if (request.Candidate is null)
                {
                    return Results.BadRequest(new { error = "Accounting posting candidate is required." });
                }

                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(
                        context,
                        tenantContext,
                        request.Candidate.FundProfileId).ConfigureAwait(false))
                {
                    return EndpointHelpers.Forbidden();
                }

                var result = await service
                    .PostCandidateAsync(new PostPostingRuleJournalCandidateRequestDto(
                        Candidate: request.Candidate,
                        Actor: actor,
                        ApprovalId: request.ApprovalId,
                        ApprovalNotes: request.ApprovalNotes,
                        EvidenceLinks: request.EvidenceLinks,
                        CorrelationId: request.CorrelationId,
                        ActionOrigin: EndpointAuthorization.ResolveTrustedActionOrigin(context, request.ActionOrigin),
                        TenantId: tenantContext.TenantId,
                        CompanyId: tenantContext.CompanyId)
                    {
                        ApprovalEvidence = request.ApprovalEvidence,
                        ExpectedResolvedAccounts = request.ExpectedResolvedAccounts,
                        ExpectedPostingRule = request.ExpectedPostingRule,
                        AcquisitionTermsCompletion = request.AcquisitionTermsCompletion
                    }, context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            // A terms capability floor refusal is the shared handler's 503, never this route's 409 (ADR-025).
            catch (InvalidOperationException ex) when (ex is not Meridian.Application.SecurityMaster.SecurityMasterTermsCapabilityRefusedException)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("PostAccountingConfigurationPostingRuleCandidate").RequirePermission(UserPermission.AdminMaintenance)
        .Produces<PostedPostingRuleJournalCandidateResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRuleProjectionSets, async (AccountingBasisProjectionSetRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingBasisProjectionSetService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
                {
                    return EndpointHelpers.Forbidden();
                }

                var result = await service
                    .BuildProjectionSetAsync(request with
                    {
                        Actor = ResolveMutationActor(context, request.Actor),
                        TenantId = tenantContext.TenantId,
                        CompanyId = tenantContext.CompanyId
                    }, context.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("BuildAccountingConfigurationPostingRuleProjectionSet").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingBasisProjectionSetDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant();

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationPostingRuleTests, async (ExecuteAccountingRuleTestCasesRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
                {
                    return EndpointHelpers.Forbidden();
                }

                var result = await service.ExecuteRuleTestCasesAsync(request with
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
        })
        .WithName("ExecuteAccountingConfigurationPostingRuleTests").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingRuleTestSuiteResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant();

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationActivate, async (ActivateAccountingConfigurationRequest request, HttpContext context) =>
        {
            if (!HasLedgerCertificationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            try
            {
                var result = await service.ActivateAsync(WithAccessContext(request, context), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(WithPromotionApproverSeparation(result, context), jsonOptions);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("ActivateAccountingConfiguration").RequirePermission(UserPermission.AdminMaintenance)
        .Produces<AccountingConfigurationWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapGet(UiApiRoutes.LedgerAccountingConfigurationAudit, async (
            string? fundProfileId,
            Guid? ledgerBookId,
            HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveAccountingConfigurationService(context);
            if (service is null)
            {
                return ServiceUnavailable();
            }

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var audit = await service
                .ListAuditAsync(fundProfileId, ledgerBookId, context.RequestAborted, tenantContext.TenantId, tenantContext.CompanyId)
                .ConfigureAwait(false);
            return Results.Json(audit, jsonOptions);
        })
        .WithName("ListAccountingConfigurationAudit").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<IReadOnlyList<AccountingActionAuditEventDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented);

        MapAccountingConfigurationRevisionEndpoints(app, jsonOptions);
        MapAccountingPolicyResolutionEndpoints(app, jsonOptions);
        MapFactorPaydownEndpoints(app, jsonOptions);
        MapCanonicalAmortizationEndpoints(app, jsonOptions);
        MapAuditIntegrityEndpoint(app, jsonOptions);
    }

    // A factor-paydown instruction carries its own copy of the event scope, which the spine requires
    // payload-equal to the request scope and the atomic store binds to the caller's tenant, so it takes
    // the same server-resolved tenant and company. A capital-return or successor projection is not
    // rewritten: its scope is the reviewed corporate-action case's, and the spine's comparison against
    // the rewritten request scope is what refuses a case from another tenant.
    private static Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydownInstructionDto? WithTenantScope(
        Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydownInstructionDto? instruction,
        WorkstationTenantContext tenantContext)
        => instruction?.Scope is { } scope
            ? instruction with { Scope = scope with { TenantId = tenantContext.TenantId, CompanyId = tenantContext.CompanyId } }
            : instruction;

    // The six WithAccessContext overloads live here rather than in LedgerEndpoints.cs
    // because every one of their call sites is in this file, and LedgerEndpoints.cs sits at
    // its file-size cap -- the ratchet's own advice is to decompose before extending.

    private static UpsertChartOfAccountsNodeRequest WithAccessContext(
        UpsertChartOfAccountsNodeRequest request,
        HttpContext context)
    {
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId,
            ReportGroupPrincipalIds = EndpointAuthorization.ResolveReportGroupPrincipalIds(context)
        };
    }

    private static UpsertJournalEntryTemplateRequest WithAccessContext(
        UpsertJournalEntryTemplateRequest request,
        HttpContext context)
    {
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId,
            ReportGroupPrincipalIds = EndpointAuthorization.ResolveReportGroupPrincipalIds(context)
        };
    }

    /// <summary>
    /// Stamps each Rules Studio row with its requester and this caller's promotion approver-separation
    /// result, from the rule approval enforces, so the browser states a refusal before the click.
    /// </summary>
    private static AccountingConfigurationWorkspaceDto WithPromotionApproverSeparation(
        AccountingConfigurationWorkspaceDto workspace,
        HttpContext context)
    {
        if (workspace.RulesStudio is not { } studio ||
            !EndpointAuthorization.TryResolveActor(context, out var actor) ||
            string.IsNullOrWhiteSpace(actor))
        {
            return workspace;
        }

        var rules = workspace.PostingRules.ToDictionary(rule => rule.RuleId, StringComparer.OrdinalIgnoreCase);
        var rows = studio.Rules.Select(row => rules.TryGetValue(row.RuleId, out var rule)
            ? row with
            {
                PromotionRequestedBy = AccountingConfigurationService.CurrentRuleVersion(rule)?.CreatedBy,
                PromotionApproverSeparation = row.RequiresPromotionApproval && !row.IsPromotionApproved
                    ? AccountingConfigurationService.PromotionApproverSeparationFor(rule, actor.Trim())
                    : null
            }
            : row).ToArray();
        return workspace with { RulesStudio = studio with { Rules = rows } };
    }

    private static UpsertPostingRuleRequest WithAccessContext(
        UpsertPostingRuleRequest request,
        HttpContext context)
    {
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId,
            ReportGroupPrincipalIds = EndpointAuthorization.ResolveReportGroupPrincipalIds(context)
        };
    }

    private static ApprovePostingRulePromotionRequest WithAccessContext(
        ApprovePostingRulePromotionRequest request,
        HttpContext context)
    {
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId,
            ReportGroupPrincipalIds = EndpointAuthorization.ResolveReportGroupPrincipalIds(context),
            // Narrowed against the principal, like Actor and tenant scope above: the bound value
            // decides whether the human-operator governance gate applies and it arrived in the
            // request body, but a declared automation origin is preserved, not overwritten (#2673).
            ActionOrigin = EndpointAuthorization.ResolveTrustedActionOrigin(context, request.ActionOrigin)
        };
    }

    private static UpsertAccountingRuleTestCaseRequest WithAccessContext(
        UpsertAccountingRuleTestCaseRequest request,
        HttpContext context)
    {
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId,
            ReportGroupPrincipalIds = EndpointAuthorization.ResolveReportGroupPrincipalIds(context)
        };
    }

    private static ActivateAccountingConfigurationRequest WithAccessContext(
        ActivateAccountingConfigurationRequest request,
        HttpContext context)
    {
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId,
            ReportGroupPrincipalIds = EndpointAuthorization.ResolveReportGroupPrincipalIds(context),
            // Narrowed against the principal, like Actor and tenant scope above: the bound value
            // decides whether the human-operator governance gate applies and it arrived in the
            // request body, but a declared automation origin is preserved, not overwritten (#2673).
            ActionOrigin = EndpointAuthorization.ResolveTrustedActionOrigin(context, request.ActionOrigin)
        };
    }
}
