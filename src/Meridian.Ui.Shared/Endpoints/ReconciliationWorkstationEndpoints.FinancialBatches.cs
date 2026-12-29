using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Meridian.Contracts.Tenancy;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

public sealed record FinancialBatchSource(Guid FundAccountId, string SourceInstitution, string ExternalAccountId,
    string SourceKind, DateOnly PeriodStart, DateOnly PeriodEnd, string? ToleranceProfileId = null);

public sealed record FinancialBatchControlInput(string Currency, string? Symbol, string Opening, string Closing,
    string Evidence, string? GrossIncrease = null, string? GrossDecrease = null, int? Count = null)
{
    internal FinancialImportControl ToControl() => new(Currency, Symbol, Exact(Opening), Exact(Closing), Evidence,
        string.IsNullOrWhiteSpace(GrossIncrease) ? null : Exact(GrossIncrease),
        string.IsNullOrWhiteSpace(GrossDecrease) ? null : Exact(GrossDecrease), Count);

    // Decimal.TryParse rounds beyond its supported scale. Reject the input before
    // that rounding could make an out-of-balance control look balanced.
    private static decimal Exact(string text)
    {
        const NumberStyles flags = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 64
            || !decimal.TryParse(text.Trim(), flags, CultureInfo.InvariantCulture, out var amount))
            throw new ArgumentException("Enter exact decimal amounts without currency symbols or thousands separators.");
        var literal = text.Trim().TrimStart('+', '-').Split('.');
        var integer = literal[0].TrimStart('0');
        var fraction = literal.Length == 2 ? literal[1].TrimEnd('0') : "";
        var normalized = (integer.Length > 0 ? integer : "0") + (fraction.Length > 0 ? "." + fraction : "");
        if (Math.Abs(amount).ToString("0.############################", CultureInfo.InvariantCulture) != normalized)
            throw new ArgumentException("The supplied control amount exceeds the supported decimal precision.");
        return amount;
    }
}

public sealed record FinancialBatchAction(string Action, FinancialBatchSource Source, Guid BatchId = default,
    long Version = 0, Guid? Supersedes = null, FinancialBatchControlInput[]? Controls = null,
    FinancialRowDecision[]? Decisions = null, string? ScheduleId = null, long CheckpointVersion = 0,
    string? Replace = null, DateOnly SegmentStart = default, DateOnly SegmentEnd = default, int Offset = 0);

public sealed record FinancialDeliveryRelease(string ScheduleId, long Version, string Reason);

