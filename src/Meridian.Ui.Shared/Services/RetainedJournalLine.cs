using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Evidence;

namespace Meridian.Ui.Shared.Services;

/// <summary>A posting selected from one frozen journal, with the references its proof must inspect.</summary>
internal sealed class RetainedJournalLine
{
    private readonly List<int> _positions = [];
    private IReadOnlyList<int> _unassigned = [];

    private RetainedJournalLine(LedgerJournalEntryRecord record, LedgerEntry line, LedgerAmountScopeDto scope,
        IReadOnlyList<AccountingPreparerAttestationDisclosureDto>? attestations)
    {
        Record = record;
        Line = line;
        Scope = scope;
        Attestations = attestations;
        SubjectId = $"{record.Entry.JournalEntryId:D}:{line.EntryId:D}:{(line.Debit > 0m ? "debit" : "credit")}";
        RetainedSubjectId = PostedLedgerAmountProvenanceService.BuildRetainedSubjectId(SubjectId, scope);
    }

    public LedgerJournalEntryRecord Record { get; }
    public LedgerEntry Line { get; }
    public LedgerAmountScopeDto Scope { get; }
    public string SubjectId { get; }
    public string RetainedSubjectId { get; }
    public IReadOnlyList<AccountingPreparerAttestationDisclosureDto>? Attestations { get; }

    public static IReadOnlyList<RetainedJournalLine> Select(LedgerJournalEntryRecord record,
        LedgerAmountScopeDto scope, IReadOnlySet<Guid> entryIds, CancellationToken ct, bool useJournalPeriod = false)
    {
        ct.ThrowIfCancellationRequested();
        List<RetainedJournalLine>? selected = null;
        IReadOnlyList<AccountingPreparerAttestationDisclosureDto>? attestations = null;
        foreach (var line in record.Entry.Lines)
        {
            if (!entryIds.Contains(line.EntryId))
                continue;
            if (selected is null)
            {
                // A report balance can include prior periods. Only its contributing journals
                // need a historical scope and a classification, even if source proof is withheld.
                if (useJournalPeriod && record.PeriodId != scope.PeriodId)
                    scope = scope with { PeriodId = record.PeriodId };
                attestations = AccountingPreparerAttestationDisclosure.Read(record, scope);
                selected = [];
            }
            selected.Add(new(record, line, scope, attestations));
        }
        if (selected is null)
            return [];
        var references = record.Entry.Metadata.EvidenceReferences;
        if (references.Count == 0)
            return selected;

        // Only an exact retained sibling can be omitted. Unknown subjects, foreign
        // scopes and other kinds remain visible to every line's validation.
        var subjects = new Dictionary<string, RetainedJournalLine?>(record.Entry.Lines.Count, StringComparer.Ordinal);
        foreach (var posting in selected)
            subjects.Add(posting.RetainedSubjectId, posting);
        foreach (var line in record.Entry.Lines)
            if (!entryIds.Contains(line.EntryId))
                subjects.Add(PostedLedgerEvidenceScope.CreateLineSubjectId(scope.FundProfileId, scope.LedgerBookId, scope.PeriodId, line), null);

        List<int>? unassigned = null;
        for (var i = 0; i < references.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var reference = references[i];
            if (reference.SubjectType == EvidenceSubjectResolver.LedgerAmountKind && reference.SubjectId is { } subject
                && subjects.TryGetValue(subject, out var posting))
                posting?._positions.Add(i);
            else
                (unassigned ??= []).Add(i);
        }
        if (unassigned is not null)
            foreach (var posting in selected)
                posting._unassigned = unassigned;
        return selected;
    }

    // Preserve journal order for duplicate checks and warnings without copying
    // unassigned references into every posting.
    public IEnumerable<JournalEvidenceReference> References()
    {
        var references = Record.Entry.Metadata.EvidenceReferences;
        var shared = 0;
        foreach (var position in _positions)
        {
            while (shared < _unassigned.Count && _unassigned[shared] < position)
                yield return references[_unassigned[shared++]];
            yield return references[position];
        }
        while (shared < _unassigned.Count)
            yield return references[_unassigned[shared++]];
    }
}
