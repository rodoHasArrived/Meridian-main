using Meridian.Contracts.AccountingSystem;

namespace Meridian.FinancialOperations.AccountingSystem;

/// <summary>Why one journal contributes to an account-level external GL variance.</summary>
public enum GlVarianceCause
{
    /// <summary>A Meridian journal has no counterpart in the external GL (not yet posted, pending or rejected).</summary>
    MissingInExternalGl,

    /// <summary>The external GL holds an entry with no Meridian counterpart, such as a manual journal.</summary>
    ExternalOnly,

    /// <summary>Both sides hold the journal for this account, with different amounts.</summary>
    AmountDifference,

    /// <summary>Both sides hold the journal, but only one of them books it to this account.</summary>
    AccountMappingDifference,

    /// <summary>The same journal falls inside the period on one side and outside it on the other.</summary>
    CutoffTiming
}

/// <summary>Whether a variance is fully decomposed into journal-level causes.</summary>
public enum GlVarianceExplanationStatus
{
    /// <summary>The account has no variance.</summary>
    NoVariance,

    /// <summary>Journal-level items explain the whole variance; the residual is zero.</summary>
    Explained,

    /// <summary>A residual remains after every journal-level item is accounted for.</summary>
    PartiallyExplained,

    /// <summary>A currency mismatch or similar condition prevents journal-level comparison.</summary>
    NotComparable
}

/// <summary>One account line of a Meridian journal, keyed by the reconciliation account key.</summary>
public sealed record GlVarianceJournalLine(string AccountKey, decimal Debit, decimal Credit);

/// <summary>
/// A posted Meridian journal as the explainer needs it. <paramref name="ExternalJournalEntryId"/>
/// is the provider's identifier from a retained posting receipt; null means the journal has no
/// external receipt. <paramref name="PostingState"/> is free text from the posting outbox
/// (for example Pending or Rejected) and is reported, never interpreted.
/// </summary>
public sealed record GlVarianceMeridianJournal(
    string JournalId,
    DateOnly AccountingDate,
    string Description,
    IReadOnlyList<GlVarianceJournalLine> Lines,
    string? ExternalJournalEntryId = null,
    string? PostingState = null);

/// <summary>Request for <see cref="GlJournalVarianceExplainer.Explain"/>.</summary>
/// <param name="Reconciliation">The account-level reconciliation whose variances are explained.</param>
/// <param name="ExternalJournals">External journals for the period plus any cutoff window the caller loaded.</param>
/// <param name="MeridianJournals">Meridian journals for the period plus the same cutoff window.</param>
/// <param name="ExternalAccountKeys">Maps an external account id or code to the reconciliation account key.</param>
/// <param name="CutoffWindowDays">How far outside the period a counterpart may sit and still count as cutoff timing.</param>
public sealed record GlVarianceExplanationRequest(
    AccountingSystemReconciliationSummaryDto Reconciliation,
    IReadOnlyList<AccountingSystemJournalEntryDto> ExternalJournals,
    IReadOnlyList<GlVarianceMeridianJournal> MeridianJournals,
    IReadOnlyDictionary<string, string>? ExternalAccountKeys = null,
    int CutoffWindowDays = 5);

/// <summary>
/// One journal-level item. <see cref="Effect"/> is signed the same way as the account variance
/// (external net minus Meridian net), so the items of an account sum to the explained amount.
/// </summary>
public sealed record GlVarianceItem(
    string AccountKey,
    GlVarianceCause Cause,
    decimal Effect,
    decimal ExternalNet,
    decimal MeridianNet,
    string? MeridianJournalId,
    string? ExternalJournalEntryId,
    DateOnly? MeridianAccountingDate,
    DateOnly? ExternalAccountingDate,
    string Detail);

/// <summary>Journal-level decomposition of one account's variance.</summary>
public sealed record GlAccountVarianceExplanation(
    string AccountKey,
    string Currency,
    decimal Variance,
    decimal Explained,
    decimal Residual,
    GlVarianceExplanationStatus Status,
    IReadOnlyList<GlVarianceItem> Items,
    string Detail);

/// <summary>Result of <see cref="GlJournalVarianceExplainer.Explain"/>.</summary>
public sealed record GlVarianceExplanationResult(
    string ReconciliationId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    IReadOnlyList<GlAccountVarianceExplanation> Accounts)
{
    /// <summary>True when every account with a variance is fully explained.</summary>
    public bool FullyExplained => Accounts.All(account =>
        account.Status is GlVarianceExplanationStatus.NoVariance or GlVarianceExplanationStatus.Explained);
}

