using System.Security.Cryptography;
using System.Text;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Reporting.ReadModels;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Coordinates report-pack delivery attempts, retained packages, and artifact access.
/// </summary>
public sealed partial class ReportPackDeliveryService
{
    private static readonly TimeSpan PackageAccessWindow = TimeSpan.FromDays(14);
    private readonly ReportPackWorkflowService _workflowService;
    private readonly IReportPackDeliveryRecordStore? _store;
    private readonly FileReportPackDeliveryRecordStore? _artifactContentStore;
    private readonly List<ReportPackDeliveryAttemptDto> _attempts;
    private readonly object _gate = new();

    public ReportPackDeliveryService(
        ReportPackWorkflowService workflowService,
        IReportPackDeliveryRecordStore? store = null)
    {
        _workflowService = workflowService ?? throw new ArgumentNullException(nameof(workflowService));
        _store = store;
        _artifactContentStore = store as FileReportPackDeliveryRecordStore;
        _attempts = _store?.Load().ToList() ?? [];
    }

    public IReadOnlyList<ReportPackDeliveryAttemptDto> ListAttempts(int limit = 100)
    {
        lock (_gate)
        {
            return OrderNewestFirst(_attempts)
                .Take(Math.Clamp(limit, 1, 500))
                .ToArray();
        }
    }

    /// <summary>
    /// Every retained attempt, newest first, across all tenants. Callers must apply an access filter
    /// before any limit and must not return the result directly.
    /// </summary>
    internal IReadOnlyList<ReportPackDeliveryAttemptDto> ListAllAttempts()
    {
        lock (_gate)
        {
            return OrderNewestFirst(_attempts);
        }
    }

