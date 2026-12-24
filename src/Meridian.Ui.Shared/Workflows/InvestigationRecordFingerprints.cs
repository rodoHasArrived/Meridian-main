using System.Globalization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Reporting;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>What reading one page's record returned.</summary>
public enum InvestigationRecordReadOutcome
{
    /// <summary>The record was read; <see cref="InvestigationRecordRead.Fingerprint"/> holds its version and state.</summary>
    Found,

    /// <summary>The record is not found, or is not visible to the caller under the same rules as its own page.</summary>
    NotVisible,

    /// <summary>The source could not be read now (not registered, or it failed). Nothing is known.</summary>
    Unavailable
}

public readonly record struct InvestigationRecordRead(InvestigationRecordReadOutcome Outcome, string? Fingerprint);

/// <summary>
/// Recognises the record a workstation route shows and reads that record's version and state, so an
/// investigation can say whether a page's record changed after the page was added. Each read applies
/// the same permission and scope rules as the record's own read endpoint, and the fingerprint carries
/// only a version and a state name, never the record's content.
/// </summary>
public static class InvestigationRecordFingerprints
{
    public const string InstrumentType = "Instrument";
    public const string ReconciliationCaseType = "ReconciliationCase";
    public const string ReportRunType = "ReportRun";

    private const string InstrumentPathPrefix = "/records/instrument/";
    private const string ReconciliationPath = "/accounting/reconciliation";
    private const string ReportRunPath = "/reporting/runs/detail";

    private static readonly UserPermission[] SecurityMasterPermissions =
        [UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster];

    // Mirrors GET /api/workstation/reconciliation/break-queue/{breakId}.
    private static readonly UserPermission[] ReconciliationCasePermissions =
        [UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster,
         UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance];

    /// <summary>The record a route shows, or null when the route is not one whose record can be checked.</summary>
    public static InvestigationRecordReferenceDto? Recognize(string route)
    {
        if (string.IsNullOrWhiteSpace(route) || route[0] != '/')
        {
            return null;
        }

        var hashIndex = route.IndexOf('#', StringComparison.Ordinal);
        var withoutHash = hashIndex >= 0 ? route[..hashIndex] : route;
        var queryIndex = withoutHash.IndexOf('?', StringComparison.Ordinal);
        var path = queryIndex >= 0 ? withoutHash[..queryIndex] : withoutHash;
        var query = queryIndex >= 0 ? QueryHelpers.ParseQuery(withoutHash[queryIndex..]) : null;

        if (path.StartsWith(InstrumentPathPrefix, StringComparison.Ordinal))
        {
            var segment = Uri.UnescapeDataString(path[InstrumentPathPrefix.Length..].TrimEnd('/'));
            return Guid.TryParse(segment, out var securityId)
                ? new InvestigationRecordReferenceDto(InstrumentType, securityId.ToString("D"))
                : null;
        }

        if (string.Equals(path, ReconciliationPath, StringComparison.Ordinal)
            && query is not null && query.TryGetValue("reconciliationBreak", out var breakIds)
            && breakIds.Count == 1 && !string.IsNullOrWhiteSpace(breakIds[0]))
        {
            return new InvestigationRecordReferenceDto(ReconciliationCaseType, breakIds[0]!.Trim());
        }

        if (string.Equals(path, ReportRunPath, StringComparison.Ordinal)
            && query is not null && query.TryGetValue("runId", out var runIds)
            && runIds.Count == 1 && !string.IsNullOrWhiteSpace(runIds[0]))
        {
            return new InvestigationRecordReferenceDto(ReportRunType, runIds[0]!.Trim());
        }

        return null;
    }

    /// <summary>Reads the record's current version and state as the caller.</summary>
    public static async Task<InvestigationRecordRead> ReadAsync(
        HttpContext context,
        InvestigationRecordReferenceDto record,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            return record.RecordType switch
            {
                InstrumentType => await ReadInstrumentAsync(context, record.RecordId, ct).ConfigureAwait(false),
                ReconciliationCaseType => await ReadCaseAsync(context, record.RecordId, ct).ConfigureAwait(false),
                ReportRunType => await ReadReportRunAsync(context, record.RecordId, ct).ConfigureAwait(false),
                _ => new InvestigationRecordRead(InvestigationRecordReadOutcome.Unavailable, null)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("InvestigationRecordFingerprints")
                .LogWarning("Investigation record check for {RecordType} unavailable ({ErrorType}).", record.RecordType, ex.GetType().Name);
            return new InvestigationRecordRead(InvestigationRecordReadOutcome.Unavailable, null);
        }
    }

