using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Brings journals from an external (or another Meridian installation's) general ledger into the
/// manual journal workbench. Three separated steps:
/// <list type="number">
/// <item>Preview: parse under a versioned profile, classify each journal against retained drafts
/// by stable source identity, and run the workbench's own read-only validation. Nothing is written.</item>
/// <item>Accept: only with the exact preview fingerprint; creates workbench drafts for new journals.</item>
/// <item>Approval and posting: unchanged workbench maker-checker lifecycle. This service never posts.</item>
/// </list>
/// A changed source journal under an already-imported identity is reported as a correction and is
/// never applied; the retained draft and its original source evidence stay as they were.
/// </summary>
public sealed class JournalFileImportService(
    IManualJournalEntryWorkbenchService workbench,
    IManualJournalEntryDraftStore drafts,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<JournalFileImportPreviewDto> PreviewAsync(PreviewJournalFileImportRequestDto request, CancellationToken ct = default)
        => (await BuildPreviewAsync(request, ct).ConfigureAwait(false)).Preview;

    public async Task<JournalFileImportReceiptDto> AcceptAsync(AcceptJournalFileImportRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Preview);
        if (string.IsNullOrWhiteSpace(request.ExpectedPreviewFingerprint))
            throw new ArgumentException("Acceptance requires the fingerprint of the preview that was reviewed.");
        var (preview, staged) = await BuildPreviewAsync(request.Preview, ct).ConfigureAwait(false);
        if (!string.Equals(preview.PreviewFingerprint, request.ExpectedPreviewFingerprint.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The file, profile revision, ledger book or retained drafts changed after the preview was reviewed. Preview again before accepting.");

        var selected = request.ExternalJournalIds is null
            ? null
            : request.ExternalJournalIds.Select(id => id.Trim()).ToHashSet(StringComparer.Ordinal);
        if (selected is not null)
        {
            var unknown = selected.Where(id => preview.Journals.All(journal => journal.ExternalJournalId != id)).ToArray();
            if (unknown.Length > 0)
                throw new ArgumentException($"Journal '{unknown[0]}' is not in the previewed file.");
        }

        var source = request.Preview;
        var profileFingerprint = preview.ProfileFingerprint;
        var created = new List<JournalFileImportCreatedDraftDto>();
        var notSelected = new List<string>();
        foreach (var journal in preview.Journals.Where(journal => journal.Disposition == JournalFileJournalDispositionDto.New))
        {
            ct.ThrowIfCancellationRequested();
            if (selected is not null && !selected.Contains(journal.ExternalJournalId))
            {
                notSelected.Add(journal.ExternalJournalId);
                continue;
            }
            var draft = BuildDraft(source, staged[journal.ExternalJournalId], journal);
            // Ordinary (untrusted) workbench save: the same validation, scope, audit and version
            // rules as an operator-entered draft. Drafts are created one journal at a time, each
            // with a deterministic identity, so an interruption leaves whole journals and a resumed
            // preview classifies the already-created ones as duplicates.
            var saved = await workbench.SaveDraftAsync(new SaveManualJournalEntryDraftRequest(
                draft, source.Actor,
                CorrelationId: preview.PreviewFingerprint,
                EvidenceLinks: [JournalFileStaging.EvidenceLink(preview.SourceNamespace, journal.ExternalJournalId,
                    journal.ContentSha256, preview.FileSha256, source.Profile, profileFingerprint)],
                LedgerBookId: source.LedgerBookId,
                TenantId: source.TenantId,
                CompanyId: source.CompanyId), ct).ConfigureAwait(false);
            created.Add(new(journal.ExternalJournalId, saved.JournalEntryId, saved.Version));
        }

        var acceptedAt = _clock.GetUtcNow();
        return new JournalFileImportReceiptDto(
            ReceiptId: Sha256Digest.ComputeUtf8(string.Join('|', preview.PreviewFingerprint, source.Actor,
                acceptedAt.ToString("O", CultureInfo.InvariantCulture)))[..32],
            PreviewFingerprint: preview.PreviewFingerprint,
            FileSha256: preview.FileSha256,
            ProfileFingerprint: profileFingerprint,
            SourceNamespace: preview.SourceNamespace,
            FundProfileId: source.FundProfileId,
            LedgerBookId: source.LedgerBookId,
            Actor: source.Actor,
            AcceptedAtUtc: acceptedAt,
            CreatedDrafts: created,
            SkippedDuplicates: Ids(preview, JournalFileJournalDispositionDto.Duplicate),
            UnappliedCorrections: Ids(preview, JournalFileJournalDispositionDto.Correction),
            RejectedJournals: Ids(preview, JournalFileJournalDispositionDto.Invalid),
            NotSelected: notSelected,
            CurrencyTotals: preview.CurrencyTotals);
    }

    private async Task<(JournalFileImportPreviewDto Preview, IReadOnlyDictionary<string, StagedJournalFileJournal> Staged)> BuildPreviewAsync(
        PreviewJournalFileImportRequestDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Profile);
        if (string.IsNullOrWhiteSpace(request.FundProfileId))
            throw new ArgumentException("Select the fund profile the journals belong to.");
        if (request.LedgerBookId == Guid.Empty)
            throw new ArgumentException("Select the exact ledger book; imported journals are never routed to a book by guess.");
        if (string.IsNullOrWhiteSpace(request.Actor))
            throw new ArgumentException("An actor is required.");
        if (string.IsNullOrWhiteSpace(request.ContentBase64))
            throw new ArgumentException("Attach the journal file.");
        if (request.ContentBase64.Length > (JournalFileStaging.MaxFileBytes / 3 + 1) * 4)
            throw new ArgumentException($"The journal file exceeds {JournalFileStaging.MaxFileBytes} bytes.");
        byte[] content;
        try
        {
            content = Convert.FromBase64String(request.ContentBase64);
        }
        catch (FormatException)
        {
            throw new ArgumentException("The journal file content is not valid base64.");
        }

        var profile = request.Profile;
        var stagingResult = JournalFileStaging.Stage(profile, content, ct);
        var profileFingerprint = JournalFileStaging.ProfileFingerprint(profile);
        var tenantId = Normalize(request.TenantId);
        var companyId = Normalize(request.CompanyId);
        var retained = stagingResult.Journals.Count == 0
            ? []
            : await drafts.ListAsync(request.FundProfileId, request.LedgerBookId, ct, tenantId, companyId).ConfigureAwait(false);
        var byIdentity = retained
            .Where(draft => draft.TreasuryContext?.IdempotencyKey is not null)
            .GroupBy(draft => draft.TreasuryContext!.IdempotencyKey!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(draft => draft.CreatedAtUtc).ToArray(), StringComparer.Ordinal);
        var byId = retained.ToDictionary(draft => draft.JournalEntryId);

        var journals = new List<JournalFileImportJournalDto>();
        foreach (var staged in stagingResult.Journals)
        {
            ct.ThrowIfCancellationRequested();
            var identity = JournalFileStaging.SourceIdentity(profile.SourceNamespace, staged.ExternalJournalId);
            var proposedId = JournalFileStaging.ProposedJournalEntryId(tenantId, companyId, request.FundProfileId, request.LedgerBookId, identity);
            var issues = staged.Issues.ToList();
            ManualJournalEntryDraftDto? match = null;
            string? retainedHash = null;
            JournalFileJournalDispositionDto disposition;
            if (byIdentity.TryGetValue(identity, out var matches))
            {
                match = matches[0];
                retainedHash = JournalFileStaging.RetainedContentSha256(match.EvidenceLinks, profile.SourceNamespace, staged.ExternalJournalId);
                if (matches.Length > 1)
                    issues.Add(new("source-identity-ambiguous", $"{matches.Length} retained drafts already claim this source identity; resolve them in the workbench first.", null, staged.ExternalJournalId));
                if (retainedHash is null)
                    issues.Add(new("source-identity-unverifiable", "A retained draft claims this source identity without imported source evidence; it was not created by a file import and is left untouched.", null, staged.ExternalJournalId));
                disposition = issues.Count > 0 ? JournalFileJournalDispositionDto.Invalid
                    : retainedHash == staged.ContentSha256 ? JournalFileJournalDispositionDto.Duplicate
                    : JournalFileJournalDispositionDto.Correction;
                if (disposition == JournalFileJournalDispositionDto.Correction)
                    issues.Add(new("source-revised", $"The source now reports different content for a journal imported earlier (retained draft {match.JournalEntryId:D} is {match.Status}). The original is kept; apply the change through the workbench's governed correction (reverse and rebook) after review.", null, staged.ExternalJournalId));
            }
            else if (byId.TryGetValue(proposedId, out var collision))
            {
                match = collision;
                issues.Add(new("proposed-id-collision", "The deterministic draft identity is already used by an unrelated draft.", null, staged.ExternalJournalId));
                disposition = JournalFileJournalDispositionDto.Invalid;
            }
            else if (!staged.IsValid)
                disposition = JournalFileJournalDispositionDto.Invalid;
            else
            {
                var draft = BuildDraft(request with { TenantId = tenantId, CompanyId = companyId }, staged, null, proposedId);
                var validated = await workbench.ValidateDraftAsync(new ValidateManualJournalEntryDraftRequest(
                    draft, request.Actor, LedgerBookId: request.LedgerBookId, TenantId: tenantId, CompanyId: companyId), ct).ConfigureAwait(false);
                foreach (var issue in validated.ValidationIssues.Where(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical))
                    issues.Add(new("workbench:" + issue.Code, issue.Message, null, staged.ExternalJournalId, issue.TargetId));
                disposition = issues.Count > 0 ? JournalFileJournalDispositionDto.Invalid : JournalFileJournalDispositionDto.New;
            }

            journals.Add(new JournalFileImportJournalDto(
                staged.ExternalJournalId, identity, disposition, staged.AccountingDate, staged.Currency,
                staged.TotalDebits, staged.TotalCredits, staged.ContentSha256, proposedId, staged.Lines, issues,
                staged.Memo, match?.JournalEntryId, retainedHash, match?.Status.ToString()));
        }

        var stagedIds = journals.Select(journal => journal.ProposedJournalEntryId).ToHashSet();
        var stagedById = stagingResult.Journals.ToDictionary(journal => journal.ExternalJournalId, StringComparer.Ordinal);
        var rejectedCsv = JournalFileStaging.BuildRejectedRowsCsv(stagingResult.Headers,
            journals.Where(journal => journal.Disposition == JournalFileJournalDispositionDto.Invalid)
                .Select(journal => (stagedById[journal.ExternalJournalId].SourceRows, journal.Issues)),
            stagingResult.FileIssues, stagingResult.UnattributedRejectedRows);
        var totals = CurrencyTotals(journals);
        var touched = journals.Select(journal => journal.RetainedJournalEntryId).Where(id => id is not null).ToHashSet();
        var fingerprint = PreviewFingerprint(request, tenantId, companyId, stagingResult.FileSha256, profileFingerprint, journals,
            retained.Where(draft => touched.Contains(draft.JournalEntryId) || stagedIds.Contains(draft.JournalEntryId)).ToArray());
        var preview = new JournalFileImportPreviewDto(
            fingerprint, stagingResult.FileSha256, profileFingerprint, profile.ProfileId, profile.Revision,
            profile.SourceNamespace, stagingResult.SchemaCompatible, stagingResult.DataRowCount, journals,
            stagingResult.FileIssues, totals, stagingResult.UnmappedAccounts, stagingResult.NotCarriedColumns,
            rejectedCsv, _clock.GetUtcNow());
        return (preview, stagedById);
    }

    private static ManualJournalEntryDraftDto BuildDraft(PreviewJournalFileImportRequestDto request,
        StagedJournalFileJournal staged, JournalFileImportJournalDto? previewed, Guid? proposedId = null)
    {
        var identity = JournalFileStaging.SourceIdentity(request.Profile.SourceNamespace, staged.ExternalJournalId);
        var id = previewed?.ProposedJournalEntryId ?? proposedId ?? throw new InvalidOperationException("A proposed journal identity is required.");
        var currency = staged.Currency ?? throw new InvalidOperationException("A staged journal without one currency cannot become a draft.");
        var date = staged.AccountingDate ?? throw new InvalidOperationException("A staged journal without an accounting date cannot become a draft.");
        var memo = staged.Memo ?? $"Imported journal {staged.ExternalJournalId} ({request.Profile.SourceNamespace})";
        var lines = staged.Lines.Select((line, index) => new ManualJournalEntryLineDto(
            LineId: $"{index + 1:D4}-row{line.RowNumber.ToString(CultureInfo.InvariantCulture)}",
            Side: line.Side,
            Amount: line.Amount,
            Currency: currency,
            AccountPath: line.AccountPath ?? throw new InvalidOperationException("An unmapped line cannot become a draft line."),
            Description: line.Memo)).ToArray();
        var now = DateTimeOffset.UnixEpoch;
        return new ManualJournalEntryDraftDto(
            JournalEntryId: id,
            Status: ManualJournalEntryStatusDto.Draft,
            FundProfileId: request.FundProfileId,
            LedgerBookId: request.LedgerBookId,
            AccountingBasis: request.AccountingBasis,
            AccountingDate: date,
            PeriodId: null,
            EntityId: null,
            FundNodeId: null,
            Currency: currency,
            Memo: memo,
            PreparedBy: request.Actor,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            Version: 0,
            Lines: lines,
            EvidenceLinks: [],
            ValidationIssues: [],
            TreasuryContext: new TreasuryLedgerContextDto(EffectiveDate: date, IdempotencyKey: identity),
            TenantId: Normalize(request.TenantId),
            CompanyId: Normalize(request.CompanyId));
    }

    private static IReadOnlyList<JournalFileImportCurrencyTotalDto> CurrencyTotals(IEnumerable<JournalFileImportJournalDto> journals)
        => journals
            .GroupBy(journal => journal.Currency ?? "(unresolved)", StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new JournalFileImportCurrencyTotalDto(
                group.Key,
                group.Count(),
                group.Sum(journal => journal.TotalDebits),
                group.Sum(journal => journal.TotalCredits),
                Debits(group, JournalFileJournalDispositionDto.New),
                Debits(group, JournalFileJournalDispositionDto.Duplicate),
                Debits(group, JournalFileJournalDispositionDto.Correction),
                Debits(group, JournalFileJournalDispositionDto.Invalid)))
            .ToArray();

    private static decimal Debits(IEnumerable<JournalFileImportJournalDto> journals, JournalFileJournalDispositionDto disposition)
        => journals.Where(journal => journal.Disposition == disposition).Sum(journal => journal.TotalDebits);

    private static IReadOnlyList<string> Ids(JournalFileImportPreviewDto preview, JournalFileJournalDispositionDto disposition)
        => preview.Journals.Where(journal => journal.Disposition == disposition).Select(journal => journal.ExternalJournalId).ToArray();

    /// <summary>
    /// Binds acceptance to everything the reviewer saw: the file bytes, the profile fingerprint, the
    /// target scope and basis, every journal's disposition and issues, and the version and status of
    /// every retained draft those journals resolve to. Any change to these between preview and acceptance is refused.
    /// </summary>
    private static string PreviewFingerprint(PreviewJournalFileImportRequestDto request, string? tenantId, string? companyId,
        string fileSha256, string profileFingerprint, IReadOnlyList<JournalFileImportJournalDto> journals,
        IReadOnlyList<ManualJournalEntryDraftDto> retained)
    {
        var builder = new StringBuilder()
            .Append(JournalFileImportPreviewDto.ContractVersion).Append('|')
            .Append(fileSha256).Append('|').Append(profileFingerprint).Append('|')
            .Append(tenantId).Append('|').Append(companyId).Append('|')
            .Append(request.FundProfileId.Trim().ToLowerInvariant()).Append('|')
            .Append(request.LedgerBookId.ToString("D")).Append('|').Append(request.AccountingBasis).Append('\n');
        foreach (var journal in journals.OrderBy(journal => journal.ExternalJournalId, StringComparer.Ordinal))
            builder.Append(journal.ExternalJournalId).Append('|').Append(journal.Disposition).Append('|')
                .Append(journal.ContentSha256).Append('|').Append(string.Join(',', journal.Issues.Select(issue => issue.Code))).Append('\n');
        foreach (var draft in retained.OrderBy(draft => draft.JournalEntryId))
            builder.Append(draft.JournalEntryId.ToString("D")).Append('@').Append(draft.Version.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(draft.Status).Append('\n');
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