    internal static IReadOnlyList<ReportPackDeliveryAttemptDto> OrderNewestFirst(
        IEnumerable<ReportPackDeliveryAttemptDto> attempts) =>
        attempts
            .OrderByDescending(static attempt => attempt.AttemptedAtUtc)
            .ThenBy(static attempt => attempt.ReportId)
            .ThenBy(static attempt => attempt.DistributionId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public IReadOnlyList<ReportPackDeliveryAttemptDto> GetHistory(Guid reportId, int limit = 100)
    {
        lock (_gate)
        {
            return _attempts
                .Where(attempt => attempt.ReportId == reportId)
                .OrderByDescending(static attempt => attempt.AttemptedAtUtc)
                .ThenBy(static attempt => attempt.DistributionId, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Clamp(limit, 1, 500))
                .ToArray();
        }
    }

    public ReportPackDeliveryPackageDto GetPackage(Guid reportId, Guid attemptId, string? token)
    {
        var attempt = GetDeliveredAttempt(reportId, attemptId)
            ?? throw new KeyNotFoundException("delivery package not found");
        EnsureValidPackageToken(attempt, token);
        EnsureDeliverablePackage(attempt.Package!);
        return attempt.Package!;
    }

    public ReportPackDeliveryPackageDto GetPortalPackage(string packageId, string? token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ReportPackDeliveryAttemptDto? attempt;
        lock (_gate)
        {
            attempt = _attempts.FirstOrDefault(item =>
                item.Package is not null
                && string.Equals(item.Package.PackageId, packageId.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (attempt is null)
        {
            throw new KeyNotFoundException("delivery package not found");
        }

        EnsureValidPackageToken(attempt, token);
        EnsureDeliverablePackage(attempt.Package!);
        return attempt.Package!;
    }

    public ReportPackDeliveryArtifactContent GetArtifact(Guid reportId, Guid attemptId, string artifactName, string? token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactName);
        var attempt = GetDeliveredAttempt(reportId, attemptId)
            ?? throw new KeyNotFoundException("delivery package not found");
        EnsureValidPackageToken(attempt, token);
        var package = attempt.Package!;
        EnsureDeliverablePackage(package);
        var artifact = package.Artifacts.FirstOrDefault(item =>
            string.Equals(item.ArtifactName, artifactName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (artifact is null)
        {
            throw new KeyNotFoundException("delivery artifact not found");
        }

        byte[] content;
        if (!TryGetRetainedArtifactContent(artifact.RetainedPath, out content))
        {
            var writer = ReportPackFormatWriter.Resolve(artifact.Format);
            var file = new ReportPackFile(package.PackageId, package.DistributionId, artifact.ArtifactName,
                artifact.Format, artifact.RetainedPath, artifact.VersionStamp, writer.Format.ContentType);
            var document = ReportPackDocumentBuilder.FromRetained(file, package);
            content = writer.Render(document);
            if (artifact.Format == GovernanceReportArtifactFormatDto.Pdf && !MatchesArtifact(artifact, content))
            {
                // Old metadata-only packages used the issuing host's native line endings.
                content = ReportPackFormatWriter.RenderLegacyPdf(document, Environment.NewLine);
                if (!MatchesArtifact(artifact, content))
                    content = ReportPackFormatWriter.RenderLegacyPdf(document, Environment.NewLine == "\n" ? "\r\n" : "\n");
            }
            try
            {
                EnsureArtifactIntegrity(artifact, content);
            }
            catch (InvalidDataException ex) when (artifact.Format == GovernanceReportArtifactFormatDto.Xlsx)
            {
                throw new InvalidDataException(
                    $"Legacy delivery artifact '{artifact.ArtifactName}' does not retain its original XLSX bytes "
                    + "and cannot be reproduced with the recorded size and SHA-256 checksum. "
                    + "Invalidate this package and re-deliver it before download.",
                    ex);
            }
        }
        else
        {
            EnsureArtifactIntegrity(artifact, content);
        }

        return new ReportPackDeliveryArtifactContent(
            artifact.ArtifactName,
            artifact.ContentType,
            content);
    }

    public ReportPackDeliveryAttemptDto Deliver(Guid reportId, ReportPackDeliveryRequestDto request, string fallbackActor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DistributionId);
        EnsureHumanOrigin(request.ActionOrigin, "publish reports");
        var actor = ResolveActor(request.Actor, fallbackActor);
        return AppendAttempt(
            reportId,
            request.DistributionId,
            ReportPackDeliveryStateDto.Delivered,
            actor,
            request.DeliveryReference,
            request.Note,
            failureReason: null,
            request.EvidenceLinks,
            request.Formats,
            request.DeliveryMode);
    }

    public ReportPackDeliveryAttemptDto DeliverReportingRun(
        ReportingOutputManifest manifest,
        ReportingScheduleDeliveryTargetDto target,
        string fallbackActor)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.DistributionId);

        if (manifest.Status != ReportingRunStatus.Released)
        {
            throw new InvalidOperationException(
                $"Reporting run '{manifest.RunId}' is {manifest.Status} and cannot be delivered. Only Released runs may enter distribution.");
        }

        var actor = ResolveActor(null, fallbackActor);
        var policy = ReportPackRunReadService.ResolveDistributionPolicy(target.DistributionId);
        lock (_gate)
        {
            var reportId = BuildReportingRunReportId(manifest.RunId);
            var normalizedDistributionId = policy.DistributionId;
            var attemptNumber = _attempts.Count(attempt =>
                string.Equals(attempt.DeliveryReference, BuildReportingRunDeliveryReference(manifest, normalizedDistributionId), StringComparison.OrdinalIgnoreCase)
                || (attempt.ReportId == reportId
                    && string.Equals(attempt.DistributionId, normalizedDistributionId, StringComparison.OrdinalIgnoreCase))) + 1;
            var attemptId = Guid.NewGuid();
            var reference = BuildReportingRunDeliveryReference(manifest, normalizedDistributionId);
            var packageBuild = BuildDeliveryPackage(manifest, policy, reportId, attemptId, attemptNumber, target.Formats, target.DeliveryMode);
            var package = packageBuild.Package;
            var packageEvidenceLinks = BuildArtifactEvidenceLinks(package.Artifacts, "reporting-run-delivery");
            var attempt = new ReportPackDeliveryAttemptDto(
                attemptId,
                reportId,
                normalizedDistributionId,
                policy.Recipient,
                policy.RecipientRole,
                policy.Channel,
                ReportPackDeliveryStateDto.Delivered,
                DateTimeOffset.UtcNow,
                actor,
                attemptNumber,
                reference,
                NormalizeOptional(target.Note) ?? $"Scheduled reporting-run delivery for {manifest.TemplateId}.",
                FailureReason: null,
                EvidenceLinks: packageEvidenceLinks,
                Package: package);
            PersistCandidateAttempts(
                _attempts.Append(attempt).ToArray(),
                packageBuild.Artifacts);
            _attempts.Add(attempt);
            return attempt;
        }
    }

    public ReportPackDeliveryAttemptDto RecordFailure(Guid reportId, ReportPackDeliveryFailureRequestDto request, string fallbackActor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DistributionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FailureReason);
        EnsureHumanOrigin(request.ActionOrigin, "record delivery failures");
        var actor = ResolveActor(request.Actor, fallbackActor);
        return AppendAttempt(
            reportId,
            request.DistributionId,
            ReportPackDeliveryStateDto.Failed,
            actor,
            request.DeliveryReference,
            request.Note,
            request.FailureReason,
            request.EvidenceLinks,
            formats: null,
            deliveryMode: null);
    }

    public static IReadOnlyList<string> ValidateDeliverablePackage(ReportPackDeliveryAttemptDto? attempt)
    {
        if (attempt is null)
        {
            return ["No delivery attempt is available."];
        }

        if (attempt.State != ReportPackDeliveryStateDto.Delivered)
        {
            return [$"Delivery attempt is {attempt.State}; only delivered attempts have retained packages."];
        }

        return attempt.Package is null
            ? ["Delivered attempt does not include a retained package."]
            : ValidateDeliverablePackage(attempt.Package);
    }

    private ReportPackDeliveryAttemptDto AppendAttempt(
        Guid reportId,
        string distributionId,
        ReportPackDeliveryStateDto state,
        string actor,
        string? deliveryReference,
        string? note,
        string? failureReason,
        IReadOnlyList<ReportPackEvidenceLinkDto>? evidenceLinks,
        IReadOnlyList<GovernanceReportArtifactFormatDto>? formats,
        ReportPackDeliveryModeDto? deliveryMode)
    {
        var record = _workflowService.GetRecord(reportId)
            ?? throw new KeyNotFoundException("report pack not found");
        if (record.State is not (ReportPackWorkflowStateDto.Published or ReportPackWorkflowStateDto.Restated))
        {
            throw new InvalidOperationException("Report-pack delivery requires a published or restated workflow record.");
        }

        var policy = ReportPackRunReadService.ResolveDistributionPolicy(distributionId);
        lock (_gate)
        {
            var normalizedDistributionId = policy.DistributionId;
            var attemptNumber = _attempts.Count(attempt =>
                attempt.ReportId == reportId
                && string.Equals(attempt.DistributionId, normalizedDistributionId, StringComparison.OrdinalIgnoreCase)) + 1;
            var attemptId = Guid.NewGuid();
            var reference = string.IsNullOrWhiteSpace(deliveryReference)
                ? $"delivery:{normalizedDistributionId}:{reportId:N}:{attemptNumber}"
                : deliveryReference.Trim();
            var requestEvidenceLinks = NormalizeEvidenceLinks(evidenceLinks);
            var packageBuild = state == ReportPackDeliveryStateDto.Delivered
                ? BuildDeliveryPackage(record, policy, attemptId, attemptNumber, formats, deliveryMode, requestEvidenceLinks)
                : null;
            var package = packageBuild?.Package;
            var packageEvidenceLinks = package is null
                ? []
                : BuildArtifactEvidenceLinks(package.Artifacts, "report-pack-delivery");
            var attempt = new ReportPackDeliveryAttemptDto(
                attemptId,
                reportId,
                normalizedDistributionId,
                policy.Recipient,
                policy.RecipientRole,
                policy.Channel,
                state,
                DateTimeOffset.UtcNow,
                actor,
                attemptNumber,
                reference,
                NormalizeOptional(note),
                NormalizeOptional(failureReason),
                NormalizeEvidenceLinks(requestEvidenceLinks.Concat(packageEvidenceLinks).ToArray()),
                package);
            PersistCandidateAttempts(
                _attempts.Append(attempt).ToArray(),
                packageBuild?.Artifacts ?? []);
            _attempts.Add(attempt);
            return attempt;
        }
    }

    private static string ResolveActor(string? requestActor, string fallbackActor)
    {
        var actor = string.IsNullOrWhiteSpace(requestActor) ? fallbackActor : requestActor.Trim();
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        return actor;
    }

    private void PersistCandidateAttempts(
        IReadOnlyList<ReportPackDeliveryAttemptDto> candidateAttempts,
        IReadOnlyList<DeliveryArtifactBuild> artifacts)
    {
        if (_artifactContentStore is not null)
        {
            var artifactContents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var artifactBuild in artifacts)
            {
                EnsureArtifactIntegrity(artifactBuild.Artifact, artifactBuild.Content);
                artifactContents.Add(
                    artifactBuild.Artifact.RetainedPath,
                    artifactBuild.Content);
            }

            _artifactContentStore.Save(candidateAttempts, artifactContents);
            return;
        }

        _store?.Save(candidateAttempts);
    }

    private bool TryGetRetainedArtifactContent(string retainedPath, out byte[] content)
    {
        if (_artifactContentStore is null)
        {
            content = [];
            return false;
        }

        return _artifactContentStore.TryLoadArtifact(retainedPath, out content);
    }