/// <summary>
/// Breaks each account-level external GL variance into the journals that cause it. Pairs come
/// first from retained posting receipts (Meridian journal to provider id), then from an exact
/// match on date and net amount, then, for cutoff only, from the same net amount on the other side of
/// a period boundary within the cutoff window. Items
/// are never forced: whatever the pairs do not explain stays visible as a residual, which also
/// carries any opening-balance difference from before the journal window.
/// </summary>
public static class GlJournalVarianceExplainer
{
    public static GlVarianceExplanationResult Explain(GlVarianceExplanationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.CutoffWindowDays);
        var recon = request.Reconciliation;
        var keys = request.ExternalAccountKeys ?? new Dictionary<string, string>();

        string ExternalKey(AccountingSystemJournalLineDto line) =>
            keys.TryGetValue(line.ExternalAccountId, out var byId) ? byId
            : keys.TryGetValue(line.AccountCode, out var byCode) ? byCode
            : line.AccountCode;

        var externalLookup = request.ExternalJournals
            .GroupBy(journal => journal.ExternalJournalEntryId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var accounts = new List<GlAccountVarianceExplanation>(recon.Rows.Count);
        foreach (var row in recon.Rows)
        {
            if (row.ExternalCurrency is { } externalCurrency && row.MeridianCurrency is { } meridianCurrency &&
                !string.Equals(externalCurrency, meridianCurrency, StringComparison.OrdinalIgnoreCase))
            {
                accounts.Add(new GlAccountVarianceExplanation(row.AccountCode, row.Currency, row.Variance, 0m, row.Variance,
                    GlVarianceExplanationStatus.NotComparable, [],
                    $"External currency '{externalCurrency}' differs from Meridian currency '{meridianCurrency}'; journals are not compared without governed conversion."));
                continue;
            }

            if (row.Variance == 0m)
            {
                accounts.Add(new GlAccountVarianceExplanation(row.AccountCode, row.Currency, 0m, 0m, 0m,
                    GlVarianceExplanationStatus.NoVariance, [], "No variance."));
                continue;
            }

            var items = ExplainAccount(row.AccountCode, request, recon.PeriodStart, recon.PeriodEnd, ExternalKey, externalLookup);
            var explained = items.Sum(item => item.Effect);
            var residual = row.Variance - explained;
            var status = residual == 0m ? GlVarianceExplanationStatus.Explained : GlVarianceExplanationStatus.PartiallyExplained;
            var detail = residual == 0m
                ? $"{items.Count} journal item(s) explain the full variance."
                : $"{items.Count} journal item(s) explain {explained}; a residual of {residual} remains unexplained. It may include opening-balance differences from before the journal window.";
            accounts.Add(new GlAccountVarianceExplanation(row.AccountCode, row.Currency, row.Variance, explained, residual, status, items, detail));
        }

        return new GlVarianceExplanationResult(recon.ReconciliationId, recon.PeriodStart, recon.PeriodEnd, accounts);
    }

    private sealed record Contribution(string Id, DateOnly Date, decimal Net, string? LinkId, string? PostingState);