internal static partial class ReconciliationWorkstationEndpoints
{
    internal static void MapFinancialImportBatchEndpoints(RouteGroupBuilder group)
    {
        var output = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        output.Converters.Add(new IntercompanyDecimalJsonConverter());
        // Keep provider account identifiers in the request body, including on scoped reads.
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationFinancialBatches),
            (HttpContext context, FinancialBatchAction action,
            [FromServices] FinancialImportBatchService? batches,
            [FromServices] IStatementReconciliationIntakeAuthority? intake, [FromServices] IAccountQueryService? accounts,
            [FromServices] IFundProfileTenancyRegistry? registry) =>
                RunFinancialBatchActionAsync(context, action, output, false, batches, intake, accounts, registry))
            .WithName("ManageFinancialStatementBatches")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
            .RequireWorkstationTenantCompanyScope().RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationFinancialSegments), async (HttpContext context,
            [FromServices] FinancialImportBatchService? batches,
            [FromServices] IStatementReconciliationIntakeAuthority? intake, [FromServices] IAccountQueryService? accounts,
            [FromServices] IFundProfileTenancyRegistry? registry) =>
        {
            if (!HasReconciliationMutationPermission(context) || EndpointAuthorization.IsNonSessionPrincipal(context))
                return EndpointHelpers.Forbidden();
            if (!context.Request.HasFormContentType)
                return Results.BadRequest("Choose one statement file and its batch.");
            try
            {
                var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
                if (form.Files.Count != 1 || form["batch"].Count != 1
                    || JsonSerializer.Deserialize<FinancialBatchAction>(form["batch"][0]!, JsonSerializerOptions.Web)
                        is not { Action: "Stage" } action)
                    return Results.BadRequest("Choose one statement file and its batch.");
                return await RunFinancialBatchActionAsync(context, action, output, true, batches, intake, accounts, registry).ConfigureAwait(false);
            }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            {
                return Results.BadRequest("The upload or its batch reference is invalid.");
            }
        }).WithName("StageFinancialStatementSegment")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
            .RequireWorkstationTenantCompanyScope().RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementFetchRelease), ReleaseFinancialDeliveryAsync)
            .WithName("ReleaseFailedStatementFetch")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
            .RequireWorkstationTenantCompanyScope().RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static async Task<IResult> RunFinancialBatchActionAsync(HttpContext context, FinancialBatchAction action,
        JsonSerializerOptions output, bool upload, FinancialImportBatchService? batches,
            IStatementReconciliationIntakeAuthority? intake, IAccountQueryService? accounts,
            IFundProfileTenancyRegistry? registry)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!HasReconciliationMutationPermission(context) || EndpointAuthorization.IsNonSessionPrincipal(context)
            || string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId) || string.IsNullOrWhiteSpace(tenant.Actor))
            return EndpointHelpers.Forbidden();
        if (batches is null || intake is null || accounts is null || registry is null)
            return StatementConnectorsNotRegistered();
        var ct = context.RequestAborted;
        var source = action.Source;
        if (source == null || source.FundAccountId == Guid.Empty || string.IsNullOrWhiteSpace(source.SourceInstitution)
            || string.IsNullOrWhiteSpace(source.ExternalAccountId) || source.PeriodStart == default
            || source.PeriodEnd < source.PeriodStart || action.Decisions?.Length > 100 || action.Controls?.Any(c => c is null) == true)
            return Results.BadRequest("Choose a valid account, source and accounting period.");
        try
        {
            if (action.Action is "Create" or "Publish"
                && await DescribeUnknownToleranceProfileAsync(context, source.ToleranceProfileId).ConfigureAwait(false) is { } toleranceIssue)
                return Results.BadRequest(toleranceIssue);
            var accounting = await intake.ResolveAccountingScopeAsync(new(tenant.TenantId, tenant.CompanyId,
                source.FundAccountId.ToString("D"), source.ExternalAccountId, source.SourceInstitution, source.PeriodStart,
                source.PeriodEnd)
            { AllowClosedPeriodForRetainedWorkflow = !upload && action.Action is "List" or "Rows" }, ct).ConfigureAwait(false);
            if (!await OwnsCoverageAsync(context, registry, accounting.FundProfileId).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var account = await accounts.GetAccountAsync(source.FundAccountId, ct).ConfigureAwait(false);
            if (account?.EntityId is not Guid entity)
                return EndpointHelpers.Forbidden();
            var scope = new CloseReadinessScopeDto(accounting.FundProfileId, accounting.LedgerBookId,
                source.FundAccountId, entity.ToString("D"), accounting.AccountingPeriodId.ToString("D"));
            var subject = new FinancialImportSubject(tenant.TenantId, tenant.CompanyId, scope, source.PeriodStart,
                source.PeriodEnd, source.SourceInstitution, source.ExternalAccountId, source.SourceKind, source.ToleranceProfileId);

            if (upload)
            {
                var (document, connector, problem) = await ReadStatementDocumentAsync(context.Request, context).ConfigureAwait(false);
                if (problem != null)
                    return problem;
                var staged = await batches.StageAsync(subject, action.BatchId, action.Version, document!, connector,
                    action.SegmentStart, action.SegmentEnd, action.Replace, tenant.Actor, ct).ConfigureAwait(false);
                return Results.Json(staged, output);
            }

            var id = action.BatchId;
            var version = action.Version;
            object result = action.Action switch
            {
                "List" => await batches.ListAsync(subject, ct).ConfigureAwait(false),
                "Rows" => await batches.RowsAsync(subject, id, version, action.Offset, 50, ct).ConfigureAwait(false),
                "Create" => await batches.CreateAsync(subject, id, action.Supersedes, tenant.Actor, ct).ConfigureAwait(false),
                "Schedule" when !string.IsNullOrWhiteSpace(action.ScheduleId) =>
                    await batches.StageScheduleAsync(subject, id, version, action.ScheduleId, action.CheckpointVersion,
                        action.Replace, tenant.Actor, ct).ConfigureAwait(false),
                "Validate" => await batches.ValidateAsync(subject, id, version,
                    (action.Controls ?? []).Select(c => c.ToControl()).ToArray(), action.Decisions ?? [], tenant.Actor, ct).ConfigureAwait(false),
                "Publish" => await batches.PublishAsync(subject, id, version, tenant.Actor, ct).ConfigureAwait(false),
                "Cancel" => await batches.CancelAsync(subject, id, version, tenant.Actor, ct).ConfigureAwait(false),
                _ => throw new ArgumentException("Select a valid batch operation.")
            };
            return Results.Json(result, output);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (StatementReconciliationIntakeAuthorityException e)
        {
            return e.Code is "STATEMENT_ACCOUNT_NOT_AUTHORIZED" or "STATEMENT_FUND_NOT_AUTHORIZED"
                ? EndpointHelpers.Forbidden() : Results.Conflict("Verify that the account belongs to the primary book and the dates match an open ledger period.");
        }
        catch (Exception e) when (e is ArgumentException or InvalidDataException)
        {
            return Results.BadRequest(e.Message);
        }
        catch (StatementSecurityMasterUnavailableException e)
        {
            return Results.Problem(e.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict("Refresh the account history. Verify the current batch version, source mapping and unresolved findings before retrying.");
        }
    }

    private static async Task<IResult> ReleaseFinancialDeliveryAsync(HttpContext context, FinancialDeliveryRelease action,
        [FromServices] StatementFetchCheckpointService? checkpoints, [FromServices] IStatementFetchScheduleStore? schedules,
        [FromServices] IStatementFetchIngestionAuthority? intake, [FromServices] IFundProfileTenancyRegistry? registry)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!HasReconciliationMutationPermission(context) || EndpointAuthorization.IsNonSessionPrincipal(context)
            || string.IsNullOrWhiteSpace(tenant.Actor))
            return EndpointHelpers.Forbidden();
        if (checkpoints is null || schedules is null || intake is null || registry is null)
            return StatementConnectorsNotRegistered();
        var ct = context.RequestAborted;
        var schedule = (await schedules.ListAsync(ct).ConfigureAwait(false)).SingleOrDefault(s => s.ScheduleId == action.ScheduleId);
        if (schedule?.AccountingScope is not { } scope || schedule.PeriodStart is not { } start || schedule.PeriodEnd is not { } end
            || !IsStatementFetchScheduleOwnedBy(schedule, tenant) || !await OwnsCoverageAsync(context, registry, scope.FundProfileId).ConfigureAwait(false))
            return EndpointHelpers.Forbidden();
        try
        {
            var verified = await intake.AuthorizeAsync(new(schedule.TenantId!, schedule.CompanyId!, schedule.FundAccountId,
                schedule.ExternalAccountId, schedule.SourceInstitution, start, end, scope), ct).ConfigureAwait(false);
            if (verified != scope)
                return EndpointHelpers.Forbidden();
            return Results.Ok(await checkpoints.ReleaseAsync(schedule, action.Version, tenant.Actor, action.Reason, ct).ConfigureAwait(false));
        }
        catch (ArgumentException)
        {
            return Results.BadRequest("Record a reason before releasing the retained delivery.");
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict("Refresh the schedule and verify that this delivery has failed and can be replaced.");
        }
    }
}