    private sealed record DeliveryArtifactBuild(
        ReportPackDeliveryArtifactDto Artifact,
        byte[] Content);

    private sealed record DeliveryPackageBuild(
        ReportPackDeliveryPackageDto Package,
        IReadOnlyList<DeliveryArtifactBuild> Artifacts);

    private static DeliveryPackageBuild BuildDeliveryPackage(
        ReportPackWorkflowRecordDto record,
        ReportPackRunReadService.ReportPackDistributionPolicy policy,
        Guid attemptId,
        int attemptNumber,
        IReadOnlyList<GovernanceReportArtifactFormatDto>? requestedFormats,
        ReportPackDeliveryModeDto? requestedMode,
        IReadOnlyList<ReportPackEvidenceLinkDto> requestEvidenceLinks)
    {
        var formats = NormalizeFormats(requestedFormats);
        var mode = requestedMode ?? InferDeliveryMode(policy.Channel);
        var packageId = $"pkg-{record.ReportId:N}-{policy.DistributionId}-{attemptNumber}";
        var retainedManifestPath = $"workstation/reporting/deliveries/{record.ReportId:N}/{policy.DistributionId}/{attemptNumber}/manifest.json";
        var token = BuildSecureToken(record.ReportId, policy.DistributionId, attemptId);
        var createdAtUtc = DateTimeOffset.UtcNow;
        var accessExpiresAtUtc = BuildAccessExpiry(createdAtUtc);
        var artifactBuilds = formats
            .Select(format => BuildArtifact(record, policy, packageId, attemptId, token, format))
            .ToArray();
        var artifacts = artifactBuilds.Select(static build => build.Artifact).ToArray();
        var artifactEvidenceLinks = BuildArtifactEvidenceLinks(artifacts, "report-pack-delivery");
        var deliveryEvidencePacket = BuildDeliveryEvidencePacket(
            record,
            policy,
            packageId,
            mode,
            createdAtUtc,
            artifacts,
            requestEvidenceLinks,
            artifactEvidenceLinks,
            record.Publication?.BrandingTheme);
        var secureLink = mode switch
        {
            ReportPackDeliveryModeDto.EmailLink => UiApiRoutes.WithQuery(
                UiApiRoutes.WithParam(
                    UiApiRoutes.WithParam(UiApiRoutes.ReportingPackWorkflowDeliveryPackage, "reportId", record.ReportId.ToString("D")),
                    "attemptId",
                    attemptId.ToString("D")),
                $"token={Uri.EscapeDataString(token)}"),
            ReportPackDeliveryModeDto.SecurePortal => UiApiRoutes.WithQuery(
                UiApiRoutes.WithParam(UiApiRoutes.ReportingPackDeliveryPortalPackage, "packageId", packageId),
                $"token={Uri.EscapeDataString(token)}"),
            ReportPackDeliveryModeDto.EvidenceVault => retainedManifestPath,
            _ => $"/reporting/report-packs/{record.ReportId:D}/packages/{packageId}"
        };
        var portalRoute = $"/reporting/report-packs/{record.ReportId:D}/packages/{packageId}";

        var package = new ReportPackDeliveryPackageDto(
            packageId,
            record.ReportId,
            policy.DistributionId,
            mode,
            secureLink,
            portalRoute,
            formats,
            artifacts,
            createdAtUtc,
            retainedManifestPath,
            record.Publication?.EvidenceHash,
            BuildIntegritySummary(artifacts, record.Publication?.EvidenceHash),
            PublicationManifestId: record.Publication?.ManifestId,
            PublicationRetainedManifestPath: record.Publication?.RetainedManifestPath,
            PublicationSignedOffBy: record.Publication?.SignedOffBy,
            PublicationSignedOffRole: record.Publication?.SignedOffRole,
            PublicationSignOffReason: record.Publication?.SignOffReason,
            PublicationSignOffContext: record.Publication?.SignOffContext,
            PublicationSignedOffAtUtc: record.Publication?.SignedOffAt,
            PublicationEvidenceLinks: record.Publication?.EvidenceLinks,
            LineProvenance: record.LineProvenance,
            RestatementReasonCode: record.Restatement?.ReasonCode,
            RestatementPriorVersionReportId: record.Restatement?.PriorVersionReportId,
            RestatementApprover: record.Restatement?.Approver,
            RestatementChangedLines: record.Restatement?.ChangedLines,
            RestatementEvidenceLinks: record.Restatement?.EvidenceLinks,
            DeliveryEvidencePacket: deliveryEvidencePacket,
            BrandingTheme: record.Publication?.BrandingTheme,
            DeliveryAccessSummary: BuildDeliveryAccessSummary(mode, secureLink, portalRoute),
            DeliveryChannelSummary: BuildDeliveryChannelSummary(mode, policy),
            DownloadSummary: BuildDeliveryDownloadSummary(artifacts, retainedManifestPath),
            AccessExpiresAtUtc: accessExpiresAtUtc,
            AccessLinks: BuildDeliveryAccessLinks(mode, secureLink, portalRoute, retainedManifestPath, accessExpiresAtUtc, artifacts),
            Notifications: BuildDeliveryNotifications(mode, policy, packageId, secureLink, portalRoute, createdAtUtc, accessExpiresAtUtc));
        return new DeliveryPackageBuild(package, artifactBuilds);
    }