    private static List<GlVarianceItem> ExplainAccount(
        string accountKey,
        GlVarianceExplanationRequest request,
        DateOnly periodStart,
        DateOnly periodEnd,
        Func<AccountingSystemJournalLineDto, string> externalKey,
        IReadOnlyDictionary<string, AccountingSystemJournalEntryDto> externalLookup)
    {
        var windowStart = periodStart.AddDays(-request.CutoffWindowDays);
        var windowEnd = periodEnd.AddDays(request.CutoffWindowDays);
        bool InPeriod(DateOnly date) => date >= periodStart && date <= periodEnd;
        bool InWindow(DateOnly date) => date >= windowStart && date <= windowEnd;

        decimal ExternalNet(AccountingSystemJournalEntryDto journal) => journal.Lines
            .Where(line => string.Equals(externalKey(line), accountKey, StringComparison.OrdinalIgnoreCase))
            .Sum(line => line.Debit - line.Credit);
        decimal MeridianNet(GlVarianceMeridianJournal journal) => journal.Lines
            .Where(line => string.Equals(line.AccountKey, accountKey, StringComparison.OrdinalIgnoreCase))
            .Sum(line => line.Debit - line.Credit);

        var items = new List<GlVarianceItem>();
        var usedExternal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: receipt-linked pairs. A link is evidence of identity even when this account differs.
        var unpairedMeridian = new List<Contribution>();
        foreach (var journal in request.MeridianJournals.Where(journal => InWindow(journal.AccountingDate))
                     .OrderBy(journal => journal.AccountingDate).ThenBy(journal => journal.JournalId, StringComparer.Ordinal))
        {
            var meridianNet = MeridianNet(journal);
            if (journal.ExternalJournalEntryId is { } linkId && externalLookup.TryGetValue(linkId, out var linked))
            {
                usedExternal.Add(linked.ExternalJournalEntryId);
                var externalNet = ExternalNet(linked);
                var meridianIn = InPeriod(journal.AccountingDate);
                var externalIn = InPeriod(linked.AccountingDate);
                var effect = (externalIn ? externalNet : 0m) - (meridianIn ? meridianNet : 0m);
                if (effect == 0m)
                    continue;
                var cause = meridianIn != externalIn ? GlVarianceCause.CutoffTiming
                    : meridianNet == 0m || externalNet == 0m ? GlVarianceCause.AccountMappingDifference
                    : GlVarianceCause.AmountDifference;
                items.Add(new GlVarianceItem(accountKey, cause, effect, externalNet, meridianNet, journal.JournalId,
                    linked.ExternalJournalEntryId, journal.AccountingDate, linked.AccountingDate, Describe(cause, journal.JournalId, linked.ExternalJournalEntryId)));
                continue;
            }

            if (meridianNet != 0m)
                unpairedMeridian.Add(new Contribution(journal.JournalId, journal.AccountingDate, meridianNet, journal.ExternalJournalEntryId, journal.PostingState));
        }

        var unpairedExternal = request.ExternalJournals
            .Where(journal => !usedExternal.Contains(journal.ExternalJournalEntryId) && InWindow(journal.AccountingDate))
            .Select(journal => new Contribution(journal.ExternalJournalEntryId, journal.AccountingDate, ExternalNet(journal), null, null))
            .Where(contribution => contribution.Net != 0m)
            .OrderBy(contribution => contribution.Date).ThenBy(contribution => contribution.Id, StringComparer.Ordinal)
            .ToList();

        // Pass 2: exact date and amount; pairs that agree add no item. Pass 3 explains cutoff only:
        // the same amount on opposite sides of a period boundary, no more than the window apart.
        // Equal amounts inside one period on different dates are never paired, so a missing
        // journal cannot hide behind an unrelated one.
        PairOff(unpairedMeridian, unpairedExternal, (m, e) => m.Date == e.Date && m.Net == e.Net, items, accountKey, InPeriod);
        PairOff(unpairedMeridian, unpairedExternal, (m, e) => m.Net == e.Net && InPeriod(m.Date) != InPeriod(e.Date) &&
            Math.Abs(m.Date.DayNumber - e.Date.DayNumber) <= request.CutoffWindowDays, items, accountKey, InPeriod);

        foreach (var meridian in unpairedMeridian.Where(m => InPeriod(m.Date)))
        {
            var state = meridian.PostingState is null ? "no posting receipt" : $"posting state {meridian.PostingState}";
            var detail = meridian.LinkId is null
                ? $"Meridian journal {meridian.Id} has no counterpart in the external GL ({state})."
                : $"Meridian journal {meridian.Id} names external entry {meridian.LinkId}, which the import does not contain ({state}).";
            items.Add(new GlVarianceItem(accountKey, GlVarianceCause.MissingInExternalGl, -meridian.Net, 0m, meridian.Net,
                meridian.Id, meridian.LinkId, meridian.Date, null, detail));
        }

        foreach (var external in unpairedExternal.Where(e => InPeriod(e.Date)))
        {
            items.Add(new GlVarianceItem(accountKey, GlVarianceCause.ExternalOnly, external.Net, external.Net, 0m,
                null, external.Id, null, external.Date, $"External entry {external.Id} has no Meridian counterpart."));
        }

        return items;
    }

    private static void PairOff(
        List<Contribution> meridian,
        List<Contribution> external,
        Func<Contribution, Contribution, bool> predicate,
        List<GlVarianceItem> items,
        string accountKey,
        Func<DateOnly, bool> inPeriod)
    {
        for (var i = 0; i < meridian.Count; i++)
        {
            var m = meridian[i];
            var candidates = external.Where(e => predicate(m, e)).ToList();
            // Ambiguity is never resolved by order: two equal candidates leave both unpaired.
            if (candidates.Count != 1 || meridian.Count(other => predicate(other, candidates[0])) != 1)
                continue;
            var e = candidates[0];
            meridian.RemoveAt(i--);
            external.Remove(e);
            var meridianIn = inPeriod(m.Date);
            var externalIn = inPeriod(e.Date);
            if (meridianIn == externalIn)
                continue;
            var effect = (externalIn ? e.Net : 0m) - (meridianIn ? m.Net : 0m);
            items.Add(new GlVarianceItem(accountKey, GlVarianceCause.CutoffTiming, effect, e.Net, m.Net, m.Id, e.Id, m.Date, e.Date,
                Describe(GlVarianceCause.CutoffTiming, m.Id, e.Id)));
        }
    }

    private static string Describe(GlVarianceCause cause, string meridianId, string externalId) => cause switch
    {
        GlVarianceCause.CutoffTiming => $"Meridian journal {meridianId} and external entry {externalId} fall in different periods.",
        GlVarianceCause.AccountMappingDifference => $"Meridian journal {meridianId} and external entry {externalId} book this account differently; check the account mapping.",
        _ => $"Meridian journal {meridianId} and external entry {externalId} carry different amounts on this account."
    };
}
