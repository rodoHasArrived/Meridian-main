using System.Globalization;
using Meridian.Contracts.Workstation;
using static Meridian.Ui.Shared.Services.AmountPassportFacts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class TrialBalanceAmountProvenanceService
{
    /// <summary>
    /// Serves the Number Passport for a trial-balance row. The identity is server-derived from the
    /// content-addressed population: revision is the population's last global sequence and as-of is that
    /// journal's timestamp. A declared identity that differs is a scope mismatch, never a best match.
    /// </summary>
    public async Task<AmountPassportDto?> GetPassportAsync(AmountPassportIdentityDto identity, LedgerAmountScopeDto scope,
        CancellationToken ct = default)
    {
        var bound = await ResolveRowAsync(identity.SubjectId, scope, ct).ConfigureAwait(false);
        if (bound is null || !bound.HasSingleBasis)
            return null;

        var packet = await BuildPacketAsync(bound, ct).ConfigureAwait(false);
        // Authority can change while reading source documents. Recheck access without
        // substituting a second, unverified population for the one that proved the row.
        if (packet.LedgerAmount is not { } proof || await AuthorizeScopeAsync(scope, ct).ConfigureAwait(false) is null)
            return null;
        var last = bound.Last;
        var expected = new AmountPassportIdentityDto(LedgerKind, identity.SubjectId,
            new(scope.TenantId, scope.CompanyId, last.AccountingBasis.ToString(), scope.FundProfileId, scope.LedgerBookId, scope.PeriodId),
            Timestamp(last.Entry.Timestamp), last.GlobalSequence.ToString(CultureInfo.InvariantCulture));
        if (identity != expected)
            throw new AmountPassportScopeMismatchException();

        var verified = proof.Status == EvidenceStatusDto.Ready;
        var stale = proof.RetainedSupportStale;
        var freshness = new AmountPassportFreshnessDto(stale ? "stale" : verified ? "current" : "blocked",
            packet.GeneratedAt, LedgerEvidencePolicy, stale
                ? "Stale supporting evidence was found on a contributing posting."
                : verified ? "Every contributing posting in the bound population was verified."
                : "One or more contributing postings lack verified retained evidence.");
        const string calculation = "Net trial-balance balance projected from the content-addressed population of immutable posted journals through the bound global sequence.";
        const string exchangeRate = "Functional amounts are read from retained postings. Any conversion belongs to its original posting.";
        var journals = verified ? bound.Contributors.Select(record =>
            Journal("journal", record.Entry.JournalEntryId, record.PeriodId, "Contributing journal")).ToArray() : [];
        var reference = new AmountPassportReferenceDto(expected, proof.Currency, CurrencyUnit, "calculated",
            proof.Amount == 0m, ExactValue: Exact(proof.Amount));
        return WithControl(Build(reference, packet.Subject.Label, proof.Amount, Date(DateOnly.FromDateTime(last.Entry.Timestamp.UtcDateTime)),
            calculation, exchangeRate, freshness,
            new("allowed", "read-only", "Trial-balance amounts are projections of immutable postings. Corrections use a new journal."),
            [
                Component("scope", true, "Exact tenant, company, fund, book, period, basis and population revision."),
                Component("calculation", true, calculation),
                Component("freshness", verified && !stale, freshness.Detail),
                Component("source", verified && journals.Length > 0, verified ? "Contributing journal identities are retained." : "Contributing journal records are incomplete."),
                Component("evidence", verified, verified ? "Guarded supporting links are available." : "Complete supporting evidence is unavailable."),
                Component("history", true, "The bound population is content-addressed and immutable."),
                Component("permissions", true, "Inspection is allowed. The projection is read-only.")
            ],
            journals, EvidenceLinks(proof), [], proof.Warnings, !verified), proof);
    }
}