    private static DeliveryPackageBuild BuildDeliveryPackage(
        ReportingOutputManifest manifest,
        ReportPackRunReadService.ReportPackDistributionPolicy policy,
        Guid reportId,
        Guid attemptId,
        int attemptNumber,
        IReadOnlyList<GovernanceReportArtifactFormatDto>? requestedFormats,
        ReportPackDeliveryModeDto? requestedMode)
    {
        var formats = NormalizeFormats(requestedFormats);
        var mode = requestedMode ?? InferDeliveryMode(policy.Channel);
        var packageId = $"pkg-{reportId:N}-{policy.DistributionId}-{attemptNumber}";
        var retainedManifestPath = $"workstation/reporting/runs/{Uri.EscapeDataString(manifest.RunId)}/deliveries/{policy.DistributionId}/{attemptNumber}/manifest.json";
        var token = BuildSecureToken(reportId, policy.DistributionId, attemptId);
        var createdAtUtc = DateTimeOffset.UtcNow;
        var accessExpiresAtUtc = BuildAccessExpiry(createdAtUtc);
        var artifactBuilds = formats
            .Select(format => BuildArtifact(manifest, policy, reportId, packageId, attemptId, token, format))
            .ToArray();
        var artifacts = artifactBuilds.Select(static build => build.Artifact).ToArray();
        var artifactEvidenceLinks = BuildArtifactEvidenceLinks(artifacts, "reporting-run-delivery");
        var deliveryEvidencePacket = BuildReportingRunDeliveryEvidencePacket(
            manifest,
            policy,
            reportId,
            packageId,
            mode,
            createdAtUtc,
            artifacts,
            artifactEvidenceLinks);
        var secureLink = mode switch
        {
            ReportPackDeliveryModeDto.EmailLink => UiApiRoutes.WithQuery(
                UiApiRoutes.WithParam(
                    UiApiRoutes.WithParam(UiApiRoutes.ReportingPackWorkflowDeliveryPackage, "reportId", reportId.ToString("D")),
                    "attemptId",
                    attemptId.ToString("D")),
                $"token={Uri.EscapeDataString(token)}"),
            ReportPackDeliveryModeDto.SecurePortal => UiApiRoutes.WithQuery(
                UiApiRoutes.WithParam(UiApiRoutes.ReportingPackDeliveryPortalPackage, "packageId", packageId),
                $"token={Uri.EscapeDataString(token)}"),
            ReportPackDeliveryModeDto.EvidenceVault => retainedManifestPath,
            _ => $"/reporting/runs/{Uri.EscapeDataString(manifest.RunId)}/packages/{packageId}"
        };
        var portalRoute = $"/reporting/runs/{Uri.EscapeDataString(manifest.RunId)}/packages/{packageId}";

        var package = new ReportPackDeliveryPackageDto(
            packageId,
            reportId,
            policy.DistributionId,
            mode,
            secureLink,
            portalRoute,
            formats,
            artifacts,
            createdAtUtc,
            retainedManifestPath,
            PublicationEvidenceHash: null,
            BuildIntegritySummary(artifacts, publicationEvidenceHash: null),
            manifest.RunId,
            manifest.TemplateId,
            manifest.ScheduleId,
            manifest.Artifacts.IsDefault ? [] : manifest.Artifacts.ToArray(),
            DeliveryEvidencePacket: deliveryEvidencePacket,
            ReportingRunAsOfDate: manifest.AsOfDate.ToString("yyyy-MM-dd"),
            ReportingRunStatus: manifest.Status.ToString(),
            ReportingRunTrigger: manifest.Trigger.ToString(),
            ReportingRunAttemptCount: manifest.AttemptCount,
            ReportingRunSectionCount: manifest.Sections.IsDefault ? 0 : manifest.Sections.Length,
            ReportingRunLineageLinkedSections: ReportPackDocumentBuilder.CountLineageLinkedSections(manifest.Sections),
            BrandingTheme: manifest.BrandingTheme,
            DeliveryAccessSummary: BuildDeliveryAccessSummary(mode, secureLink, portalRoute),
            DeliveryChannelSummary: BuildDeliveryChannelSummary(mode, policy),
            DownloadSummary: BuildDeliveryDownloadSummary(artifacts, retainedManifestPath),
            AccessExpiresAtUtc: accessExpiresAtUtc,
            AccessLinks: BuildDeliveryAccessLinks(mode, secureLink, portalRoute, retainedManifestPath, accessExpiresAtUtc, artifacts),
            GeneratedReportWriterGrids: ReportPackDocumentBuilder.ProjectGeneratedReportWriterGrids(manifest.ReportWriterGrids, manifest.RenderedReportWriterGrids),
            RenderedReportWriterGrids: manifest.RenderedReportWriterGrids.IsDefaultOrEmpty
                ? []
                : manifest.RenderedReportWriterGrids
                    .Select(ReportPackDocumentBuilder.EnrichReportWriterGridRender)
                    .ToArray(),
            Notifications: BuildDeliveryNotifications(mode, policy, packageId, secureLink, portalRoute, createdAtUtc, accessExpiresAtUtc),
            ReportWriterDatasetSourceId: manifest.ReportWriterDatasetSourceId,
            ReportWriterDatasetSourceLabel: manifest.ReportWriterDatasetSourceLabel,
            ReportWriterDatasetRowCount: manifest.ReportWriterDatasetRowCount);
        return new DeliveryPackageBuild(package, artifactBuilds);
    }

    private static DateTimeOffset BuildAccessExpiry(DateTimeOffset createdAtUtc) =>
        createdAtUtc.Add(PackageAccessWindow);

    private static string BuildDeliveryAccessSummary(
        ReportPackDeliveryModeDto deliveryMode,
        string secureLink,
        string portalRoute) =>
        deliveryMode switch
        {
            ReportPackDeliveryModeDto.EmailLink => $"Email-link package is available through the token-gated route {secureLink}.",
            ReportPackDeliveryModeDto.SecurePortal => $"Secure-portal package is available through the token-gated portal route {secureLink}.",
            ReportPackDeliveryModeDto.EvidenceVault => $"Evidence-vault package is retained at {secureLink}.",
            _ => $"Internal-route package is available at {portalRoute}."
        };

    private static string BuildDeliveryChannelSummary(
        ReportPackDeliveryModeDto deliveryMode,
        ReportPackRunReadService.ReportPackDistributionPolicy policy) =>
        $"{deliveryMode} delivery to {policy.Recipient} via {policy.Channel}.";

