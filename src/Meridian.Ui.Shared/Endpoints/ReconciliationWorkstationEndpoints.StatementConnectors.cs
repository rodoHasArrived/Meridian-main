using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    // IB Flex XML exports routinely exceed the 5 MB data-upload cap; statements get their own limit,
    // shared with the CLI import/validate commands so the two paths cannot drift.
    private const long StatementConnectorMaxFileBytes = StatementConnectorLimits.MaxFileBytes;

    private static readonly string[] StatementConnectorAcceptedExtensions =
        [".csv", ".txt", ".ofx", ".qfx", ".xml", ".json", ".bai", ".bai2", ".camt", ".053"];

    internal static void MapStatementOperations(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        MapStatementConnectorEndpoints(group, jsonOptions);
        MapStatementInbox(group, jsonOptions);
        MapStatementLineageEndpoints(group, jsonOptions);
        MapBrokerStatementCashEndpoints(group, jsonOptions);
        MapStatementHoldingEndpoints(group, jsonOptions);
        MapFinancingCostEndpoints(group, jsonOptions);
        MapMarginStressEndpoints(group, jsonOptions);
        MapCashTransferTraceEndpoints(group, jsonOptions);
    }

    private static void MapStatementConnectorEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        MapSourceCoverageEndpoints(group);
        MapFinancialImportBatchEndpoints(group);
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationMarginControl), async (
            HttpContext context,
            [FromServices] Meridian.Ui.Shared.Services.MarginControlCenterReadService? marginControl) =>
        {
            if (marginControl is null)
                return StatementConnectorsNotRegistered();

            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            var result = await marginControl.GetAsync(
                owner => IsMarginEvidenceVisible(visibleAccounts, owner),
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetMarginControlCenter").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<MarginControlCenterDto>(200)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationMarginCertifications), async (
            MarginCertificationRequestDto request,
            HttpContext context,
            [FromServices] Meridian.Ui.Shared.Services.MarginControlCenterReadService? marginControl) =>
        {
            if (!HasReconciliationMutationPermission(context))
                return EndpointHelpers.Forbidden();
            if (marginControl is null)
                return StatementConnectorsNotRegistered();

            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            try
            {
                var result = await marginControl.CertifyAsync(
                    request,
                    ResolveCurrentActor(context),
                    owner => IsMarginEvidenceVisible(visibleAccounts, owner),
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (InvalidDataException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["note"] = [ex.Message] });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("CertifyMarginAccountSnapshot").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<MarginCertificationResultDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .Produces(404)
        .Produces(409)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope();

        MapStatementReconciliationReportEndpoints(group, jsonOptions);
        MapStatementImportReviewEndpoints(group, jsonOptions);

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementConnectors), (
            HttpContext context,
            [FromServices] StatementConnectorRegistry? registry) =>
        {
            if (registry is null)
            {
                return StatementConnectorsNotRegistered();
            }

            var connectors = registry.List()
                .Select(static descriptor => new StatementConnectorDescriptorDto(
                    descriptor.ConnectorId,
                    descriptor.DisplayName,
                    descriptor.FileExtensions,
                    descriptor.SupportsFileImport,
                    descriptor.SupportsRemoteFetch,
                    descriptor.RequiresMappingProfile,
                    descriptor.DefaultProfileId))
                .ToArray();
            return Results.Json(connectors, jsonOptions);
        })
        .WithName("ListStatementConnectors").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<StatementConnectorDescriptorDto>>(200);

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementMappingProfiles), async (
            HttpContext context,
            [FromServices] StatementMappingProfileCatalog? catalog) =>
        {
            if (catalog is null)
            {
                return StatementConnectorsNotRegistered();
            }

            var profiles = await catalog.ListAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(profiles.Select(ToProfileDto).ToArray(), jsonOptions);
        })
        .WithName("ListStatementMappingProfiles").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<StatementMappingProfileDto>>(200);

        group.MapPut(WorkstationSubroute(UiApiRoutes.ReconciliationStatementMappingProfiles), async (
            StatementMappingProfileDto request,
            HttpContext context,
            [FromServices] StatementMappingProfileCatalog? catalog) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (catalog is null)
            {
                return StatementConnectorsNotRegistered();
            }

            try
            {
                var saved = await catalog.UpsertAsync(ToProfileDocument(request), context.RequestAborted).ConfigureAwait(false);
                return Results.Json(ToProfileDto(saved), jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                return MissingDataUploadPayload("profile", ex.Message);
            }
        })
        .WithName("UpsertStatementMappingProfile").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementMappingProfileDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.ReconciliationStatementMappingProfileById), async (
            string profileId,
            HttpContext context,
            [FromServices] StatementMappingProfileCatalog? catalog) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (catalog is null)
            {
                return StatementConnectorsNotRegistered();
            }

            try
            {
                var deleted = await catalog.DeleteAsync(profileId, context.RequestAborted).ConfigureAwait(false);
                return deleted ? Results.NoContent() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return MissingDataUploadPayload("profileId", ex.Message);
            }
        })
        .WithName("DeleteStatementMappingProfile").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces(204)
        .Produces(403)
        .Produces(404)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementImportAccounts), async (
            HttpContext context, [FromServices] IAccountQueryService? accounts) =>
        {
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (accounts is null || !HasReconciliationMutationPermission(context)
                || string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId))
                return EndpointHelpers.Forbidden();

            var available = new List<StatementImportAccountDto>();
            var active = await accounts.ListAccountsAsync(null, true, null, context.RequestAborted).ConfigureAwait(false);
            foreach (var account in active)
            {
                var institution = string.IsNullOrWhiteSpace(account.Institution) ? account.BankDetails?.BankName : account.Institution;
                if (string.IsNullOrWhiteSpace(institution) || string.IsNullOrWhiteSpace(account.AccountCode))
                    continue;
                if (await RequireStatementReconciliationReportAccountOwnershipAsync(
                        account.AccountId.ToString("D"), institution, account.AccountCode, tenant, context, account)
                    .ConfigureAwait(false) is null)
                    available.Add(new(account.AccountId, account.AccountCode, institution)
                    {
                        SupportsBankPublication = account.AccountType == AccountTypeDto.Bank &&
                            HasFundAccountEvidenceMutationPermission(context) &&
                            context.RequestServices.GetService<Meridian.Application.Integrations.StatementPublicationCoordinator>() is not null,
                        SupportsInbox = context.RequestServices.GetService<StatementInbox>() is not null &&
                            context.RequestServices.GetService<IStatementReconciliationIntakeAuthority>() is not null &&
                            EligibleForInbox(context, account)
                    });
            }
            return Results.Json(available.OrderBy(account => account.AccountCode, StringComparer.OrdinalIgnoreCase), jsonOptions);
        })
        .WithName("ListStatementImportAccounts").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementImportAccountDto[]>(200)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementImportPreview), async (
            HttpContext context,
            HttpRequest request,
            [FromServices] StatementImportService? importService) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (importService is null)
            {
                return StatementConnectorsNotRegistered();
            }

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId)
                || string.IsNullOrWhiteSpace(tenant.CompanyId))
            {
                return EndpointHelpers.Forbidden();
            }

            if (!request.HasFormContentType)
            {
                return MissingDataUploadPayload("contentType", "Statement import requires multipart/form-data.");
            }

            var form = await request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            if (!TryReadStatementReconciliationReportScope(form, out var scope, out var validationProblem))
            {
                return validationProblem!;
            }

            var ownershipProblem = await RequireStatementReconciliationReportAccountOwnershipAsync(
                    scope,
                    tenant,
                    context)
                .ConfigureAwait(false);
            if (ownershipProblem is not null)
            {
                return ownershipProblem;
            }

            var (document, connectorId, problem) = await ReadStatementDocumentAsync(request, context, scope).ConfigureAwait(false);
            if (problem is not null)
            {
                return problem;
            }

            try
            {
                var intakeAuthority = context.RequestServices.GetService<IStatementReconciliationIntakeAuthority>();
                if (intakeAuthority is null)
                    return Results.Json(await importService.PreviewAsync(document!, connectorId, context.RequestAborted).ConfigureAwait(false), jsonOptions);
                var accountingScope = await intakeAuthority.ResolveAccountingScopeAsync(
                    new StatementReconciliationIntakeScopeRequest(tenant.TenantId, tenant.CompanyId, scope.FundAccountId,
                        scope.ExternalAccountId, scope.SourceInstitution, scope.PeriodStart, scope.PeriodEnd, scope.AccountingScope),
                    context.RequestAborted).ConfigureAwait(false);
                var reviewRequest = new StatementImportCommitRequest(document!, connectorId, scope.SourceKind,
                    scope.SourceInstitution, scope.FundAccountId, scope.ExternalAccountId, scope.PeriodStart, scope.PeriodEnd,
                    scope.ToleranceProfileId, ResolveCurrentActor(context))
                {
                    AccountingScope = accountingScope,
                    RetryReviewId = form["retryReviewId"].FirstOrDefault()?.Trim(),
                    TenantId = tenant.TenantId,
                    CompanyId = tenant.CompanyId,
                    AllowAcceptAsBreak = context.RequestServices.GetService<StatementReconciliationReportWorkflowService>()?.SupportsReviewedRowCases == true
                };
                return Results.Json(await importService.PreviewReviewAsync(reviewRequest, context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                return MissingDataUploadPayload("statement", ex.Message);
            }
            catch (StatementReconciliationIntakeAuthorityException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (InvalidOperationException)
            {
                return Results.Conflict(new { error = "The mapping or account changed. Preview the statement again." });
            }
        })
        .WithName("PreviewStatementImport").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementImportPreviewDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementImportCommit), async (
            HttpContext context,
            HttpRequest request,
            [FromServices] StatementReconciliationReportWorkflowService? workflowService,
            [FromServices] IStatementReconciliationIntakeAuthority? intakeAuthority,
            [FromServices] StatementImportService? importService) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (!TryResolveCurrentUser(context, out var currentUser))
            {
                return EndpointHelpers.Forbidden();
            }

            if (workflowService is null || intakeAuthority is null)
            {
                return StatementReconciliationReportNotRegistered();
            }

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId)
                || string.IsNullOrWhiteSpace(tenant.CompanyId))
            {
                return EndpointHelpers.Forbidden();
            }

            var form = await request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            if (!TryReadStatementReconciliationReportScope(form, out var scope, out var validationProblem))
            {
                return validationProblem!;
            }

            var ownershipProblem = await RequireStatementReconciliationReportAccountOwnershipAsync(
                    scope,
                    tenant,
                    context)
                .ConfigureAwait(false);
            if (ownershipProblem is not null)
            {
                return ownershipProblem;
            }

            var (document, connectorId, problem) = await ReadStatementDocumentAsync(request, context, scope).ConfigureAwait(false);
            if (problem is not null)
            {
                return problem;
            }

            try
            {
                if ((document!.ExpectedBankCurrency is not null || form.ContainsKey("deliveryId")) && string.IsNullOrWhiteSpace(form["reviewId"].FirstOrDefault()))
                    return MissingDataUploadPayload("reviewId", "Preview the statement before importing it.");
                var importRequest = new StatementImportCommitRequest(document!, connectorId, scope.SourceKind,
                    scope.SourceInstitution, scope.FundAccountId, scope.ExternalAccountId, scope.PeriodStart, scope.PeriodEnd,
                    scope.ToleranceProfileId, currentUser)
                {
                    AccountingScope = scope.AccountingScope,
                    ReviewId = form["reviewId"].FirstOrDefault()?.Trim(),
                    RetryReviewId = form["retryReviewId"].FirstOrDefault()?.Trim(),
                    QuarantineToken = form["quarantineToken"].FirstOrDefault()?.Trim(),
                    RowDispositions = StatementImportService.ParseRowDispositions(form["rowDispositions"].FirstOrDefault() ?? string.Empty),
                    TenantId = tenant.TenantId,
                    CompanyId = tenant.CompanyId,
                    AllowAcceptAsBreak = workflowService.SupportsReviewedRowCases
                };
                if ((importRequest.QuarantineToken is not null || importRequest.RetryReviewId is not null)
                    && string.IsNullOrWhiteSpace(importRequest.ReviewId))
                    return MissingDataUploadPayload("reviewId", "Quarantine and repair require a retained review.");
                if (!string.IsNullOrWhiteSpace(importRequest.ReviewId))
                {
                    if (importService is null)
                        return StatementConnectorsNotRegistered();
                    var verifiedScope = await intakeAuthority.ResolveAccountingScopeAsync(
                        new StatementReconciliationIntakeScopeRequest(tenant.TenantId, tenant.CompanyId, scope.FundAccountId,
                            scope.ExternalAccountId, scope.SourceInstitution, scope.PeriodStart, scope.PeriodEnd, scope.AccountingScope),
                        context.RequestAborted).ConfigureAwait(false);
                    importRequest = importRequest with { AccountingScope = verifiedScope };
                    if (importRequest.QuarantineToken is not null)
                    {
                        var staged = await importService.CommitQuarantineAsync(importRequest, context.RequestAborted).ConfigureAwait(false);
                        return Results.Json(staged, jsonOptions);
                    }
                    await importService.ValidateReviewedCommitAsync(importRequest, context.RequestAborted).ConfigureAwait(false);
                }
                var selection = context.Items[typeof(InboxSelection)] as InboxSelection;
                await using var lease = selection is null ? null :
                    await selection.Inbox.CommitLockAsync(selection.Scope, selection.Id, context.RequestAborted).ConfigureAwait(false);
                if (selection is not null && importRequest.RowDispositions.Any(r => r.Disposition == "Exclude"))
                    return MissingDataUploadPayload("rowDispositions", "A retained delivery requires every row. Request a corrected file.");
                if (selection is not null)
                    await selection.Inbox.PinAsync(selection.Scope, selection.Id, importRequest, context.RequestAborted).ConfigureAwait(false);
                var execution = await workflowService.StartAsync(
                        new StatementReconciliationReportStartCommand(
                            importRequest,
                            tenant.TenantId,
                            tenant.CompanyId),
                        context.RequestAborted)
                    .ConfigureAwait(false);
                if (execution.Workflow.Status == StatementReconciliationReportWorkflowStatusDto.Failed)
                {
                    return Results.Problem(
                        title: "Statement reconciliation report ingestion failed",
                        detail: execution.Workflow.FailureReason,
                        statusCode: StatusCodes.Status500InternalServerError);
                }

                if (execution.ImportResult is null
                    || execution.Workflow.OperationsWorkflowId is null
                    || execution.Workflow.AccountingScope is null)
                {
                    return Results.Problem(
                        title: "Statement reconciliation authority is unavailable",
                        detail: "The import was not confirmed through exact accounting scope, Operations Continuity, and canonical reconciliation casework.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                if (selection is not null)
                    await selection.Inbox.RecordRunAsync(selection.Scope, selection.Id, execution.ImportResult.RunId,
                        CancellationToken.None).ConfigureAwait(false);
                return Results.Json(
                    execution.ImportResult with
                    {
                        StatementReconciliationReportWorkflowId = execution.Workflow.WorkflowId,
                        StatementReconciliationReportStatusRoute = execution.Workflow.StatusRoute,
                        OperationsWorkflowId = execution.Workflow.OperationsWorkflowId,
                        AccountingScope = execution.Workflow.AccountingScope
                    },
                    jsonOptions);
            }
            catch (TimeoutException) when (context.Items.ContainsKey(typeof(InboxSelection)))
            {
                return Results.Conflict(new { error = "Statement commit pending. Refresh the inbox before retrying." });
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or JsonException)
            {
                return MissingDataUploadPayload("statement", ex.Message);
            }
            catch (StatementReconciliationIntakeAuthorityException ex)
            {
                return Results.Problem(
                    title: "Statement accounting authority is unavailable",
                    detail: ex.Message,
                    statusCode: string.Equals(
                        ex.Code,
                        "STATEMENT_INTAKE_AUTHORITY_UNAVAILABLE",
                        StringComparison.Ordinal)
                        ? StatusCodes.Status503ServiceUnavailable
                        : StatusCodes.Status409Conflict);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("CommitStatementImport").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementImportCommitResultDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .Produces(409)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        MapStatementFetchEndpoints(group, jsonOptions);
    }

    private static async Task<(StatementSourceDocument? Document, string? ConnectorId, IResult? Problem)> ReadStatementDocumentAsync(
        HttpRequest request,
        HttpContext context,
        StatementReconciliationReportScope? scope = null)
    {
        if (!request.HasFormContentType)
        {
            return (null, null, MissingDataUploadPayload("contentType", "Statement import requires multipart/form-data."));
        }

        var form = await request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        if (form.ContainsKey("deliveryId"))
        {
            if (scope is null)
                return (null, null, MissingDataUploadPayload("deliveryId", "Use the statement inbox to review a retained delivery."));
            return await OpenStatementDeliveryAsync(context, scope, form).ConfigureAwait(false);
        }
        var selectors = form["statementSelector"];
        if (selectors.Count > 1 || (selectors.Count == 1 && string.IsNullOrWhiteSpace(selectors[0])))
            return (null, null, MissingDataUploadPayload("statementSelector", "Supply one non-empty statement selector."));

        var file = form.Files.GetFile("file");
        if (file is null || file.Length == 0)
        {
            return (null, null, MissingDataUploadPayload("file", "Choose a non-empty statement file."));
        }

        if (file.Length > StatementConnectorMaxFileBytes)
        {
            return (null, null, MissingDataUploadPayload(
                "file",
                $"Statement import accepts files up to {FormatBytes(StatementConnectorMaxFileBytes)}."));
        }

        if (!HasAcceptedDataUploadExtension(file.FileName, StatementConnectorAcceptedExtensions))
        {
            return (null, null, MissingDataUploadPayload(
                "file",
                $"Statement import accepts {string.Join(", ", StatementConnectorAcceptedExtensions)} files."));
        }

        byte[] fileBytes;
        await using (var stream = file.OpenReadStream())
        using (var buffer = new MemoryStream((int)file.Length))
        {
            await stream.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
            fileBytes = buffer.ToArray();
        }

        var connectorId = form["connectorId"].FirstOrDefault()?.Trim();
        var document = new StatementSourceDocument(
            file.FileName,
            fileBytes,
            form["mappingProfileId"].FirstOrDefault()?.Trim(),
            form["externalAccountId"].FirstOrDefault()?.Trim())
        {
            StatementSelector = selectors.FirstOrDefault()?.Trim()
        };
        if (document.MappingProfileId is { Length: > 0 } profileId &&
            context.RequestServices.GetService<StatementMappingProfileCatalog>() is { } catalog &&
            (await catalog.FindAsync(profileId, context.RequestAborted).ConfigureAwait(false))?.Csv?.Bank is not null)
        {
            if (!Guid.TryParse(form["fundAccountId"].FirstOrDefault(), out var id) ||
                context.RequestServices.GetService<IAccountQueryService>() is not { } accounts ||
                await accounts.GetAccountAsync(id, context.RequestAborted).ConfigureAwait(false) is not
                { AccountType: AccountTypeDto.Bank, IsActive: true } account || account.AccountId != id ||
                string.IsNullOrWhiteSpace(account.BaseCurrency))
                return (null, null, EndpointHelpers.Forbidden());
            document = document with { ExpectedBankCurrency = account.BaseCurrency };
        }
        return (document, string.IsNullOrWhiteSpace(connectorId) ? null : connectorId, null);
    }

    private static StatementFetchDatasets ParseFetchDatasets(string? datasets) =>
        datasets?.Trim().ToLowerInvariant() switch
        {
            "activity" => StatementFetchDatasets.Activity,
            "positions" => StatementFetchDatasets.Positions,
            _ => StatementFetchDatasets.All
        };

    internal static IResult StatementConnectorsNotRegistered()
        => Results.Problem(
            "Statement connector services are not registered.",
            statusCode: StatusCodes.Status501NotImplemented);

    private static StatementMappingProfileDto ToProfileDto(StatementMappingProfileDocument document)
        => new(
            document.SchemaVersion,
            document.ProfileId,
            document.DisplayName,
            document.Format,
            document.Csv is null ? null : new StatementMappingProfileCsvOptionsDto(document.Csv.Delimiter, document.Csv.Quote, document.Csv.HasHeader) { Bank = document.Csv.Bank },
            document.Culture,
            document.DateFormats,
            document.Fields
                .Select(static field => new StatementMappingProfileFieldDto(field.CanonicalField, field.SourceColumn, field.Aliases, field.Required))
                .ToArray(),
            (document.ActivityCodes ?? [])
                .Select(static code => new StatementMappingProfileActivityCodeDto(code.SourceCode, code.CanonicalActivityType))
                .ToArray(),
            document.LastAcceptedFingerprint,
            document.IsBuiltIn,
            document.Notes);

    private static StatementMappingProfileDocument ToProfileDocument(StatementMappingProfileDto dto)
        => new(
            dto.SchemaVersion,
            dto.ProfileId,
            dto.DisplayName,
            dto.Format,
            dto.Csv is null ? null : new StatementProfileCsvOptions(dto.Csv.Delimiter, dto.Csv.Quote, dto.Csv.HasHeader) { Bank = dto.Csv.Bank },
            dto.Culture,
            dto.DateFormats,
            (dto.Fields ?? [])
                .Select(static field => new StatementProfileFieldMapping(field.CanonicalField, field.SourceColumn, field.Aliases, field.Required))
                .ToArray(),
            (dto.ActivityCodes ?? [])
                .Select(static code => new StatementProfileActivityCode(code.SourceCode, code.CanonicalActivityType))
                .ToArray(),
            dto.LastAcceptedFingerprint,
            IsBuiltIn: false,
            dto.Notes);

    /// <summary>
    /// Why a schedule's tolerance profile cannot be used, or null when it resolves (or when this host has
    /// no profile catalog to check against). A blank id means the default profile.
    /// </summary>
    private static async Task<string?> DescribeUnknownToleranceProfileAsync(HttpContext context, string? toleranceProfileId)
    {
        var provider = context.RequestServices.GetService<Meridian.FinancialOperations.Reconciliation.IStatementToleranceProfileProvider>();
        if (provider is null || string.IsNullOrWhiteSpace(toleranceProfileId))
        {
            return null;
        }

        try
        {
            await provider.GetProfileAsync(toleranceProfileId.Trim(), context.RequestAborted).ConfigureAwait(false);
            return null;
        }
        catch (KeyNotFoundException)
        {
            return $"Tolerance profile '{toleranceProfileId.Trim()}' does not exist. Choose an existing profile or create it under Settings → Operations first.";
        }
        catch (Meridian.FinancialOperations.Reconciliation.StatementToleranceProfileException ex)
        {
            return ex.Message;
        }
    }

    private static StatementFetchScheduleDto ToScheduleDto(StatementFetchSchedule schedule)
        => new(
            schedule.ScheduleId,
            schedule.ConnectorId,
            schedule.ExternalAccountId,
            schedule.FundAccountId,
            schedule.SourceInstitution,
            schedule.MappingProfileId,
            schedule.ToleranceProfileId,
            schedule.CadenceHours,
            schedule.Enabled,
            schedule.LastRunAtUtc,
            schedule.VisibleStatus,
            schedule.NextDueAtUtc,
            schedule.SourceKind,
            schedule.PeriodStart,
            schedule.PeriodEnd,
            schedule.AccountingScope is null
                ? null
                : new StatementReconciliationAccountingScopeDto(
                    schedule.AccountingScope.FundProfileId,
                    schedule.AccountingScope.LedgerBookId,
                    schedule.AccountingScope.AccountingPeriodId,
                    schedule.AccountingScope.AsOfDate),
            schedule.RollForward);

    internal static bool IsStatementFetchScheduleOwnedBy(
        StatementFetchSchedule schedule,
        WorkstationTenantContext tenant)
        => !string.IsNullOrWhiteSpace(schedule.TenantId)
           && !string.IsNullOrWhiteSpace(schedule.CompanyId)
           && string.Equals(schedule.TenantId.Trim(), tenant.TenantId?.Trim(), StringComparison.OrdinalIgnoreCase)
           && string.Equals(schedule.CompanyId.Trim(), tenant.CompanyId?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsMatchingLegacyStatementFetchSchedule(
        StatementFetchSchedule schedule,
        StatementFetchScheduleUpsertRequestDto request)
        => string.IsNullOrWhiteSpace(schedule.TenantId)
           && string.IsNullOrWhiteSpace(schedule.CompanyId)
           && string.Equals(schedule.ConnectorId, request.ConnectorId?.Trim(), StringComparison.OrdinalIgnoreCase)
           && string.Equals(schedule.ExternalAccountId, request.ExternalAccountId?.Trim(), StringComparison.OrdinalIgnoreCase)
           && string.Equals(schedule.FundAccountId, request.FundAccountId?.Trim(), StringComparison.OrdinalIgnoreCase)
           && string.Equals(schedule.SourceInstitution, request.SourceInstitution?.Trim(), StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// Retained margin evidence is visible only when the fund account it was imported for (an
    /// import is ownership-checked before evidence is retained) belongs to the caller, and the
    /// snapshot's external account id is one of that same fund account's identifiers. Matching on
    /// the external id alone is not enough: ids are unique only within a provider, so another
    /// tenant's evidence for a different provider can carry the same id. Evidence with no
    /// recorded fund account is never shown.
    /// </summary>
    internal static bool IsMarginEvidenceVisible(
        IReadOnlyDictionary<Guid, HashSet<string>> ownedAccountIdentifiers,
        Meridian.Ui.Shared.Services.MarginEvidenceOwner owner)
        => Guid.TryParse(owner.FundAccountId, out var fundAccountId)
           && ownedAccountIdentifiers.TryGetValue(fundAccountId, out var identifiers)
           && !string.IsNullOrWhiteSpace(owner.AccountId)
           && identifiers.Contains(owner.AccountId.Trim());

    /// <summary>
    /// The caller's tenant- and company-owned active fund accounts, each with its external
    /// identifiers (account code, custodian sub-account, bank account number or IBAN). Returns
    /// <c>null</c> (forbidden) when the tenant context or the ownership registries are unavailable.
    /// </summary>
    internal static async Task<Dictionary<Guid, HashSet<string>>?> ResolveTenantMarginAccountIdsAsync(HttpContext context)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var accounts = context.RequestServices.GetService<IAccountQueryService>();
        var tenancy = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
        if (string.IsNullOrWhiteSpace(tenant.TenantId)
            || string.IsNullOrWhiteSpace(tenant.CompanyId)
            || accounts is null
            || tenancy is null)
        {
            return null;
        }

        var activeAccounts = await accounts
            .ListAccountsAsync(accountType: null, isActive: true, currency: null, context.RequestAborted)
            .ConfigureAwait(false);
        var visible = new Dictionary<Guid, HashSet<string>>();
        var ownedFunds = new Dictionary<Guid, bool>();
        foreach (var account in activeAccounts)
        {
            if (account.FundId is not { } fundId || fundId == Guid.Empty)
                continue;

            if (!ownedFunds.TryGetValue(fundId, out var owned))
            {
                owned = await IsFundOwnedByTenantAsync(fundId, tenant, tenancy, context).ConfigureAwait(false);
                ownedFunds[fundId] = owned;
            }

            if (!owned)
                continue;

            var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            visible[account.AccountId] = identifiers;
            foreach (var externalId in new[]
                     {
                         account.AccountCode,
                         account.CustodianDetails?.SubAccountNumber,
                         account.BankDetails?.AccountNumber,
                         account.BankDetails?.Iban
                     })
            {
                if (!string.IsNullOrWhiteSpace(externalId))
                    identifiers.Add(externalId.Trim());
            }
        }

        return visible;
    }

    private static async Task<bool> IsFundOwnedByTenantAsync(
        Guid fundId,
        WorkstationTenantContext tenant,
        IFundProfileTenancyRegistry tenancy,
        HttpContext context)
    {
        FundProfileOwnership? ownership;
        try
        {
            ownership = await tenancy
                .ResolveAsync(fundId.ToString("D"), context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fail closed: an unresolvable fund contributes no visible margin accounts.
            return false;
        }

        return ownership is not null
            && ownership.IsHeldBy(tenant.TenantId)
            && !string.IsNullOrWhiteSpace(ownership.CompanyId)
            && string.Equals(ownership.CompanyId.Trim(), tenant.CompanyId!.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
