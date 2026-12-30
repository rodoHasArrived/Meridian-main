using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Core.IO;
using Meridian.Core.ReferenceData;
using Meridian.Domain.Reconciliation;
using Meridian.Storage.Archival;
using Meridian.Storage.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// Defines the maximum accepted statement source file size.
/// </summary>
public static class StatementConnectorLimits
{
    /// <summary>
    /// Maximum accepted statement file size (20 MiB). IB Flex XML exports routinely exceed the general
    /// 5 MB data-upload cap, so statement imports get their own, larger bound. Shared by the workstation
    /// upload endpoint and the CLI import/validate commands so neither path buffers an unbounded
    /// caller-supplied file into memory.
    /// </summary>
    public const long MaxFileBytes = 20L * 1024 * 1024;
}

public sealed record StatementImportCommitRequest(
    StatementSourceDocument Document,
    string? ConnectorId,
    string SourceKind,
    string SourceInstitution,
    string FundAccountId,
    string ExternalAccountId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string? ToleranceProfileId,
    string ImportedBy)
{
    /// <summary>
    /// Exact server-verified accounting authority for statement-to-close processing. It remains
    /// optional for legacy reconciliation-report callers that do not enter the governed close lane.
    /// </summary>
    public StatementAccountingScope? AccountingScope { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReportWorkflowId { get; init; }
    public string? ReviewId { get; init; }
    public string? RetryReviewId { get; init; }
    public string? QuarantineToken { get; init; }
    public IReadOnlyList<StatementImportRowDispositionDto> RowDispositions { get; init; } = [];
    public string? TenantId { get; init; }
    public string? CompanyId { get; init; }
    public bool AllowAcceptAsBreak { get; init; }
}

/// <summary>
/// The outcome of validating a statement document through the connector pipeline without
/// committing it: whether the document parsed cleanly into canonical records, how many records it
/// produced, and any blocking error messages. Mirrors the connector's parse result so an operator
/// can validate a bank file (camt.053, BAI2, ...) before importing it, not only CSV/IB Flex.
/// </summary>
public sealed record StatementImportValidationResult(
    bool IsValid,
    int RecordCount,
    IReadOnlyList<string> Errors)
{
    public IReadOnlyList<StatementChoiceDto> StatementChoices { get; init; } = [];
    public StatementChoiceDto? SelectedStatement { get; init; }
}

/// <summary>
/// Validates statement source requests and commits accepted imports with retained evidence.
/// </summary>
public interface IStatementImportCommitService
{
    Task<StatementImportCommitResultDto> CommitAsync(
        StatementImportCommitRequest request,
        CancellationToken ct = default);

    /// <summary>Verifies account and period scope before retaining an uploaded delivery.</summary>
    Task ValidateRetentionScopeAsync(StatementImportCommitRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Document.StatementSelector is not null
            || string.Equals(request.ConnectorId?.Trim(), Camt.Camt053StatementConnector.ConnectorId, StringComparison.OrdinalIgnoreCase)
            || Camt.Camt053StatementConnector.HasStatementEnvelope(request.Document))
        {
            throw new InvalidDataException("This import service cannot verify camt.053 retention scope.");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Validates a statement document through the connector pipeline (resolve connector, parse, no
    /// commit), so the newly supported bank formats are validatable from the CLI just as they are
    /// importable. Returns the record count and any blocking parse errors.
    /// </summary>
    Task<StatementImportValidationResult> ValidateAsync(
        StatementSourceDocument document,
        string? connectorId,
        CancellationToken ct = default);
}

/// <summary>
/// Orchestrates the statement connector pipeline: preview (per-column mapping confidence,
/// per-kind record breakdown, drift and parse diagnostics, profile suggestions) and commit
/// (deterministic canonical-CSV artifact, retained raw evidence, hand-off to the existing
/// statement-run workflow and reconciliation queue).
/// </summary>
public sealed partial class StatementImportService(
    StatementConnectorRegistry connectors,
    StatementMappingProfileCatalog catalog,
    IStatementRunWorkflowService workflow,
    string dataRoot,
    StatementIngressLimits? ingressLimits = null,
    IStatementPublicationSink? publications = null,
    IFinancialImportStore? financialImports = null) : IStatementImportCommitService
{
    private readonly StatementIngressLimits _ingressLimits = ingressLimits ?? StatementIngressLimits.Default;

    private const int SamplesPerKind = 5;
    private const int MaxProfileSuggestions = 3;
    private const string ReadyStatus = "ReadyToImport";
    private const string NeedsAttentionStatus = "NeedsAttention";

    private static readonly string[] CanonicalArtifactHeader =
    [
        "account", "symbol", "quantity", "price", "cashAmount", "activityType", "tradeDate",
        "settlementDate", "currency", "feesCommission", "externalTransactionId", "activityCategory",
        "activitySubtype", "providerActivityCode", "relatedTransactionId", "orderId", "description"
    ];

    private readonly RootedPathGuard _retainedPathGuard = new(dataRoot);
    private readonly StatementCanonicalEvidenceReader _evidenceReader = new(dataRoot);

    public async Task<StatementImportPreviewDto> PreviewAsync(
        StatementSourceDocument document,
        string? connectorId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        document = document with { RetainedReplay = false };
        if (document.Content.Length > _ingressLimits.MaxDocumentBytes)
        {
            return BuildPreview(
                connectorId ?? "unknown",
                connectorId ?? "Unknown connector",
                profileId: document.MappingProfileId,
                document,
                parse: null,
                extraIssues: [_ingressLimits.DocumentTooLarge(document.Content.Length)],
                suggestions: []);
        }

        var (connector, resolutionIssue) = ResolveConnector(document, connectorId);
        if (connector is null)
        {
            return BuildPreview(
                connectorId ?? "unknown",
                connectorId ?? "Unknown connector",
                profileId: document.MappingProfileId,
                document,
                parse: null,
                extraIssues: [resolutionIssue!],
                suggestions: []);
        }

        var parse = await connector.ParseAsync(document, ct).ConfigureAwait(false);
        var issues = new List<StatementParseIssue>();
        // TotalRetainedRows, not Records.Count. Five evidence-only collections on the parse result -
        // account snapshots, activity events, activity cursors, tax lots, borrow positions - never
        // contribute to Records, so a connector could return one canonical row alongside hundreds of
        // thousands of evidence rows, pass this cap, and have every one of them serialized into the
        // retained artifact. Bounding the total makes the cap a property of this seam rather than of
        // whichever loops each connector happens to guard, and it covers connectors added later.
        if (parse.TotalRetainedRows > _ingressLimits.MaxRecords)
        {
            // Return here rather than falling through. BuildPreview groups every canonical record and
            // activity event and projects every account snapshot into fresh collections, so continuing
            // would allocate in proportion to a payload already known to be refused - the opposite of what
            // this bound is for. Commit and Validate both return at this point; Preview did not.
            return BuildPreview(
                connector.Descriptor.ConnectorId,
                connector.Descriptor.DisplayName,
                parse.ProfileId,
                document,
                parse: null,
                extraIssues: [_ingressLimits.TooManyRecords()],
                suggestions: []);
        }

        if (!string.IsNullOrWhiteSpace(document.ExternalAccountId)
            && ParsedAccountIssue(parse, document.ExternalAccountId) is { } refusal)
        {
            // Scope conflicts must not project another account's rows or snapshots into this preview.
            return BuildPreview(connector.Descriptor.ConnectorId, connector.Descriptor.DisplayName,
                parse.ProfileId, document, parse: null, extraIssues: [refusal], suggestions: []);
        }

        if (parse.Records.Count == 0 && !parse.HasErrors)
            issues.Add(EmptyStatementIssue());

        parse = RequireCurrencyEvidence(parse);
        var profile = await catalog.FindAsync(parse.ProfileId, ct).ConfigureAwait(false);
        if (profile is not null && StatementMappingProfileCatalog.CheckDrift(profile, parse.Fingerprint) is { } drift)
        {
            issues.Add(drift);
        }

        var suggestions = await SuggestProfilesAsync(connector, parse, ct).ConfigureAwait(false);
        return BuildPreview(
            connector.Descriptor.ConnectorId,
            connector.Descriptor.DisplayName,
            parse.ProfileId,
            document,
            parse,
            issues,
            suggestions);
    }

    public async Task ValidateRetentionScopeAsync(StatementImportCommitRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Document.Content.Length > _ingressLimits.MaxDocumentBytes)
            throw new InvalidDataException(Describe(_ingressLimits.DocumentTooLarge(request.Document.Content.Length)));

        if (request.ConnectorId == FinancialImportBatchService.ConnectorId)
        {
            await FinancialBatchManifest.ResolveAsync(financialImports, request, ct).ConfigureAwait(false);
            return;
        }

        var (connector, issue) = ResolveConnector(request.Document, request.ConnectorId);
        if (connector is null)
            throw new InvalidDataException(Describe(issue!));
        if (connector is not Camt.Camt053StatementConnector)
        {
            if (request.Document.StatementSelector is not null
                || string.Equals(request.ConnectorId?.Trim(), Camt.Camt053StatementConnector.ConnectorId, StringComparison.OrdinalIgnoreCase)
                || Camt.Camt053StatementConnector.HasStatementEnvelope(request.Document))
                throw new InvalidDataException("Select the camt.053 connector for this statement.");
            return;
        }

        EnsureParsedAccountAuthority(request.Document, parse: null, request.ExternalAccountId);
        var scopedDocument = request.Document with { ExternalAccountId = request.ExternalAccountId, RetainedReplay = false };
        var parse = await ParseGatedAsync(connector, scopedDocument, ct).ConfigureAwait(false);
        if (parse.HasErrors)
        {
            var refusal = new InvalidDataException(string.Join(" ", parse.Issues.Select(Describe)));
            parse = await ParseGatedAsync(connector, scopedDocument with { RetainedReplay = true }, ct).ConfigureAwait(false);
            if (parse.HasErrors || await FindRetainedSourceAsync(request, parse, ct).ConfigureAwait(false) is null)
                throw refusal;
        }
        if (parse.Records.Count == 0 || parse.TotalRetainedRows > _ingressLimits.MaxRecords)
            throw new InvalidDataException("Statement retention requires a bounded, non-empty selection.");
        EnsureParsedAccountAuthority(scopedDocument, parse, request.ExternalAccountId);
        EnsureSelectedStatementPeriod(request, parse);
    }

    private async Task<StatementImportCommitResultDto> CommitCoreAsync(
        StatementImportCommitRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        // The byte cap has to be checked before this copy, not after. Every connector enforces the same
        // bound, but the copy below is what actually doubles an oversize payload in memory, and it happens
        // before the connector is even resolved — so a check that lived only in the connector would run
        // after the allocation it exists to prevent.
        if (request.Document.Content.Length > _ingressLimits.MaxDocumentBytes)
        {
            throw new InvalidDataException(
                $"Statement cannot be imported: {Describe(_ingressLimits.DocumentTooLarge(request.Document.Content.Length))}");
        }

        var capturedSourceBytes = request.Document.Content.ToArray();
        var capturedDocument = request.Document with { Content = capturedSourceBytes, RetainedReplay = false };
        var sourceKind = NormalizeSourceKind(request.SourceKind);

        StatementParseResult parse;
        IStatementConnector? connector = null;
        if (request.ConnectorId == FinancialImportBatchService.ConnectorId)
        {
            parse = await FinancialBatchManifest.ResolveAsync(financialImports, request with { Document = capturedDocument }, ct)
                .ConfigureAwait(false);
        }
        else
        {
            (connector, var resolutionIssue) = ResolveConnector(capturedDocument, request.ConnectorId);
            if (connector is null)
                throw new InvalidDataException(Describe(resolutionIssue!));
            parse = await connector.ParseAsync(capturedDocument, ct).ConfigureAwait(false);
        }

        // The record cap is enforced here, not only inside the connectors that stream it. camt.053 and
        // BAI2 refuse mid-parse, but every other connector resolves through this service too, so without
        // this check a format that accumulates rows without counting them could commit a document past
        // the configured bound.
        if (parse.TotalRetainedRows > _ingressLimits.MaxRecords)
        {
            throw new InvalidDataException(
                $"Statement cannot be imported: {Describe(_ingressLimits.TooManyRecords())}");
        }

        parse = RequireCurrencyEvidence(parse);
        InvalidDataException? refusal = null;
        if (parse.HasErrors)
        {
            var errors = parse.Issues
                .Where(static issue => issue.Severity == StatementParseIssue.ErrorSeverity)
                .Select(Describe);
            refusal = new InvalidDataException($"Statement cannot be imported: {string.Join(" ", errors)}");
            // A source retained before minor units were refused still resolves to its run. The match with
            // that run is proved below, before anything is written. A period batch has no earlier reading.
            if (connector is null)
                throw refusal;
            parse = await ParseGatedAsync(connector, capturedDocument with { RetainedReplay = true }, ct).ConfigureAwait(false);
            if (parse.HasErrors || parse.TotalRetainedRows > _ingressLimits.MaxRecords)
                throw refusal;
        }

        if (parse.Records.Count == 0)
        {
            throw new InvalidDataException("Statement produced no canonical records; nothing to import.");
        }

        EnsureParsedAccountAuthority(
            capturedDocument,
            parse,
            request.ExternalAccountId);

        EnsureSelectedStatementPeriod(request, parse);
        var replayed = refusal is null ? null
            : await FindRetainedSourceAsync(request, parse, ct).ConfigureAwait(false) ?? throw refusal;
        // Nothing was compared, so this is not a duplicate: a scheduled fetch must not count the period as
        // imported. A bank delivery still returns the receipt it already has.
        if (replayed is { ExpectedBankStatementReceiptId: null }
            && await workflow.IsIncompleteAsync(replayed.ImportId, ct).ConfigureAwait(false))
            throw new InvalidDataException(StatementRunWorkflowService.StoppedMinorUnitRun);
        if (parse.BankStatement is not null && string.IsNullOrWhiteSpace(request.ReviewId))
            throw new InvalidDataException("Preview the bank mapping and account before importing.");
        var reviewedSource = parse;
        var excluded = new Dictionary<int, string>();
        parse = await ApplyReviewedDispositionsAsync(request, parse, ct, excluded).ConfigureAwait(false);
        if (parse.Records.Count == 0)
            throw new InvalidDataException("At least one canonical row must remain included in the import.");

        // An envelope can contain economically identical sibling statements. Include the
        // selection in the canonical evidence so each has its own durable run identity.
        var artifactContent = RenderCanonicalArtifact(parse.Records, parse.SelectedStatement?.Selector);
        var artifactBytes = Encoding.UTF8.GetBytes(artifactContent);
        // Key the retained evidence on both the raw content and its canonical rendering. Keying on the
        // raw hash alone let a re-import of the same source file under a changed mapping profile — which
        // renders different canonical output — reuse the directory and overwrite the first import's
        // canonical artifact, destroying the normalized evidence that run still references. Combining
        // both hashes gives every distinct rendering its own directory, while a same-profile re-import
        // rewrites identical bytes in place and stays idempotent.
        // The fund account is part of the key too: the evidence sidecar records the fund account the
        // import was ownership-checked for, and margin views scope by it. Importing identical bytes
        // for another fund account must not overwrite that owner and move the evidence's visibility.
        var rawHash = ComputeSha256Hex(capturedSourceBytes);
        var canonicalHash = ComputeSha256Hex(artifactBytes);
        using var lease = await AcquireAccountLeaseAsync(request.FundAccountId, ct).ConfigureAwait(false);
        var backfillReplayRunId = request.ImportedBy == BackfillActor
            ? await ValidateBackfillAsync(request, parse, canonicalHash, ct).ConfigureAwait(false)
            : null;

        var ownerKey = parse.BankStatement is { } bank
            ? Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
            {
                request.TenantId,
                request.CompanyId,
                request.FundAccountId,
                request.ReviewId,
                bank.ProfileDigest,
                bank.NormalizedDigest,
                included = ReviewRowsDigest(parse.Records)
            }))[..32]
            : ComputeSha256Hex(Encoding.UTF8.GetBytes(request.FundAccountId.Trim().ToUpperInvariant()))[..16];
        var uploadId = $"sc-{rawHash}-{canonicalHash}-{ownerKey}";
        const string reconciliationDirectory = "reconciliation";
        const string retainedImportsDirectory = "statement-connector-imports";
        var retainedDirectory = _retainedPathGuard.ResolvePath(
            reconciliationDirectory,
            retainedImportsDirectory,
            uploadId);

        // Retain the raw source under its own subdirectory so a source file literally named
        // "canonical.csv" cannot overwrite (or be overwritten by) the rendered canonical artifact.
        const string sourceSubdirectory = "source";
        var safeSourceName = SanitizeFileName(request.Document.FileName);
        var retainedSourceDirectory = _retainedPathGuard.ResolvePath(
            reconciliationDirectory,
            retainedImportsDirectory,
            uploadId,
            sourceSubdirectory);
        Directory.CreateDirectory(retainedSourceDirectory);
        _retainedPathGuard.EnsurePath(retainedSourceDirectory);
        var rawPath = _retainedPathGuard.ResolvePath(
            reconciliationDirectory,
            retainedImportsDirectory,
            uploadId,
            sourceSubdirectory,
            safeSourceName);
        var canonicalPath = _retainedPathGuard.ResolvePath(
            reconciliationDirectory,
            retainedImportsDirectory,
            uploadId,
            "canonical.csv");
        var canonicalEvidencePath = _retainedPathGuard.ResolvePath(
            reconciliationDirectory,
            retainedImportsDirectory,
            uploadId,
            "canonical-evidence.json");
        var canonicalEvidence = new StatementCanonicalEvidenceArtifact(
            ConnectorId: parse.ConnectorId,
            ProfileId: parse.ProfileId,
            RetainedAtUtc: DateTimeOffset.UtcNow,
            Fingerprint: parse.Fingerprint,
            Records: parse.Records,
            AccountSnapshots: parse.AccountSnapshots ?? [],
            ActivityEvents: parse.ActivityEvents ?? [],
            ActivityCursors: parse.ActivityCursors ?? [],
            TaxLots: parse.TaxLots ?? [],
            BorrowPositions: parse.BorrowPositions ?? [],
            FundAccountId: request.FundAccountId.Trim())
        {
            SelectedStatement = parse.SelectedStatement,
            ReportedStart = parse.ReportedStart,
            ReportedEnd = parse.ReportedEnd,
            BankStatement = parse.BankStatement,
            ExecutedMappingFingerprint = parse.ExecutedMappingFingerprint
        };
        var canonicalEvidenceBytes = JsonSerializer.SerializeToUtf8Bytes(
            canonicalEvidence,
            StatementCanonicalEvidenceJsonContext.Default.StatementCanonicalEvidenceArtifact);
        _retainedPathGuard.EnsurePath(retainedDirectory);
        await AtomicFileWriter.WriteAsync(rawPath, capturedSourceBytes, ct).ConfigureAwait(false);
        _retainedPathGuard.EnsurePath(canonicalPath);
        await AtomicFileWriter.WriteAsync(canonicalPath, artifactBytes, ct).ConfigureAwait(false);
        // Raw and canonical bytes share a content address. A duplicate can still carry
        // another profile ID or timestamp, so the sidecar is immutable after its first write.
        var publishedEvidence = await RetainEvidenceOnceAsync(canonicalEvidencePath, canonicalEvidenceBytes, ct).ConfigureAwait(false);

        var runRequest = new StatementRunCreateRequest(
            Broker: sourceKind,
            SourceInstitution: request.SourceInstitution.Trim(),
            FundAccountId: request.FundAccountId.Trim(),
            ExternalAccountId: request.ExternalAccountId.Trim(),
            StatementPeriodStart: request.PeriodStart,
            StatementPeriodEnd: request.PeriodEnd,
            SourcePath: rawPath,
            OriginalFileName: request.Document.FileName,
            MappingProfileId: StatementMappingProfileRegistry.CanonicalCsvV1ProfileId,
            ToleranceProfileId: string.IsNullOrWhiteSpace(request.ToleranceProfileId)
                ? StatementToleranceProfile.DefaultProfileId
                : request.ToleranceProfileId.Trim(),
            ImportedBy: request.ImportedBy.Trim(),
            SourceFileHash: rawHash)
        {
            CanonicalSourcePath = canonicalPath,
            CanonicalArtifactHash = canonicalHash,
            ExecutedMappingFingerprint = parse.ExecutedMappingFingerprint,
            AccountingScope = request.AccountingScope
        };

        var kindSummaries = BuildKindSummaries(parse.Records);
        var relativeRaw = ToRelativeRetainedPath(uploadId, $"{sourceSubdirectory}/{safeSourceName}");
        var relativeCanonical = ToRelativeRetainedPath(uploadId, "canonical.csv");
        var relativeCanonicalEvidence = ToRelativeRetainedPath(uploadId, "canonical-evidence.json");

        // Statement run creation is idempotent: it resumes an import that is already retained rather
        // than reporting one, so a re-import of the same statement would otherwise be indisting-
        // uishable from a first import. Ask before creating, using the importer's own compatibility
        // rule — the current raw-plus-canonical identity, then the canonical-only identity that runs
        // imported before raw source hashes were retained separately still carry.
        var compatibleDuplicateKeys = request.AccountingScope is null
            ? StatementDuplicateKey.CreateCompatibleKeys(
                runRequest.FundAccountId,
                runRequest.StatementPeriodStart,
                runRequest.StatementPeriodEnd,
                rawHash,
                canonicalHash)
            : StatementDuplicateKey.CreateCompatibleKeys(
                runRequest.FundAccountId,
                runRequest.StatementPeriodStart,
                runRequest.StatementPeriodEnd,
                rawHash,
                canonicalHash,
                request.AccountingScope);
        var retainedImportIds = (await workflow.ListImportsAsync(ct).ConfigureAwait(false))
            .Select(static import => import.ImportId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingRun = backfillReplayRunId ?? compatibleDuplicateKeys.FirstOrDefault(retainedImportIds.Contains);
        if (!publishedEvidence && existingRun is null)
        {
            // A previous attempt may have stopped after the immutable sidecar was written but
            // before importing. It can be resumed only with the very same source and mapping.
            await using var stream = File.OpenRead(canonicalEvidencePath);
            var retained = await JsonSerializer.DeserializeAsync(stream,
                StatementCanonicalEvidenceJsonContext.Default.StatementCanonicalEvidenceArtifact, ct).ConfigureAwait(false);
            if (retained is null || retained.ConnectorId != parse.ConnectorId || retained.ProfileId != parse.ProfileId
                || retained.ExecutedMappingFingerprint != parse.ExecutedMappingFingerprint
                || retained.Fingerprint?.Sha256 != parse.Fingerprint.Sha256
                || !string.Equals(retained.FundAccountId, request.FundAccountId.Trim(), StringComparison.OrdinalIgnoreCase)
                || retained.Records is null || !string.Equals(canonicalHash, Sha256Digest.ComputeUtf8(
                    RenderCanonicalArtifact(retained.Records, retained.SelectedStatement?.Selector)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Retained statement evidence does not match this attempt. Resume with the original source and mapping profile.");
        }

        // The bank store owns its own transaction. Replaying this step after an interruption
        // returns the same receipt before the reconciliation workflow resumes.
        var publication = publications is null || replayed is { ExpectedBankStatementReceiptId: null } ? null : await publications.RetainAsync(
            request with { Document = capturedDocument }, reviewedSource, excluded, [], ct).ConfigureAwait(false);
        var matchRequest = runRequest.ToStatementRunRequest() with
        {
            ExpectedBankStatementReceiptId = publication?.ReceiptId,
            BankReportWorkflowId = publication?.ReceiptId is not null ? request.ReportWorkflowId : null
        };
        var retainedRunId = existingRun;
        // An attempt that stopped before its comparison was finished, for example because the Security
        // Master could not be read, compared nothing yet, so it is finished and never called a duplicate.
        // It is identified by its content and resumes from what it retained: a refetched document can
        // differ in its raw bytes, and a retry can describe the statement differently. Bank deliveries
        // resume in DuplicateResultAsync, through their published receipt. A source that states a minor unit
        // is never finished, because its retained amounts were read as major units.
        var resumesStoppedRun = replayed is null && retainedRunId is not null && publication?.ReceiptId is null
            && await workflow.IsIncompleteAsync(retainedRunId, ct).ConfigureAwait(false);
        if (retainedRunId is not null && !resumesStoppedRun)
        {
            return await DuplicateResultAsync(retainedRunId).ConfigureAwait(false);
        }

        StatementRunWorkflowResult result;
        try
        {
            result = resumesStoppedRun
                ? await workflow.ResumeAsync(retainedRunId!, ct).ConfigureAwait(false)
                : await workflow.CreateAsync(matchRequest, ct).ConfigureAwait(false);
        }
        catch (StatementAlreadyImportedException ex)
        {
            // Upgrade compatibility: a pre-hardening run may be keyed only by the canonical
            // artifact hash. Return that retained run identity instead of inventing the new
            // raw-plus-canonical key for a run that was not created.
            return await DuplicateResultAsync(ex.ExistingImportId).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already imported", StringComparison.OrdinalIgnoreCase))
        {
            return await DuplicateResultAsync(runRequest.DuplicateKey).ConfigureAwait(false);
        }

        await catalog.RecordAcceptedFingerprintAsync(parse.ProfileId, parse.Fingerprint, ct,
            parse.BankStatement?.ProfileDigest).ConfigureAwait(false);
        var breakIds = result.Breaks
            .Select(static item => item.BreakId)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var caseLinks = BuildReconciliationCaseLinks(result.Import.ImportId, result.Cases);
        var caseIds = caseLinks
            .Select(static item => item.CaseId)
            .ToArray();
        if (resumesStoppedRun && RetainedUploadOf(result.Import) is { } upload)
        {
            relativeRaw = ToRelativeRetainedPath(upload, $"{sourceSubdirectory}/{Path.GetFileName(result.Import.SourcePath)}");
            relativeCanonical = ToRelativeRetainedPath(upload, "canonical.csv");
            relativeCanonicalEvidence = ToRelativeRetainedPath(upload, "canonical-evidence.json");
        }
        var nextAction = result.Cases.Count > 0
            ? $"{result.Cases.Count} reconciliation case(s) entered the queue; review and disposition them in the reconciliation workspace."
            : "All rows matched within tolerance; no reconciliation cases were opened.";
        if (resumesStoppedRun && !string.Equals(result.Import.ToleranceProfileId, runRequest.ToleranceProfileId, StringComparison.Ordinal))
            nextAction += $" This finished an earlier import, so it was compared with the tolerance profile '{result.Import.ToleranceProfileId}' chosen then.";

        return new StatementImportCommitResultDto(
            RunId: result.Import.ImportId,
            Duplicate: false,
            RecordCount: parse.Records.Count,
            KindSummaries: kindSummaries,
            BreakCount: result.Breaks.Count,
            CaseCount: result.Cases.Count,
            RetainedSourcePath: relativeRaw,
            RetainedCanonicalPath: relativeCanonical,
            Status: "Imported",
            NextAction: nextAction)
        {
            BreakIds = breakIds,
            CaseIds = caseIds,
            ReconciliationCaseRoutes = caseLinks
                .Select(static item => item.Route)
                .ToArray(),
            ReconciliationCaseLinks = caseLinks,
            StatementPublication = publication,
            RetainedCanonicalEvidencePath = relativeCanonicalEvidence
        };

        // A resumed run keeps the delivery it was created from, which is not this one when the envelope changed.
        string? RetainedUploadOf(CanonicalStatementImport import)
        {
            var upload = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(import.SourcePath)));
            return !string.IsNullOrEmpty(upload) && string.Equals(import.SourcePath,
                _retainedPathGuard.ResolvePath(reconciliationDirectory, retainedImportsDirectory, upload, sourceSubdirectory,
                    Path.GetFileName(import.SourcePath)), StringComparison.Ordinal) ? upload : null;
        }

        async Task<StatementImportCommitResultDto> DuplicateResultAsync(string existingRunId)
        {
            var retained = await workflow.GetAsync(existingRunId, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException(
                    $"Statement import '{existingRunId}' was reported as a duplicate, but its retained reconciliation authority could not be loaded.");
            // A crash after retaining the canonical rows can leave a published receipt
            // without a completed comparison. Resume through the original checkpoint and
            // request fingerprint. A completed run always reuses its immutable evidence. A source that
            // states a minor unit is not resumed: the comparison would be new, with amounts read as major units.
            if (replayed is null && publication?.ReceiptId is not null && retained.MatchArtifactSha256 is null &&
                string.Equals(existingRunId, matchRequest.DuplicateKey, StringComparison.OrdinalIgnoreCase))
                retained = await workflow.CreateAsync(matchRequest, ct).ConfigureAwait(false);
            else if (replayed is null && retained.IsIncomplete)
                retained = await workflow.ResumeAsync(existingRunId, ct).ConfigureAwait(false);
            var retainedBreakIds = retained.Breaks
                .Select(static item => item.BreakId)
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var retainedCaseLinks = BuildReconciliationCaseLinks(
                retained.Import.ImportId,
                retained.Cases);

            return new StatementImportCommitResultDto(
                RunId: retained.Import.ImportId,
                Duplicate: true,
                RecordCount: parse.Records.Count,
                KindSummaries: kindSummaries,
                BreakCount: retained.Breaks.Count,
                CaseCount: retained.Cases.Count,
                RetainedSourcePath: relativeRaw,
                RetainedCanonicalPath: relativeCanonical,
                Status: "Duplicate",
                NextAction: replayed is null
                    ? "This statement was already imported for the fund account and period; review the existing reconciliation run."
                    : retained.IsIncomplete
                    ? StatementRunWorkflowService.StoppedMinorUnitRun
                    : "This statement was already imported, but it states a minor unit such as pence and its amounts were read as major units, so they may be 100 times too large. Correct the existing reconciliation run before relying on it.")
            {
                BreakIds = retainedBreakIds,
                CaseIds = retainedCaseLinks
                    .Select(static item => item.CaseId)
                    .ToArray(),
                ReconciliationCaseRoutes = retainedCaseLinks
                    .Select(static item => item.Route)
                    .ToArray(),
                ReconciliationCaseLinks = retainedCaseLinks,
                StatementPublication = publication,
                RetainedCanonicalEvidencePath = relativeCanonicalEvidence
            };
        }
    }

    public async Task<StatementImportValidationResult> ValidateAsync(
        StatementSourceDocument document,
        string? connectorId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(document);

        document = document with { RetainedReplay = false };
        if (document.Content.Length > _ingressLimits.MaxDocumentBytes)
        {
            return new StatementImportValidationResult(
                false,
                0,
                [Describe(_ingressLimits.DocumentTooLarge(document.Content.Length))]);
        }

        var (connector, resolutionIssue) = ResolveConnector(document, connectorId);
        if (connector is null)
        {
            return new StatementImportValidationResult(false, 0, [Describe(resolutionIssue!)]);
        }

        var parse = await connector.ParseAsync(document, ct).ConfigureAwait(false);
        if (parse.TotalRetainedRows > _ingressLimits.MaxRecords)
        {
            return new StatementImportValidationResult(
                false,
                parse.Records.Count,
                [Describe(_ingressLimits.TooManyRecords())]);
        }

        // StatementImportValidationResult.Errors is a string list, not issue objects, so the code has to
        // travel inside the text here exactly as it does in the commit throws. Preview is the only path
        // that returns StatementImportIssueDto with Code as its own field.
        parse = RequireCurrencyEvidence(parse);
        var errors = parse.Issues
            .Where(static issue => string.Equals(issue.Severity, StatementParseIssue.ErrorSeverity, StringComparison.OrdinalIgnoreCase))
            .Select(Describe)
            .ToArray();

        if (parse.HasErrors)
        {
            return new StatementImportValidationResult(false, parse.Records.Count, errors) { StatementChoices = parse.StatementChoices };
        }

        if (PreflightIssue(document, parse) is { } refusal)
        {
            return new StatementImportValidationResult(false, parse.Records.Count, [Describe(refusal)]);
        }

        return new StatementImportValidationResult(true, parse.Records.Count, errors) { SelectedStatement = parse.SelectedStatement };
    }

    /// <summary>Fetches a remote statement document through a fetch-capable connector.</summary>
    public async Task<StatementSourceDocument> FetchDocumentAsync(StatementFetchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connector = connectors.Resolve(request.ConnectorId);
        if (connector is not IFetchingStatementConnector fetching || !connector.Descriptor.SupportsRemoteFetch)
        {
            throw new NotSupportedException($"Statement connector '{request.ConnectorId}' does not support remote fetch.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExternalAccountId);
        var document = await fetching.FetchAsync(request, ct).ConfigureAwait(false);
        if (document.ExternalAccountId is not null && !AccountsMatch(document.ExternalAccountId, request.ExternalAccountId))
            throw new InvalidDataException("Fetched statement account scope conflicts with the requested external account.");

        return document with { ExternalAccountId = request.ExternalAccountId };
    }

    private static async Task<StatementParseResult> ParseGatedAsync(
        IStatementConnector connector, StatementSourceDocument document, CancellationToken ct)
        => RequireCurrencyEvidence(await connector.ParseAsync(document, ct).ConfigureAwait(false), document.RetainedReplay);

    /// <summary>
    /// The run retained for these exact source bytes, in this scope, with the canonical rows
    /// <paramref name="parse"/> renders, or null. A run retained before the raw hash was kept beside the canonical
    /// hash cannot prove its source bytes, so it does not count.
    /// </summary>
    private async Task<CanonicalStatementImport?> FindRetainedSourceAsync(
        StatementImportCommitRequest request, StatementParseResult parse, CancellationToken ct)
    {
        try
        {
            parse = await ApplyReviewedDispositionsAsync(request, parse, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The review was not made with this reading, so it proves nothing. The caller reports the refusal.
            return null;
        }
        var rawHash = ComputeSha256Hex(request.Document.Content.ToArray());
        var canonicalHash = ComputeSha256Hex(Encoding.UTF8.GetBytes(
            RenderCanonicalArtifact(parse.Records, parse.SelectedStatement?.Selector)));
        var fundAccountId = request.FundAccountId.Trim();
        var runId = (request.AccountingScope is null
            ? StatementDuplicateKey.CreateCompatibleKeys(fundAccountId, request.PeriodStart, request.PeriodEnd, rawHash, canonicalHash)
            : StatementDuplicateKey.CreateCompatibleKeys(fundAccountId, request.PeriodStart, request.PeriodEnd, rawHash, canonicalHash,
                request.AccountingScope))[0];
        return (await workflow.ListImportsAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(import => string.Equals(import.ImportId, runId, StringComparison.OrdinalIgnoreCase));
    }

    private static StatementParseResult RequireCurrencyEvidence(StatementParseResult parse, bool retainedReplay = false)
    {
        // Supplemental evidence is persisted alongside canonical rows. Its denomination
        // must meet the same gate even when a separate, valid row makes the upload non-empty.
        var currencies = parse.Records.Select(static record => record.Currency)
            .Concat((parse.AccountSnapshots ?? []).Select(static account => account.Currency))
            .Concat((parse.TaxLots ?? []).Select(static lot => lot.Currency))
            .Concat((parse.BorrowPositions ?? []).Select(static borrow => borrow.Currency))
            .Concat(UnprovenActivityCurrencies(parse));
        foreach (var currency in currencies)
        {
            if (!StatementCurrencyReading.TryMajor(currency, retainedReplay, out _, out var refusal))
            {
                return parse with
                {
                    Issues = [.. parse.Issues, StatementParseIssue.Error("ROW_INVALID_CURRENCY", refusal!, field: "Currency")]
                };
            }
            if (!CurrencyCodeCatalog.TryNormalizeRecognized(currency, out _))
            {
                return parse with
                {
                    Issues = [.. parse.Issues, StatementParseIssue.Error(
                        "ROW_INVALID_CURRENCY", "Rows and supplemental account, lot, borrow, and activity evidence require explicit recognized currency before import.", field: "Currency")]
                };
            }
        }

        return parse;
    }

    /// <summary>
    /// Activity events retained beside the canonical rows. An event mirrored by a canonical row
    /// (same transaction id) may leave its currency blank, because the row carries the currency the
    /// connector proved and that row is gated above. An event retained only as activity evidence,
    /// such as an IB Flex commission detail, has nothing else proving its denomination. An explicit
    /// currency is always gated.
    /// </summary>
    private static IEnumerable<string?> UnprovenActivityCurrencies(StatementParseResult parse)
    {
        if (parse.ActivityEvents is not { Count: > 0 } activities)
            yield break;
        var mirrored = new HashSet<string>(
            parse.Records.Select(static record => record.ExternalTransactionId).OfType<string>(),
            StringComparer.Ordinal);
        foreach (var activity in activities)
        {
            if (string.IsNullOrWhiteSpace(activity.Currency) && mirrored.Contains(activity.EventId))
                continue;
            yield return activity.Currency;
        }
    }

    private static async Task<bool> RetainEvidenceOnceAsync(string path, byte[] evidence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (File.Exists(path))
            return false;

        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await AtomicFileWriter.WriteAsync(temporaryPath, evidence, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporaryPath, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A concurrent import published this immutable selection first.
                return false;
            }

            await AtomicFileWriter.SyncDirectoryAsync(Path.GetDirectoryName(path)!, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        return true;
    }

    private static void EnsureSelectedStatementPeriod(StatementImportCommitRequest request, StatementParseResult parse)
    {
        if (parse.BankStatement is { } bank && (request.PeriodStart == default || request.PeriodEnd < request.PeriodStart ||
            bank.StatementDate < request.PeriodStart || bank.StatementDate > request.PeriodEnd ||
            parse.Records.Any(r => r.TradeDate < request.PeriodStart || r.TradeDate > request.PeriodEnd)))
            throw new InvalidDataException("The bank statement or booking dates fall outside the selected period.");
        if (parse.SelectedStatement is not { } selected)
            return;

        if (request.PeriodStart == default || request.PeriodEnd == default || request.PeriodEnd < request.PeriodStart
            || (selected.PeriodStart is { } start && start != request.PeriodStart)
            || (selected.PeriodEnd is { } end && end != request.PeriodEnd))
        {
            throw new InvalidDataException(
                "[CAMT_STATEMENT_PERIOD_MISMATCH] Supply the selected statement's period. Its declared bounds must agree with the requested reconciliation period.");
        }
    }

    private static StatementParseIssue? PreflightIssue(StatementSourceDocument document, StatementParseResult parse)
    {
        if (!string.IsNullOrWhiteSpace(document.ExternalAccountId)
            && ParsedAccountIssue(parse, document.ExternalAccountId) is { } issue)
            return issue;

        return parse.Records.Count == 0 && !parse.HasErrors ? EmptyStatementIssue() : null;
    }

    private static StatementParseIssue EmptyStatementIssue()
        => StatementParseIssue.Error("STATEMENT_EMPTY", "Statement produced no canonical records; nothing to import.");

    private static StatementParseIssue? ParsedAccountIssue(StatementParseResult parse, string account)
    {
        if (parse.Records.Any(row => string.IsNullOrWhiteSpace(row.Account) || !AccountsMatch(row.Account, account)))
        {
            return StatementParseIssue.Error("ACCOUNT_SCOPE_MISMATCH",
                "Statement contains a missing or conflicting parsed account identity; every row must match the authorized external account.");
        }

        // Lot and borrow observations may inherit their enclosing portfolio account. An explicit
        // account on either observation cannot override that scope. Account snapshots require an id.
        if (parse.AccountSnapshots?.Any(row => string.IsNullOrWhiteSpace(row.AccountId) || !AccountsMatch(row.AccountId, account)) == true
            || parse.TaxLots?.Any(row => row.AccountId is not null && !AccountsMatch(row.AccountId, account)) == true
            || parse.BorrowPositions?.Any(row => row.AccountId is not null && !AccountsMatch(row.AccountId, account)) == true)
        {
            return StatementParseIssue.Error("ACCOUNT_SCOPE_MISMATCH",
                "Supplemental account, tax lot, or borrow evidence conflicts with the external account scope.");
        }

        return null;
    }

    private static void EnsureParsedAccountAuthority(
        StatementSourceDocument document,
        StatementParseResult? parse,
        string externalAccountId)
    {
        if (string.IsNullOrWhiteSpace(externalAccountId))
        {
            throw new InvalidDataException(
                "Statement import requires an authorized external account before parsed records can be retained.");
        }

        if (!string.IsNullOrWhiteSpace(document.ExternalAccountId)
            && !AccountsMatch(document.ExternalAccountId, externalAccountId))
        {
            throw new InvalidDataException(
                "The uploaded statement account scope conflicts with the authorized external account.");
        }

        // A null parse binds the document scope before any rows are disclosed.
        if (parse is not null && ParsedAccountIssue(parse, externalAccountId) is { } issue)
            throw new InvalidDataException(Describe(issue));
    }

    private static bool AccountsMatch(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private (IStatementConnector? Connector, StatementParseIssue? Issue) ResolveConnector(
        StatementSourceDocument document,
        string? connectorId)
    {
        if (!string.IsNullOrWhiteSpace(connectorId))
        {
            try
            {
                return ResolveSelection(connectors.Resolve(connectorId));
            }
            catch (NotSupportedException ex)
            {
                return (null, StatementParseIssue.Error("CONNECTOR_NOT_FOUND", ex.Message));
            }
        }

        var detected = connectors.Detect(document, out var issue);
        return detected is null ? (null, issue) : ResolveSelection(detected);

        (IStatementConnector?, StatementParseIssue?) ResolveSelection(IStatementConnector connector)
            => document.StatementSelector is not null && connector.Descriptor.ConnectorId != Camt.Camt053StatementConnector.ConnectorId
                ? (null, StatementParseIssue.Error("STATEMENT_SELECTION_UNSUPPORTED", "The selected connector does not support statement selection."))
                : (connector, null);
    }

    private async Task<IReadOnlyList<StatementProfileSuggestionDto>> SuggestProfilesAsync(
        IStatementConnector connector,
        StatementParseResult parse,
        CancellationToken ct)
    {
        if (parse.DetectedColumns.Count == 0
            || !string.Equals(connector.Descriptor.ConnectorId, CsvStatementConnector.ConnectorId, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var profiles = await catalog.ListAsync(ct).ConfigureAwait(false);
        return profiles
            .Where(static profile => string.Equals(profile.Format, StatementMappingProfileDocument.CsvFormat, StringComparison.OrdinalIgnoreCase))
            .Select(profile => new StatementProfileSuggestionDto(
                profile.ProfileId,
                profile.DisplayName,
                StatementColumnConfidenceScorer.ScoreProfile(parse.DetectedColumns, profile)))
            .Where(static suggestion => suggestion.Score > 0m)
            .OrderByDescending(static suggestion => suggestion.Score)
            .ThenBy(static suggestion => suggestion.ProfileId, StringComparer.OrdinalIgnoreCase)
            .Take(MaxProfileSuggestions)
            .ToArray();
    }

    private static StatementImportPreviewDto BuildPreview(
        string connectorId,
        string connectorDisplayName,
        string? profileId,
        StatementSourceDocument document,
        StatementParseResult? parse,
        IReadOnlyList<StatementParseIssue> extraIssues,
        IReadOnlyList<StatementProfileSuggestionDto> suggestions)
    {
        var issues = (parse?.Issues ?? []).Concat(extraIssues)
            .Select(static issue => new StatementImportIssueDto(issue.Code, issue.Severity, issue.RowNumber, issue.Field, issue.Message))
            .ToArray();
        var hasErrors = issues.Any(static issue =>
            string.Equals(issue.Severity, StatementParseIssue.ErrorSeverity, StringComparison.OrdinalIgnoreCase));
        var records = parse?.Records ?? [];

        return new StatementImportPreviewDto(
            ConnectorId: connectorId,
            ConnectorDisplayName: connectorDisplayName,
            ProfileId: parse?.ProfileId ?? profileId,
            FileName: document.FileName,
            FileSizeBytes: document.Content.Length,
            DetectedColumns: parse?.DetectedColumns ?? [],
            ColumnMappings: (parse?.ColumnMappings ?? [])
                .Select(static mapping => new StatementColumnMappingDto(
                    mapping.SourceColumn,
                    mapping.CanonicalField?.ToString(),
                    (StatementColumnConfidenceDto)mapping.Confidence,
                    mapping.Score,
                    mapping.Rationale))
                .ToArray(),
            RecordCount: records.Count,
            KindSummaries: BuildKindSummaries(records),
            Issues: issues,
            ProfileSuggestions: suggestions,
            Status: hasErrors ? NeedsAttentionStatus : ReadyStatus,
            NextAction: hasErrors
                ? "Resolve the blocking issues (adjust the mapping profile or repair the source file), then preview again."
                : "Review the per-column mappings and per-kind records, then commit the import into the reconciliation queue.")
        {
            BankStatement = parse?.BankStatement,
            StatementChoices = parse?.StatementChoices ?? [],
            AccountSnapshots = (parse?.AccountSnapshots ?? [])
                .Select(static snapshot => new StatementAccountSnapshotPreviewDto(
                    snapshot.ProviderId,
                    snapshot.AccountId,
                    snapshot.AsOf,
                    snapshot.Currency,
                    snapshot.Status,
                    snapshot.MarginRegime.ToString(),
                    snapshot.Cash,
                    snapshot.Equity,
                    snapshot.BuyingPower,
                    snapshot.InitialMargin,
                    snapshot.MaintenanceMargin,
                    snapshot.ExcessLiquidity,
                    snapshot.MarginLoan,
                    snapshot.Multiplier,
                    snapshot.TradingBlocked,
                    snapshot.TransfersBlocked,
                    snapshot.AccountBlocked,
                    snapshot.ShortingEnabled,
                    snapshot.OptionsApprovedLevel,
                    snapshot.OptionsTradingLevel,
                    snapshot.Restrictions ?? []))
                .ToArray(),
            ActivitySubtypeSummaries = (parse?.ActivityEvents ?? [])
                .GroupBy(static activity => new { activity.Category, activity.Subtype })
                .OrderBy(static group => group.Key.Category)
                .ThenBy(static group => group.Key.Subtype)
                .Select(static group => new StatementActivitySubtypeSummaryDto(
                    group.Key.Category.ToString(),
                    group.Key.Subtype.ToString(),
                    group.Count()))
                .ToArray(),
            ActivityCompleteness = (parse?.ActivityCursors ?? [])
                .Select(static cursor => new StatementActivityCompletenessDto(
                    cursor.LastEventId,
                    cursor.HighWatermark,
                    cursor.PageCount,
                    cursor.SourceRecordCount,
                    cursor.IsComplete))
                .ToArray(),
            TaxLotCount = parse?.TaxLots?.Count ?? 0,
            BorrowPositionCount = parse?.BorrowPositions?.Count ?? 0
        };
    }

    private static IReadOnlyList<StatementKindSummaryDto> BuildKindSummaries(IReadOnlyList<StatementCanonicalRecord> records)
        => records
            .GroupBy(static record => record.Kind)
            .OrderBy(static group => group.Key)
            .Select(static group => new StatementKindSummaryDto(
                group.Key.ToString(),
                group.Count(),
                group.Take(SamplesPerKind)
                    .Select(static record => new StatementRecordPreviewDto(
                        record.Kind.ToString(),
                        record.Account,
                        record.Symbol,
                        record.Quantity,
                        record.Price,
                        record.CashAmount,
                        record.ActivityType,
                        record.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        record.SettlementDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        record.Currency,
                        record.FeesCommission,
                        record.ExternalTransactionId,
                        record.ActivityCategory,
                        record.ActivitySubtype,
                        record.ProviderActivityCode,
                        record.RelatedTransactionId,
                        record.OrderId,
                        record.Description)
                    {
                        SecurityId = record.SecurityId,
                        ReportedRealizedGain = record.ReportedRealizedGain,
                        JournalPreview = record.JournalPreview,
                        BankSource = record.BankSource
                    })
                    .ToArray()))
            .ToArray();

    /// <summary>
    /// Renders records to the canonical CSV artifact deterministically: fixed column order,
    /// invariant formatting, LF endings, and reversible CSV quoting, so the same source file
    /// always produces byte-identical bytes and therefore the same duplicate key.
    /// </summary>
    private static string ComputeSha256Hex(ReadOnlySpan<byte> content)
        => Sha256Digest.Compute(content);

    internal static string RenderCanonicalArtifact(IReadOnlyList<StatementCanonicalRecord> records, string? statementSelector = null)
    {
        var builder = new StringBuilder();
        var gain = records.Any(record => record.ReportedRealizedGain.HasValue);
        var measured = gain || records.Any(record => record.JournalPreview is not null);
        var receiptMetadata = measured || statementSelector is not null || records.Any(record => record.SecurityId.HasValue || record.ReceiptAllocations is not null
            || record.ObligationKey is not null || record.ProjectedCashFlowId.HasValue);
        builder.Append(string.Join(',', CanonicalArtifactHeader));
        if (receiptMetadata)
            builder.Append(",marketValue,accruedInterest,securityId,receiptAllocations,obligationKey,projectedCashFlowId");
        if (statementSelector is not null || measured)
            builder.Append(",statementSelector");
        if (measured)
            builder.Append(",purchaseComponents");
        if (gain)
            builder.Append(",reportedRealizedGain");
        builder.Append('\n');
        foreach (var record in records)
        {
            builder
                .Append(EncodeArtifactValue(record.Account)).Append(',')
                .Append(EncodeArtifactValue(record.Symbol)).Append(',')
                .Append(record.Quantity.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(record.Price.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(record.CashAmount.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(EncodeArtifactValue(record.ActivityType)).Append(',')
                .Append(record.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                .Append(record.SettlementDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                .Append(EncodeArtifactValue(record.Currency)).Append(',')
                .Append(EncodeArtifactValue(record.FeesCommission?.ToString(CultureInfo.InvariantCulture))).Append(',')
                .Append(EncodeArtifactValue(record.ExternalTransactionId)).Append(',')
                .Append(EncodeArtifactValue(record.ActivityCategory)).Append(',')
                .Append(EncodeArtifactValue(record.ActivitySubtype)).Append(',')
                .Append(EncodeArtifactValue(record.ProviderActivityCode)).Append(',')
                .Append(EncodeArtifactValue(record.RelatedTransactionId)).Append(',')
                .Append(EncodeArtifactValue(record.OrderId)).Append(',')
                .Append(EncodeArtifactValue(record.Description));
            if (receiptMetadata)
                builder.Append(",,,").Append(record.SecurityId?.ToString("D")).Append(',')
                    .Append(EncodeArtifactValue(record.ReceiptAllocations)).Append(',')
                    .Append(EncodeArtifactValue(record.ObligationKey)).Append(',')
                    .Append(record.ProjectedCashFlowId?.ToString("D"));
            if (statementSelector is not null || measured)
                builder.Append(',').Append(EncodeArtifactValue(statementSelector));
            if (measured)
                builder.Append(',').Append(record.JournalPreview is { } preview
                    ? EncodeArtifactValue(JsonSerializer.Serialize(preview.Components)) : string.Empty);
            if (gain)
                builder.Append(',').Append(record.ReportedRealizedGain?.ToString(CultureInfo.InvariantCulture));
            builder.Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Encodes one canonical value without discarding source characters. The downstream parser
    /// accepts quoted commas, doubled quotes, and quoted line breaks.
    /// </summary>
    private static string EncodeArtifactValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <summary>
    /// Renders an issue with its stable code intact for the two paths that report as text. Preview is the
    /// only one that returns the code as its own field, on StatementImportIssueDto; commit throws an
    /// InvalidDataException carrying a message, and validate returns StatementImportValidationResult
    /// whose Errors is a list of strings. Without this, the same document yielded an actionable
    /// STATEMENT_DOCUMENT_TOO_LARGE from preview and prose a caller cannot branch on from either of the
    /// others. The code is the part an operator or a client can act on programmatically, so it belongs in
    /// the text wherever the text is all that survives.
    /// </summary>
    private static string Describe(StatementParseIssue issue)
        => issue.RowNumber is { } row
            ? $"[{issue.Code}] Row {row}: {issue.Message}"
            : $"[{issue.Code}] {issue.Message}";

    private static string NormalizeSourceKind(string sourceKind)
    {
        var normalized = sourceKind?.Trim().ToLowerInvariant();
        return normalized is "broker" or "custodian"
            ? normalized
            : throw new InvalidDataException($"Statement source kind '{sourceKind}' is not supported for connector imports. Use 'broker' or 'custodian'.");
    }

    private static string SanitizeFileName(string fileName)
    {
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            return "statement.dat";
        }

        foreach (var character in Path.GetInvalidFileNameChars())
        {
            safeName = safeName.Replace(character, '-');
        }

        try
        {
            RootedPathGuard.ValidatePathSegment(safeName, nameof(fileName));
            return safeName;
        }
        catch (ArgumentException)
        {
            return "statement.dat";
        }
    }

    private static string ToRelativeRetainedPath(string uploadId, string fileName)
        => string.Join('/', "reconciliation", "statement-connector-imports", uploadId, fileName);

    internal static IReadOnlyList<StatementImportReconciliationCaseLinkDto> BuildReconciliationCaseLinks(
        string runId,
        IReadOnlyList<ReconciliationCase> cases)
        => cases
            .Where(static item => !string.IsNullOrWhiteSpace(item.CaseId))
            .GroupBy(static item => item.CaseId, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .OrderBy(static item => item.CaseId, StringComparer.OrdinalIgnoreCase)
            .Select(reconciliationCase =>
            {
                var caseId = reconciliationCase.CaseId.Trim();
                var breakId = ResolveBreakIdFromCaseId(caseId);
                return new StatementImportReconciliationCaseLinkDto(
                    CaseId: caseId,
                    BreakId: breakId,
                    Route: BuildReconciliationCaseRoute(runId, caseId, breakId),
                    Label: breakId is null
                        ? $"Reconciliation case {caseId}"
                        : $"Reconciliation case {caseId} for break {breakId}",
                    Status: NormalizeCaseText(reconciliationCase.Status, "Open"),
                    Priority: NormalizeCaseText(reconciliationCase.Priority, "Normal"),
                    Reason: NormalizeCaseText(reconciliationCase.Reason, "Statement import created a reconciliation case."),
                    SuggestedNextAction: NormalizeCaseText(
                        reconciliationCase.BreakExplanation?.SuggestedNextAction,
                        "Assign the case, compare retained statement evidence to Meridian records, then attach support before disposition."));
            })
            .ToArray();

    private static string BuildReconciliationCaseRoute(string runId, string caseId, string? breakId = null)
    {
        var route = "/accounting/reconciliation/match"
            + $"?runId={Uri.EscapeDataString(runId)}"
            + $"&caseId={Uri.EscapeDataString(caseId)}";

        var resolvedBreakId = string.IsNullOrWhiteSpace(breakId)
            ? ResolveBreakIdFromCaseId(caseId)
            : breakId.Trim();
        if (!string.IsNullOrWhiteSpace(resolvedBreakId))
        {
            route += $"&breakId={Uri.EscapeDataString(resolvedBreakId)}";
        }

        return route;
    }

    private static string? ResolveBreakIdFromCaseId(string caseId)
    {
        const string casePrefix = "case:";
        if (!caseId.StartsWith(casePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var breakId = caseId[casePrefix.Length..].Trim();
        return string.IsNullOrWhiteSpace(breakId) ? null : breakId;
    }

    private static string NormalizeCaseText(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