    private static string BuildDeliveryDownloadSummary(
        IReadOnlyCollection<ReportPackDeliveryArtifactDto> artifacts,
        string retainedManifestPath)
    {
        var formats = artifacts
            .Select(static artifact => artifact.Format.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static format => format, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var formatSummary = formats.Length == 0 ? "no retained artifacts" : string.Join("/", formats);
        return $"{artifacts.Count} artifact(s) retained as {formatSummary}; manifest {retainedManifestPath}.";
    }

    private static IReadOnlyList<ReportPackDeliveryAccessLinkDto> BuildDeliveryAccessLinks(
        ReportPackDeliveryModeDto deliveryMode,
        string secureLink,
        string portalRoute,
        string retainedManifestPath,
        DateTimeOffset accessExpiresAtUtc,
        IReadOnlyList<ReportPackDeliveryArtifactDto> artifacts)
    {
        var links = new List<ReportPackDeliveryAccessLinkDto>
        {
            new(
                deliveryMode switch
                {
                    ReportPackDeliveryModeDto.EmailLink => "email-link",
                    ReportPackDeliveryModeDto.SecurePortal => "secure-portal",
                    ReportPackDeliveryModeDto.EvidenceVault => "evidence-vault",
                    _ => "internal-route"
                },
                deliveryMode switch
                {
                    ReportPackDeliveryModeDto.EmailLink => "Email link package",
                    ReportPackDeliveryModeDto.SecurePortal => "Secure portal package",
                    ReportPackDeliveryModeDto.EvidenceVault => "Evidence vault manifest",
                    _ => "Internal package route"
                },
                string.IsNullOrWhiteSpace(secureLink) ? portalRoute : secureLink,
                RequiresToken: deliveryMode is ReportPackDeliveryModeDto.EmailLink or ReportPackDeliveryModeDto.SecurePortal,
                ExpiresAtUtc: deliveryMode is ReportPackDeliveryModeDto.EmailLink or ReportPackDeliveryModeDto.SecurePortal
                    ? accessExpiresAtUtc
                    : null,
                Description: BuildDeliveryAccessSummary(deliveryMode, secureLink, portalRoute)),
            new(
                "operator-route",
                "Operator package route",
                portalRoute,
                RequiresToken: false,
                Description: "Internal operator route for inspecting the retained package metadata."),
            new(
                "manifest",
                "Retained manifest",
                retainedManifestPath,
                RequiresToken: false,
                Description: "Retained manifest path for audit and evidence review.")
        };

        foreach (var artifact in artifacts.Where(static item => !string.IsNullOrWhiteSpace(item.DownloadRoute)))
        {
            links.Add(new ReportPackDeliveryAccessLinkDto(
                $"artifact-{artifact.Format.ToString().ToLowerInvariant()}",
                $"{artifact.Format} download",
                artifact.DownloadRoute!,
                RequiresToken: true,
                ExpiresAtUtc: accessExpiresAtUtc,
                Description: $"{artifact.ArtifactName} retained as {artifact.ContentType} with SHA-256 checksum {artifact.ChecksumSha256}."));

            if (artifact.Format == GovernanceReportArtifactFormatDto.Xlsx)
            {
                links.Add(new ReportPackDeliveryAccessLinkDto(
                    "artifact-xls",
                    "XLS compatibility download",
                    BuildArtifactFormatAliasRoute(artifact.DownloadRoute!, "xls"),
                    RequiresToken: true,
                    ExpiresAtUtc: accessExpiresAtUtc,
                    Description: $"{artifact.ArtifactName} served through the XLS compatibility alias as the canonical XLSX workbook."));
            }
        }

        return links;
    }

    private static IReadOnlyList<ReportPackDeliveryNotificationDto> BuildDeliveryNotifications(
        ReportPackDeliveryModeDto deliveryMode,
        ReportPackRunReadService.ReportPackDistributionPolicy policy,
        string packageId,
        string secureLink,
        string portalRoute,
        DateTimeOffset createdAtUtc,
        DateTimeOffset accessExpiresAtUtc)
    {
        var href = string.IsNullOrWhiteSpace(secureLink) ? portalRoute : secureLink;
        return deliveryMode switch
        {
            ReportPackDeliveryModeDto.EmailLink =>
            [
                new ReportPackDeliveryNotificationDto(
                    $"delivery-notification:{packageId}:email-link",
                    "EmailLink",
                    policy.Recipient,
                    policy.RecipientRole,
                    deliveryMode,
                    $"Report package available for {policy.Recipient}",
                    $"A token-gated report package is ready for {policy.Recipient} via {policy.Channel}. Access expires at {accessExpiresAtUtc:O}.",
                    href,
                    RequiresToken: true,
                    createdAtUtc,
                    ExpiresAtUtc: accessExpiresAtUtc,
                    Status: "ReadyToSend")
            ],
            ReportPackDeliveryModeDto.SecurePortal =>
            [
                new ReportPackDeliveryNotificationDto(
                    $"delivery-notification:{packageId}:secure-portal",
                    "SecurePortal",
                    policy.Recipient,
                    policy.RecipientRole,
                    deliveryMode,
                    $"Secure portal package published for {policy.Recipient}",
                    $"A secure portal package is published for {policy.Recipient} via {policy.Channel}. Access expires at {accessExpiresAtUtc:O}.",
                    href,
                    RequiresToken: true,
                    createdAtUtc,
                    ExpiresAtUtc: accessExpiresAtUtc,
                    Status: "PortalPublished")
            ],
            ReportPackDeliveryModeDto.EvidenceVault =>
            [
                new ReportPackDeliveryNotificationDto(
                    $"delivery-notification:{packageId}:evidence-vault",
                    "EvidenceVault",
                    policy.Recipient,
                    policy.RecipientRole,
                    deliveryMode,
                    $"Evidence vault package retained for {policy.Recipient}",
                    $"The retained report package manifest is available for {policy.Recipient} via {policy.Channel}.",
                    href,
                    RequiresToken: false,
                    createdAtUtc,
                    Status: "Retained")
            ],
            _ =>
            [
                new ReportPackDeliveryNotificationDto(
                    $"delivery-notification:{packageId}:internal-route",
                    "InternalRoute",
                    policy.Recipient,
                    policy.RecipientRole,
                    deliveryMode,
                    $"Internal report package route available for {policy.Recipient}",
                    $"The internal report package route is available for {policy.Recipient} via {policy.Channel}.",
                    href,
                    RequiresToken: false,
                    createdAtUtc,
                    Status: "Internal")
            ]
        };
    }

    private static string BuildArtifactFormatAliasRoute(string downloadRoute, string format)
    {
        var separator = downloadRoute.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{downloadRoute}{separator}format={Uri.EscapeDataString(format)}";
    }

    private static ReportPackDeliveryEvidencePacketDto BuildDeliveryEvidencePacket(
        ReportPackWorkflowRecordDto record,
        ReportPackRunReadService.ReportPackDistributionPolicy policy,
        string packageId,
        ReportPackDeliveryModeDto deliveryMode,
        DateTimeOffset deliveredAtUtc,
        IReadOnlyList<ReportPackDeliveryArtifactDto> artifacts,
        IReadOnlyList<ReportPackEvidenceLinkDto> requestEvidenceLinks,
        IReadOnlyList<ReportPackEvidenceLinkDto> artifactEvidenceLinks,
        ReportBrandingThemeDto? brandingTheme)
    {
        var lineProvenance = record.LineProvenance ?? [];
        var publicationEvidenceLinks = record.Publication?.EvidenceLinks ?? [];
        var restatementEvidenceLinks = record.Restatement?.EvidenceLinks ?? [];
        var restatementContents = record.Restatement?.ChangedLines
            .Select(static line => $"restatement-line:{line.LineKey}")
            .ToArray() ?? [];
        var deliveryEvidence = NormalizeEvidenceLinks(requestEvidenceLinks.Concat(artifactEvidenceLinks).ToArray());
        var packageContents = DistinctValues(
            artifacts.Select(static artifact => artifact.ArtifactName)
                .Concat(lineProvenance.Select(static line => $"report-line:{line.LineKey}"))
                .Concat(restatementContents)
                .Append(string.IsNullOrWhiteSpace(brandingTheme?.ThemeId) ? null : $"branding-theme:{brandingTheme.ThemeId.Trim()}"));
        var supportEvidenceIds = DistinctValues(
            publicationEvidenceLinks.Select(static link => link.EvidenceId)
                .Concat(lineProvenance.Select(static line => line.EvidenceId))
                .Concat(restatementEvidenceLinks.Select(static link => link.EvidenceId))
                .Concat(deliveryEvidence.Select(static link => link.EvidenceId)));
        var approvalChain = record.AuditTrail
            .Select(static item => new ReportPackDeliveryApprovalStepDto(
                item.At,
                item.Actor,
                item.Action,
                item.FromState,
                item.ToState,
                item.Note))
            .ToArray();

        return new ReportPackDeliveryEvidencePacketDto(
            PacketId: $"stakeholder-delivery:{packageId}",
            PacketKind: "StakeholderDeliveryRestatement",
            PackageId: packageId,
            ReportId: record.ReportId,
            FundProfileId: record.FundProfileId,
            FundAccountId: record.FundAccountId,
            Period: record.Period,
            PackageContents: packageContents,
            SupportEvidenceIds: supportEvidenceIds,
            RecipientList:
            [
                new ReportPackDeliveryRecipientDto(
                    policy.DistributionId,
                    policy.Recipient,
                    policy.RecipientRole,
                    policy.Channel)
            ],
            EntitlementScope: BuildEntitlementScope(record.AccessPolicy),
            ApprovalChain: approvalChain,
            DatasetVersion: record.Publication?.ManifestId ?? $"report-pack:{record.ReportId:N}:v{record.Version}",
            TemplateVersion: $"{record.TemplateId.Name}@v{record.TemplateId.Version}",
            DeliveryChannel: $"{deliveryMode} via {policy.Channel}",
            DeliveredAtUtc: deliveredAtUtc,
            DeliveryEvidence: deliveryEvidence,
            RequestHistory: BuildRequestHistory(record, policy.DistributionId),
            AmendmentReason: record.Restatement?.ReasonCode,
            RestatementLineage: BuildRestatementLineage(record.Restatement),
            AuditEventReferences: BuildAuditEventReferences(record),
            BlockedDownstreamOutputs: []);
    }

    private static IReadOnlyList<ReportPackEvidenceLinkDto> BuildArtifactEvidenceLinks(
        IReadOnlyList<ReportPackDeliveryArtifactDto> artifacts,
        string source) =>
        artifacts
            .Select(artifact => new ReportPackEvidenceLinkDto(
                artifact.EvidenceId,
                artifact.ArtifactName,
                artifact.RetainedPath,
                source))
            .ToArray();

    private static IReadOnlyList<string> DistinctValues(IEnumerable<string?> values) =>
        values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string BuildEntitlementScope(ReportAccessPolicyDto? accessPolicy)
    {
        if (accessPolicy is null)
        {
            return ReportAccessModeDto.CompanyWide.ToString();
        }

        var principalScope = accessPolicy.Principals is { Count: > 0 }
            ? string.Join(
                ",",
                accessPolicy.Principals
                    .Where(static principal => !string.IsNullOrWhiteSpace(principal.PrincipalId))
                    .Select(static principal => $"{principal.Kind}:{principal.PrincipalId.Trim()}"))
            : "none";

        return accessPolicy.Mode switch
        {
            ReportAccessModeDto.Private =>
                $"Private owner={accessPolicy.OwnerPrincipalId ?? "unspecified"} allowOwnerAccess={accessPolicy.AllowOwnerAccess}",
            ReportAccessModeDto.Restricted => $"Restricted principals={principalScope}",
            ReportAccessModeDto.CompanyWide when !string.IsNullOrWhiteSpace(accessPolicy.CompanyId) =>
                $"CompanyWide company={accessPolicy.CompanyId.Trim()}",
            ReportAccessModeDto.CompanyWide => ReportAccessModeDto.CompanyWide.ToString(),
            _ => accessPolicy.Mode.ToString()
        };
    }

    private static IReadOnlyList<string> BuildRequestHistory(
        ReportPackWorkflowRecordDto record,
        string distributionId)
    {
        var history = record.AuditTrail
            .Select(static item => $"{item.At:O}|{item.Actor}|{item.Action}|{item.FromState}->{item.ToState}");

        if (record.Restatement is null)
        {
            return history
                .Append($"delivery-request:{distributionId}")
                .ToArray();
        }

        return history
            .Append($"restatement:{record.Restatement.ReasonCode}:{record.Restatement.ChangedLines.Count} changed line(s)")
            .Append($"delivery-request:{distributionId}")
            .ToArray();
    }

    private static string? BuildRestatementLineage(ReportPackRestatementMetadataDto? restatement)
    {
        if (restatement is null)
        {
            return null;
        }

        return $"{restatement.PriorVersionReportId:D};reason={restatement.ReasonCode};approver={restatement.Approver};changedLines={restatement.ChangedLines.Count}";
    }

    private static IReadOnlyList<string> BuildAuditEventReferences(ReportPackWorkflowRecordDto record) =>
        record.AuditTrail
            .Select((item, index) => $"{record.ReportId:N}:{index + 1}:{item.Action}:{item.At.UtcDateTime:yyyyMMddHHmmssfff}")
            .ToArray();

    private static DeliveryArtifactBuild BuildArtifact(
        ReportPackWorkflowRecordDto record,
        ReportPackRunReadService.ReportPackDistributionPolicy policy,
        string packageId,
        Guid attemptId,
        string token,
        GovernanceReportArtifactFormatDto format)
    {
        var writer = ReportPackFormatWriter.Resolve(format);
        var extension = writer.Format.Extension;
        var artifactName = $"{record.TemplateId.Name}-v{record.TemplateId.Version}-{record.Period}-{policy.DistributionId}.{extension}";
        var retainedPath = $"workstation/reporting/deliveries/{record.ReportId:N}/{policy.DistributionId}/{packageId}/{artifactName}";
        var evidenceId = $"delivery-artifact:{record.ReportId:N}:{policy.DistributionId}:{format.ToString().ToLowerInvariant()}";
        var versionStamp = $"delivery-artifact:{record.ReportId:N}:{policy.DistributionId}:{record.Version}:{format.ToString().ToLowerInvariant()}";
        var file = new ReportPackFile(packageId, policy.DistributionId, artifactName, format, retainedPath, versionStamp, writer.Format.ContentType);
        var contentType = file.ContentType;
        var downloadRoute = BuildArtifactDownloadRoute(record.ReportId, attemptId, artifactName, token);
        var content = writer.Render(ReportPackDocumentBuilder.FromPublication(file, record));
        var byteSize = content.LongLength;
        var checksum = ComputeSha256Hex(content);
        return new DeliveryArtifactBuild(
            new ReportPackDeliveryArtifactDto(
                format,
                artifactName,
                contentType,
                retainedPath,
                byteSize,
                evidenceId,
                checksum,
                versionStamp,
                downloadRoute),
            content);
    }

    private static DeliveryArtifactBuild BuildArtifact(
        ReportingOutputManifest manifest,
        ReportPackRunReadService.ReportPackDistributionPolicy policy,
        Guid reportId,
        string packageId,
        Guid attemptId,
        string token,
        GovernanceReportArtifactFormatDto format)
    {
        var writer = ReportPackFormatWriter.Resolve(format);
        var extension = writer.Format.Extension;
        var safeRunId = SanitizeArtifactName(manifest.RunId);
        var artifactName = $"{safeRunId}-{policy.DistributionId}.{extension}";
        var retainedPath = $"workstation/reporting/runs/{Uri.EscapeDataString(manifest.RunId)}/deliveries/{policy.DistributionId}/{packageId}/{artifactName}";
        var evidenceId = $"reporting-run-delivery:{safeRunId}:{policy.DistributionId}:{format.ToString().ToLowerInvariant()}";
        var versionStamp = $"reporting-run-delivery:{safeRunId}:{policy.DistributionId}:{manifest.AttemptCount}:{format.ToString().ToLowerInvariant()}";
        var file = new ReportPackFile(packageId, policy.DistributionId, artifactName, format, retainedPath, versionStamp, writer.Format.ContentType);
        var contentType = file.ContentType;
        var downloadRoute = BuildArtifactDownloadRoute(reportId, attemptId, artifactName, token);
        var content = writer.Render(ReportPackDocumentBuilder.FromRun(file, manifest));
        var byteSize = content.LongLength;
        var checksum = ComputeSha256Hex(content);
        return new DeliveryArtifactBuild(
            new ReportPackDeliveryArtifactDto(
                format,
                artifactName,
                contentType,
                retainedPath,
                byteSize,
                evidenceId,
                checksum,
                versionStamp,
                downloadRoute),
            content);
    }

    private static string BuildIntegritySummary(
        IReadOnlyList<ReportPackDeliveryArtifactDto> artifacts,
        string? publicationEvidenceHash)
    {
        var hashSummary = string.IsNullOrWhiteSpace(publicationEvidenceHash)
            ? "without a publication evidence hash"
            : $"against publication evidence hash {publicationEvidenceHash.Trim()}";
        return $"{artifacts.Count} artifact(s) retained with SHA-256 checksums {hashSummary}.";
    }

    private static void EnsureDeliverablePackage(ReportPackDeliveryPackageDto package)
    {
        var issues = ValidateDeliverablePackage(package);
        if (issues.Count > 0)
        {
            throw new InvalidOperationException($"Report-pack delivery package is incomplete: {string.Join(" ", issues)}");
        }
    }

    private static IReadOnlyList<string> ValidateDeliverablePackage(ReportPackDeliveryPackageDto package)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(package.PackageId))
        {
            issues.Add("Package id is required.");
        }

