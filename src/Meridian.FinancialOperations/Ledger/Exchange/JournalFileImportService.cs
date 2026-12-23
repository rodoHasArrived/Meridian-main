using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.FinancialOperations.Ledger.Exchange;

/// <summary>
/// Facts about one source journal that a delimited file cannot carry: the resolved Security Master
/// identity of its instrument, and links to the evidence the journal was derived from. They are
/// written on the draft and never take part in the journal's content hash, so a security merged or
/// re-resolved later is not mistaken for a correction by the source.
/// </summary>
public sealed record JournalFileDraftContext(
    IReadOnlyList<string> EvidenceLinks,
    Guid? SecurityId = null,
    string? SecurityDisplayName = null,
    IReadOnlySet<string>? SecurityAccounts = null);

/// <summary>
/// Brings journals from an external (or another Meridian installation's) general ledger into the
/// manual journal workbench. Three separated steps:
/// <list type="number">
/// <item>Preview: parse under a versioned profile, classify each journal against retained drafts
/// by stable source identity and retained economics, and run the workbench's own read-only
/// validation. Nothing is written.</item>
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

    private sealed record PreviewState(
        JournalFileImportPreviewDto Preview,
        PreviewJournalFileImportRequestDto Request,
        IReadOnlyDictionary<string, StagedJournalFileJournal> Staged,
        int UnattributedRejectedRows);

    public async Task<JournalFileImportPreviewDto> PreviewAsync(PreviewJournalFileImportRequestDto request, CancellationToken ct = default,
        IReadOnlyDictionary<string, JournalFileDraftContext>? contexts = null)
        => (await BuildPreviewAsync(request, contexts, ct).ConfigureAwait(false)).Preview;

    public async Task<JournalFileImportReceiptDto> AcceptAsync(AcceptJournalFileImportRequestDto request, CancellationToken ct = default,
        IReadOnlyList<string>? reportGroupPrincipalIds = null,
        IReadOnlyDictionary<string, JournalFileDraftContext>? contexts = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Preview);
        if (string.IsNullOrWhiteSpace(request.ExpectedPreviewFingerprint))
            throw new ArgumentException("Acceptance requires the fingerprint of the preview that was reviewed.");
        var state = await BuildPreviewAsync(request.Preview, contexts, ct).ConfigureAwait(false);
        var preview = state.Preview;
        if (!string.Equals(preview.PreviewFingerprint, request.ExpectedPreviewFingerprint.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The file, profile revision, ledger book or retained drafts changed after the preview was reviewed. Preview again before accepting.");
        if (state.UnattributedRejectedRows > 0)
            throw new InvalidOperationException(
                $"{state.UnattributedRejectedRows} rejected row(s) could not be attributed to a journal, so any journal could be missing lines. Correct the file and preview again.");

        var selected = request.ExternalJournalIds?.Select(id => id.Trim()).ToHashSet(StringComparer.Ordinal);
        if (selected is not null)
        {
            var unknown = selected.Where(id => preview.Journals.All(journal => journal.ExternalJournalId != id)).ToArray();
            if (unknown.Length > 0)
                throw new ArgumentException($"Journal '{unknown[0]}' is not in the previewed file.");
        }

        var source = state.Request;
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
            var draft = BuildDraft(source, state.Staged[journal.ExternalJournalId], journal.ProposedJournalEntryId,
                preview.FileSha256, preview.ProfileFingerprint, contexts?.GetValueOrDefault(journal.ExternalJournalId));
            // Ordinary (untrusted) workbench save: the same validation, scope, audit and version
            // rules as an operator-entered draft. Drafts are created one journal at a time, each
            // with a deterministic identity, so an interruption leaves whole journals and a resumed
            // preview classifies the already-created ones as duplicates.
            var saved = await workbench.SaveDraftAsync(new SaveManualJournalEntryDraftRequest(
                draft, source.Actor,
                CorrelationId: preview.PreviewFingerprint,
                LedgerBookId: source.LedgerBookId,
                TenantId: source.TenantId,
                CompanyId: source.CompanyId,
                ReportGroupPrincipalIds: reportGroupPrincipalIds), ct).ConfigureAwait(false);
            created.Add(new(journal.ExternalJournalId, saved.JournalEntryId, saved.Version));
        }

        var acceptedAt = _clock.GetUtcNow();
        return new JournalFileImportReceiptDto(
            ReceiptId: Sha256Digest.ComputeUtf8(string.Join('|', preview.PreviewFingerprint, source.Actor,
                acceptedAt.ToString("O", CultureInfo.InvariantCulture)))[..32],
            PreviewFingerprint: preview.PreviewFingerprint,
            FileSha256: preview.FileSha256,
            ProfileFingerprint: preview.ProfileFingerprint,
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

    private async Task<PreviewState> BuildPreviewAsync(PreviewJournalFileImportRequestDto request,
        IReadOnlyDictionary<string, JournalFileDraftContext>? contexts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Profile);
        if (string.IsNullOrWhiteSpace(request.FundProfileId))
            throw new ArgumentException("Select the fund profile the journals belong to.");
        if (request.LedgerBookId == Guid.Empty)
            throw new ArgumentException("Select the exact ledger book; imported journals are never routed to a book by guess.");
        if (string.IsNullOrWhiteSpace(request.EntityId))
            throw new ArgumentException("Select the legal entity the journals belong to; it is never inferred from the file.");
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

        var profile = JournalFileStaging.Normalize(request.Profile);
        request = request with
        {
            Profile = profile,
            FundProfileId = request.FundProfileId.Trim(),
            EntityId = request.EntityId.Trim(),
            TenantId = NormalizeOptional(request.TenantId),
            CompanyId = NormalizeOptional(request.CompanyId)
        };
        var stagingResult = JournalFileStaging.Stage(profile, content, ct);
        var profileFingerprint = JournalFileStaging.ProfileFingerprint(profile);
        var mappings = profile.AccountMappings
            .GroupBy(mapping => mapping.ExternalAccount.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().AccountPath.Trim(), StringComparer.Ordinal);
        var retained = stagingResult.Journals.Count == 0
            ? []
            : await drafts.ListAsync(request.FundProfileId, request.LedgerBookId, ct, request.TenantId, request.CompanyId).ConfigureAwait(false);
        // Corrections (reversals and rebooks) carry their own posting identity; only originating
        // imported drafts answer for a source identity. The ledger compares keys ignoring case.
        var byIdentity = retained
            .Where(draft => JournalFileStaging.IsImportIdentity(draft.TreasuryContext?.IdempotencyKey)
                            && draft.ReversalOfJournalEntryId is null && draft.RebookedFromJournalEntryId is null)
            .GroupBy(draft => draft.TreasuryContext!.IdempotencyKey!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(draft => draft.CreatedAtUtc).ToArray(), StringComparer.OrdinalIgnoreCase);
        var byId = retained.ToDictionary(draft => draft.JournalEntryId);

        var journals = new List<JournalFileImportJournalDto>();
        foreach (var staged in stagingResult.Journals)
        {
            ct.ThrowIfCancellationRequested();
            var identity = JournalFileStaging.SourceIdentity(profile.SourceNamespace, staged.ExternalJournalId);
            var proposedId = JournalFileStaging.ProposedJournalEntryId(request.TenantId, request.CompanyId, request.FundProfileId, request.LedgerBookId, identity);
            var issues = staged.Issues.ToList();
            ManualJournalEntryDraftDto? match = null;
            string? retainedHash = null;
            JournalFileJournalDispositionDto disposition;
            if (byIdentity.TryGetValue(identity, out var matches))
            {
                match = matches[0];
                retainedHash = JournalFileStaging.RetainedContentSha256(match.EvidenceLinks, profile.SourceNamespace, staged.ExternalJournalId);
                var key = match.TreasuryContext!.IdempotencyKey!;
                if (!string.Equals(key, identity, StringComparison.Ordinal))
                    issues.Add(new("journal-id-case-collision", $"A retained draft uses source identity '{key}', which differs from this journal only by letter case; the ledger cannot tell them apart.", null, staged.ExternalJournalId));
                if (matches.Length > 1)
                    issues.Add(new("source-identity-ambiguous", $"{matches.Length} retained drafts already claim this source identity; resolve them in the workbench first.", null, staged.ExternalJournalId));
                if (retainedHash is null)
                    issues.Add(new("source-identity-unverifiable", "A retained draft claims this source identity without imported source evidence; it was not created by a file import and is left untouched.", null, staged.ExternalJournalId));
                if (match.Status == ManualJournalEntryStatusDto.Rejected)
                    issues.Add(new("retained-draft-rejected", $"Retained draft {match.JournalEntryId:D} for this journal was rejected in review. It is not recreated; decide in the workbench whether to correct and resubmit it.", null, staged.ExternalJournalId));
                if (issues.Count > 0)
                    disposition = JournalFileJournalDispositionDto.Invalid;
                else if (retainedHash != staged.ContentSha256)
                {
                    disposition = JournalFileJournalDispositionDto.Correction;
                    issues.Add(new("source-revised", $"The source now reports different content for a journal imported earlier (retained draft {match.JournalEntryId:D} is {match.Status}). The original is kept; apply the change through the workbench's governed correction (reverse and rebook) after review.", null, staged.ExternalJournalId));
                }
                else if (!SameEconomics(match, staged, mappings))
                {
                    // Evidence metadata alone is never trusted: the retained draft's own lines must
                    // still carry what the source says.
                    disposition = JournalFileJournalDispositionDto.Correction;
                    issues.Add(new("retained-draft-differs", $"Retained draft {match.JournalEntryId:D} no longer carries this source journal's date, currency, accounts or amounts under the current mapping (it was edited after import, or the mapping changed). Nothing is changed; review it in the workbench.", null, staged.ExternalJournalId));
                }
                else
                    disposition = JournalFileJournalDispositionDto.Duplicate;
            }
            else if (byId.TryGetValue(proposedId, out var collision))
            {
                match = collision;
                issues.Add(new("proposed-id-collision", "The deterministic draft identity is already used by a draft that does not carry this source identity.", null, staged.ExternalJournalId));
                disposition = JournalFileJournalDispositionDto.Invalid;
            }
            else if (!staged.IsValid)
                disposition = JournalFileJournalDispositionDto.Invalid;
            else
            {
                var draft = BuildDraft(request, staged, proposedId, stagingResult.FileSha256, profileFingerprint,
                    contexts?.GetValueOrDefault(staged.ExternalJournalId));
                var validated = await workbench.ValidateDraftAsync(new ValidateManualJournalEntryDraftRequest(
                    draft, request.Actor, LedgerBookId: request.LedgerBookId, TenantId: request.TenantId, CompanyId: request.CompanyId), ct).ConfigureAwait(false);
                foreach (var issue in validated.ValidationIssues.Where(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical))
                    issues.Add(new("workbench:" + issue.Code, issue.Message, null, staged.ExternalJournalId, issue.TargetId));
                disposition = issues.Count > 0 ? JournalFileJournalDispositionDto.Invalid : JournalFileJournalDispositionDto.New;
            }

            journals.Add(new JournalFileImportJournalDto(
                staged.ExternalJournalId, identity, disposition, staged.AccountingDate, staged.Currency,
                staged.TotalDebits, staged.TotalCredits, staged.ContentSha256, proposedId, staged.Lines,
                issues.DistinctBy(issue => (issue.Code, issue.Message, issue.RowNumber)).ToArray(),
                staged.Memo, match?.JournalEntryId, retainedHash, match?.Status.ToString()));
        }

        var stagedById = stagingResult.Journals.ToDictionary(journal => journal.ExternalJournalId, StringComparer.Ordinal);
        var rejectedCsv = JournalFileStaging.BuildRejectedRowsCsv(stagingResult.Headers,
            journals.Where(journal => journal.Disposition == JournalFileJournalDispositionDto.Invalid)
                .Select(journal => (stagedById[journal.ExternalJournalId].SourceRows, journal.Issues)),
            stagingResult.FileIssues, stagingResult.UnattributedRejectedRows, profile.Delimiter);
        var touched = journals.Select(journal => journal.RetainedJournalEntryId).OfType<Guid>().ToHashSet();
        var fingerprint = PreviewFingerprint(request, stagingResult.FileSha256, profileFingerprint, journals,
            retained.Where(draft => touched.Contains(draft.JournalEntryId)).ToArray());
        var preview = new JournalFileImportPreviewDto(
            fingerprint, stagingResult.FileSha256, profileFingerprint, profile.ProfileId, profile.Revision,
            profile.SourceNamespace, stagingResult.SchemaCompatible, stagingResult.DataRowCount, journals,
            stagingResult.FileIssues, CurrencyTotals(journals), stagingResult.UnmappedAccounts, stagingResult.NotCarriedColumns,
            rejectedCsv, _clock.GetUtcNow(), journals.Count(journal => journal.Currency is null));
        return new(preview, request, stagedById, stagingResult.UnattributedRejectedRows.Count);
    }

    private static bool SameEconomics(ManualJournalEntryDraftDto retained, StagedJournalFileJournal staged,
        IReadOnlyDictionary<string, string> mappings)
    {
        if (retained.AccountingDate != staged.AccountingDate
            || !string.Equals(retained.Currency, staged.Currency, StringComparison.OrdinalIgnoreCase))
            return false;
        static string Key(string path, AccountingTemplateLineSideDto side, decimal amount)
            => string.Join('\u001f', path, side.ToString(), JournalFileStaging.Format(amount));
        var expected = staged.Lines
            .Select(line => mappings.TryGetValue(line.ExternalAccount, out var path) ? Key(path, line.Side, line.Amount) : null)
            .ToArray();
        if (expected.Any(value => value is null))
            return false;
        var actual = retained.Lines.Select(line => Key(line.AccountPath, line.Side, line.Amount));
        return expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    private static ManualJournalEntryDraftDto BuildDraft(PreviewJournalFileImportRequestDto request,
        StagedJournalFileJournal staged, Guid journalEntryId, string fileSha256, string profileFingerprint,
        JournalFileDraftContext? context)
    {
        var profile = request.Profile;
        var identity = JournalFileStaging.SourceIdentity(profile.SourceNamespace, staged.ExternalJournalId);
        var currency = staged.Currency ?? throw new InvalidOperationException("A staged journal without one currency cannot become a draft.");
        var date = staged.AccountingDate ?? throw new InvalidOperationException("A staged journal without an accounting date cannot become a draft.");
        var memo = staged.Memo ?? $"Imported journal {staged.ExternalJournalId} ({profile.SourceNamespace})";
        bool OnSecurity(string account) => context?.SecurityId is not null && context.SecurityAccounts?.Contains(account) == true;
        var lines = staged.Lines.Select((line, index) => new ManualJournalEntryLineDto(
            LineId: $"{index + 1:D4}-row{line.RowNumber.ToString(CultureInfo.InvariantCulture)}",
            Side: line.Side,
            Amount: line.Amount,
            Currency: currency,
            AccountPath: line.AccountPath ?? throw new InvalidOperationException("An unmapped line cannot become a draft line."),
            EntityId: request.EntityId,
            SecurityId: OnSecurity(line.ExternalAccount) ? context!.SecurityId : null,
            SecurityDisplayName: OnSecurity(line.ExternalAccount) ? context!.SecurityDisplayName : null,
            Description: line.Memo)).ToArray();
        var epoch = DateTimeOffset.UnixEpoch;
        return new ManualJournalEntryDraftDto(
            JournalEntryId: journalEntryId,
            Status: ManualJournalEntryStatusDto.Draft,
            FundProfileId: request.FundProfileId,
            LedgerBookId: request.LedgerBookId,
            AccountingBasis: request.AccountingBasis,
            AccountingDate: date,
            PeriodId: null,
            EntityId: request.EntityId,
            FundNodeId: null,
            Currency: currency,
            Memo: memo,
            PreparedBy: request.Actor,
            CreatedAtUtc: epoch,
            UpdatedAtUtc: epoch,
            Version: 0,
            Lines: lines,
            EvidenceLinks: [JournalFileStaging.EvidenceLink(profile.SourceNamespace, staged.ExternalJournalId,
                staged.ContentSha256, fileSha256, profile, profileFingerprint), .. context?.EvidenceLinks ?? []],
            ValidationIssues: [],
            TreasuryContext: new TreasuryLedgerContextDto(EffectiveDate: date, IdempotencyKey: identity),
            TenantId: request.TenantId,
            CompanyId: request.CompanyId);
    }

    private static IReadOnlyList<JournalFileImportCurrencyTotalDto> CurrencyTotals(IEnumerable<JournalFileImportJournalDto> journals)
        => journals
            .Where(journal => journal.Currency is not null && journal.TotalDebits is not null)
            .GroupBy(journal => journal.Currency!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new JournalFileImportCurrencyTotalDto(
                group.Key,
                group.Count(),
                group.Sum(journal => journal.TotalDebits!.Value),
                group.Sum(journal => journal.TotalCredits!.Value),
                Debits(group, JournalFileJournalDispositionDto.New),
                Debits(group, JournalFileJournalDispositionDto.Duplicate),
                Debits(group, JournalFileJournalDispositionDto.Correction),
                Debits(group, JournalFileJournalDispositionDto.Invalid)))
            .ToArray();

    private static decimal Debits(IEnumerable<JournalFileImportJournalDto> journals, JournalFileJournalDispositionDto disposition)
        => journals.Where(journal => journal.Disposition == disposition).Sum(journal => journal.TotalDebits!.Value);

    private static IReadOnlyList<string> Ids(JournalFileImportPreviewDto preview, JournalFileJournalDispositionDto disposition)
        => preview.Journals.Where(journal => journal.Disposition == disposition).Select(journal => journal.ExternalJournalId).ToArray();

    /// <summary>
    /// Binds acceptance to everything the reviewer saw: the file bytes, the profile fingerprint, the
    /// target scope, entity and basis, every journal's disposition and issues, and the version and
    /// status of every retained draft those journals resolve to. Any change is refused at acceptance.
    /// </summary>
    private static string PreviewFingerprint(PreviewJournalFileImportRequestDto request,
        string fileSha256, string profileFingerprint, IReadOnlyList<JournalFileImportJournalDto> journals,
        IReadOnlyList<ManualJournalEntryDraftDto> retained)
    {
        var builder = new StringBuilder()
            .Append(JournalFileImportPreviewDto.ContractVersion).Append('|')
            .Append(fileSha256).Append('|').Append(profileFingerprint).Append('|')
            .Append(request.TenantId).Append('|').Append(request.CompanyId).Append('|')
            .Append(request.FundProfileId.ToLowerInvariant()).Append('|').Append(request.EntityId).Append('|')
            .Append(request.LedgerBookId.ToString("D")).Append('|').Append(request.AccountingBasis).Append('\n');
        foreach (var journal in journals.OrderBy(journal => journal.ExternalJournalId, StringComparer.Ordinal))
            builder.Append(journal.ExternalJournalId).Append('|').Append(journal.Disposition).Append('|')
                .Append(journal.ContentSha256).Append('|').Append(string.Join(',', journal.Issues.Select(issue => issue.Code))).Append('\n');
        foreach (var draft in retained.OrderBy(draft => draft.JournalEntryId))
            builder.Append(draft.JournalEntryId.ToString("D")).Append('@').Append(draft.Version.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(draft.Status).Append('\n');
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

}