    /// <summary>Compares a page's captured fingerprint with the record as the caller can read it now.</summary>
    public static InvestigationPageFreshnessDto Compare(InvestigationPageDto page, InvestigationRecordRead? current)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Record is null)
        {
            return new(page.Route, "NotCheckable",
                "This page shows no record the host can check, so changes are not tracked.", null, null);
        }

        if (current is not { } read)
        {
            return new(page.Route, "Unavailable", "The record was not checked.", page.Fingerprint, null);
        }

        return read.Outcome switch
        {
            InvestigationRecordReadOutcome.NotVisible => new(page.Route, "NoLongerAvailable",
                "The record is not found, or is no longer visible to you.", page.Fingerprint, null),
            InvestigationRecordReadOutcome.Unavailable => new(page.Route, "Unavailable",
                "The record's source could not be read now. Nothing is known about whether it changed.", page.Fingerprint, null),
            _ when page.Fingerprint is null => new(page.Route, "NotCheckable",
                "No version was captured when this page was added, so a change cannot be detected.", null, read.Fingerprint),
            _ when string.Equals(page.Fingerprint, read.Fingerprint, StringComparison.Ordinal) => new(page.Route, "Unchanged",
                "The record has the same version and state as when the page was added.", page.Fingerprint, read.Fingerprint),
            _ => new(page.Route, "Changed",
                $"The record changed since the page was added ({Describe(page.Fingerprint)} then, {Describe(read.Fingerprint)} now).",
                page.Fingerprint, read.Fingerprint)
        };
    }

    private static string Describe(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint))
        {
            return "unknown";
        }

        var parts = fingerprint.Split('|', 2);
        return parts.Length == 2 ? $"{parts[1]}, {parts[0]}" : fingerprint;
    }

    private static string Fingerprint(long version, string state) =>
        $"v{version.ToString(CultureInfo.InvariantCulture)}|{state}";

    private static async Task<InvestigationRecordRead> ReadInstrumentAsync(HttpContext context, string recordId, CancellationToken ct)
    {
        if (!EndpointAuthorization.HasAnyPermission(context, SecurityMasterPermissions) || !Guid.TryParse(recordId, out var securityId))
        {
            return new(InvestigationRecordReadOutcome.NotVisible, null);
        }

        var service = context.RequestServices.GetService<ISecurityMasterQueryService>();
        if (service is null)
        {
            return new(InvestigationRecordReadOutcome.Unavailable, null);
        }

        var detail = await service.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        return detail is null
            ? new(InvestigationRecordReadOutcome.NotVisible, null)
            : new(InvestigationRecordReadOutcome.Found, Fingerprint(detail.Version, detail.Status.ToString()));
    }

    private static async Task<InvestigationRecordRead> ReadCaseAsync(HttpContext context, string breakId, CancellationToken ct)
    {
        if (!EndpointAuthorization.HasAnyPermission(context, ReconciliationCasePermissions)
            || !WorkstationEndpoints.TryResolveInvestigationCaseScope(context, out var scope))
        {
            return new(InvestigationRecordReadOutcome.NotVisible, null);
        }

        var repository = context.RequestServices.GetService<IReconciliationBreakQueueRepository>();
        if (repository is null)
        {
            return new(InvestigationRecordReadOutcome.Unavailable, null);
        }

        var item = await repository.GetByIdAsync(scope, breakId, ct).ConfigureAwait(false);
        return item is null
            ? new(InvestigationRecordReadOutcome.NotVisible, null)
            : new(InvestigationRecordReadOutcome.Found, Fingerprint(item.Version, item.Status.ToString()));
    }

    private static async Task<InvestigationRecordRead> ReadReportRunAsync(HttpContext context, string runId, CancellationToken ct)
    {
        if (!FundStructureEndpoints.TryResolveReportingGovernanceCaller(context, out var caller, out _) || caller is null)
        {
            return new(InvestigationRecordReadOutcome.NotVisible, null);
        }

        var coordinator = context.RequestServices.GetService<IReportingGovernanceEndpointCoordinator>();
        if (coordinator is null)
        {
            return new(InvestigationRecordReadOutcome.Unavailable, null);
        }

        try
        {
            var run = await coordinator.GetAsync(runId, caller, ct).ConfigureAwait(false);
            return new(InvestigationRecordReadOutcome.Found, Fingerprint(run.Version, run.GovernanceState.ToString()));
        }
        catch (Exception ex) when (ex is ReportingGovernanceNotFoundException or ReportingGovernanceAuthorizationException)
        {
            return new(InvestigationRecordReadOutcome.NotVisible, null);
        }
    }
}