        if (string.IsNullOrWhiteSpace(package.DistributionId))
        {
            issues.Add("Distribution id is required.");
        }

        if (string.IsNullOrWhiteSpace(package.SecureLink))
        {
            issues.Add("Secure link or retained vault route is required.");
        }

        if (string.IsNullOrWhiteSpace(package.PortalRoute))
        {
            issues.Add("Portal route is required.");
        }

        if (string.IsNullOrWhiteSpace(package.RetainedManifestPath))
        {
            issues.Add("Retained manifest path is required.");
        }

        if (string.IsNullOrWhiteSpace(package.IntegritySummary))
        {
            issues.Add("Integrity summary is required.");
        }

        if (package.DeliveryMode is ReportPackDeliveryModeDto.EmailLink or ReportPackDeliveryModeDto.SecurePortal)
        {
            if (package.AccessExpiresAtUtc is null)
            {
                issues.Add($"{package.DeliveryMode} packages require an access expiration.");
            }
            else if (package.AccessExpiresAtUtc <= package.CreatedAtUtc)
            {
                issues.Add("Access expiration must be after package creation.");
            }
        }

        var formats = package.Formats?.Distinct().ToArray() ?? [];
        if (formats.Length == 0)
        {
            issues.Add("At least one delivery format is required.");
        }

        var artifacts = package.Artifacts ?? [];
        if (artifacts.Count == 0)
        {
            issues.Add("At least one retained delivery artifact is required.");
        }

        var artifactFormats = artifacts.Select(static artifact => artifact.Format).ToHashSet();
        if (artifactFormats.Count != artifacts.Count || artifactFormats.Except(formats).Any())
            issues.Add("Each report-pack artifact must have exactly one requested format.");

        var missingFormats = formats.Where(format => !artifactFormats.Contains(format)).OrderBy(static format => format).ToArray();
        if (missingFormats.Length > 0)
        {
            issues.Add($"Retained artifacts are missing requested format(s): {string.Join("/", missingFormats.Select(static format => format.ToString()))}.");
        }

        foreach (var artifact in artifacts)
        {
            var label = string.IsNullOrWhiteSpace(artifact.ArtifactName) ? artifact.Format.ToString() : artifact.ArtifactName.Trim();
            if (!Enum.IsDefined(artifact.Format))
            {
                issues.Add($"Artifact {label} has an unsupported format.");
            }
            else
            {
                var expected = ReportPackFormatWriter.Resolve(artifact.Format).Format;
                if (!string.Equals(artifact.ContentType, expected.ContentType, StringComparison.OrdinalIgnoreCase)
                    || artifact.ArtifactName?.EndsWith("." + expected.Extension, StringComparison.OrdinalIgnoreCase) != true)
                    issues.Add($"Artifact {label} does not match its declared format.");
            }

            if (string.IsNullOrWhiteSpace(artifact.ArtifactName))
            {
                issues.Add($"Artifact {label} requires a name.");
            }

            if (string.IsNullOrWhiteSpace(artifact.ContentType))
            {
                issues.Add($"Artifact {label} requires a content type.");
            }

            if (string.IsNullOrWhiteSpace(artifact.RetainedPath))
            {
                issues.Add($"Artifact {label} requires a retained path.");
            }

            if (artifact.ByteSize <= 0)
            {
                issues.Add($"Artifact {label} requires a positive byte size.");
            }

            if (string.IsNullOrWhiteSpace(artifact.EvidenceId))
            {
                issues.Add($"Artifact {label} requires an evidence id.");
            }

            if (string.IsNullOrWhiteSpace(artifact.ChecksumSha256))
            {
                issues.Add($"Artifact {label} requires a SHA-256 checksum.");
            }

            if (string.IsNullOrWhiteSpace(artifact.VersionStamp))
            {
                issues.Add($"Artifact {label} requires a version stamp.");
            }
        }

        var packet = package.DeliveryEvidencePacket;
        if (packet is null)
        {
            issues.Add("Delivery evidence packet is required.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(packet.PacketId))
            {
                issues.Add("Delivery evidence packet id is required.");
            }

            if (!string.Equals(packet.PackageId, package.PackageId, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add("Delivery evidence packet package id must match the package.");
            }

            if ((packet.PackageContents?.Count ?? 0) == 0)
            {
                issues.Add("Delivery evidence packet requires package contents.");
            }

            if ((packet.SupportEvidenceIds?.Count ?? 0) == 0)
            {
                issues.Add("Delivery evidence packet requires support evidence ids.");
            }

            if ((packet.RecipientList?.Count ?? 0) == 0)
            {
                issues.Add("Delivery evidence packet requires a recipient list.");
            }

            if ((packet.DeliveryEvidence?.Count ?? 0) == 0)
            {
                issues.Add("Delivery evidence packet requires retained artifact evidence links.");
            }
        }

        return issues
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string BuildArtifactDownloadRoute(
        Guid reportId,
        Guid attemptId,
        string artifactName,
        string token)
    {
        var route = UiApiRoutes.WithParam(
            UiApiRoutes.WithParam(
                UiApiRoutes.WithParam(
                    UiApiRoutes.ReportingPackWorkflowDeliveryArtifact,
                    "reportId",
                    reportId.ToString("D")),
                "attemptId",
                attemptId.ToString("D")),
            "artifactName",
            artifactName);
        return UiApiRoutes.WithQuery(route, $"token={Uri.EscapeDataString(token)}");
    }

    private static bool MatchesArtifact(ReportPackDeliveryArtifactDto artifact, byte[] content) =>
        content.LongLength == artifact.ByteSize
        && string.Equals(ComputeSha256Hex(content), artifact.ChecksumSha256?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void EnsureArtifactIntegrity(
        ReportPackDeliveryArtifactDto artifact,
        byte[] content)
    {
        if (!MatchesArtifact(artifact, content))
        {
            throw new InvalidDataException(
                $"Delivery artifact '{artifact.ArtifactName}' failed retained integrity verification; "
                + "regenerated bytes do not match the retained byte size and SHA-256 checksum.");
        }
    }

    private static IReadOnlyList<GovernanceReportArtifactFormatDto> NormalizeFormats(
        IReadOnlyList<GovernanceReportArtifactFormatDto>? requestedFormats)
    {
        var formats = requestedFormats is { Count: > 0 }
            ? requestedFormats
            : [GovernanceReportArtifactFormatDto.Pdf, GovernanceReportArtifactFormatDto.Xlsx, GovernanceReportArtifactFormatDto.Csv];

        var seen = new HashSet<GovernanceReportArtifactFormatDto>();
        var normalized = new List<GovernanceReportArtifactFormatDto>(formats.Count);
        foreach (var format in formats)
        {
            if (!Enum.IsDefined(format))
            {
                throw new ArgumentException($"Unsupported report-pack artifact format '{format}'.", nameof(requestedFormats));
            }

            if (seen.Add(format))
            {
                normalized.Add(format);
            }
        }

        return normalized.ToArray();
    }

    private static ReportPackDeliveryModeDto InferDeliveryMode(string channel)
    {
        if (channel.Contains("email", StringComparison.OrdinalIgnoreCase))
        {
            return ReportPackDeliveryModeDto.EmailLink;
        }

        if (channel.Contains("portal", StringComparison.OrdinalIgnoreCase))
        {
            return ReportPackDeliveryModeDto.SecurePortal;
        }

        if (channel.Contains("vault", StringComparison.OrdinalIgnoreCase))
        {
            return ReportPackDeliveryModeDto.EvidenceVault;
        }

        return ReportPackDeliveryModeDto.InternalRoute;
    }

    private static string BuildSecureToken(Guid reportId, string distributionId, Guid attemptId)
    {
        return ComputeSha256Hex($"{reportId:D}:{distributionId}:{attemptId:D}:report-pack-delivery")[..24];
    }

    private static Guid BuildReportingRunReportId(string runId)
    {
        var bytes = Sha256Digest.ComputeBytesUtf8(runId);
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static string BuildReportingRunDeliveryReference(ReportingOutputManifest manifest, string distributionId) =>
        $"schedule:{manifest.TemplateId}:{manifest.RunId}:{distributionId}";

    private static string SanitizeArtifactName(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        }

        return builder.Length == 0 ? "reporting-run" : builder.ToString();
    }

    private static string ComputeSha256Hex(string value)
    {
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(value));
    }

    private static string ComputeSha256Hex(byte[] value)
    {
        return Sha256Digest.Compute(value);
    }

    private ReportPackDeliveryAttemptDto? GetDeliveredAttempt(Guid reportId, Guid attemptId)
    {
        lock (_gate)
        {
            return _attempts.FirstOrDefault(item =>
                item.ReportId == reportId
                && item.AttemptId == attemptId
                && item.State == ReportPackDeliveryStateDto.Delivered
                && item.Package is not null);
        }
    }

    private static void EnsureValidPackageToken(ReportPackDeliveryAttemptDto attempt, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new UnauthorizedAccessException("A valid package token is required.");
        }

        var expectedToken = BuildSecureToken(attempt.ReportId, attempt.DistributionId, attempt.AttemptId);
        var suppliedToken = token.Trim();
        var expectedBytes = Encoding.ASCII.GetBytes(expectedToken);
        var suppliedBytes = Encoding.ASCII.GetBytes(suppliedToken);
        if (expectedBytes.Length != suppliedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
        {
            throw new UnauthorizedAccessException("A valid package token is required.");
        }

        if (attempt.Package?.AccessExpiresAtUtc is { } accessExpiresAtUtc
            && accessExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            throw new UnauthorizedAccessException("The package token has expired.");
        }
    }

    private static IReadOnlyList<ReportPackEvidenceLinkDto> NormalizeEvidenceLinks(
        IReadOnlyList<ReportPackEvidenceLinkDto>? evidenceLinks) =>
        evidenceLinks?
            .Where(static link => !string.IsNullOrWhiteSpace(link.EvidenceId))
            .GroupBy(static link => link.EvidenceId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(static group =>
            {
                var link = group.First();
                return link with
                {
                    EvidenceId = link.EvidenceId.Trim(),
                    Label = string.IsNullOrWhiteSpace(link.Label) ? link.EvidenceId.Trim() : link.Label.Trim(),
                    Route = string.IsNullOrWhiteSpace(link.Route) ? null : link.Route.Trim(),
                    Source = string.IsNullOrWhiteSpace(link.Source) ? "report-pack-delivery" : link.Source.Trim()
                };
            })
            .ToArray() ?? [];
}
