using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Resolves the durable accounting ledger books a published Security Master revision could have
/// touched, so the period-aware restatement resolver (Phase 3) can route each book by its accounting
/// period lock status. This is the publish-time feed for
/// <see cref="SecurityMasterRevisionPublishedEvent.AffectedLedgerBookIds"/>; without it the resolver
/// is a no-op end-to-end (an empty affected-book set short-circuits to no restatement).
///
/// <para>Restatement protects <b>durable accounting books</b> — the only ledger surface that carries
/// an accounting-period lock. Those books are keyed by fund profile, so a fund-scoped impact resolves
/// to that fund's books. When the impact reports no ledger exposure, or no durable ledger backend is
/// configured, there is no locked book to protect and the affected set is empty.</para>
/// </summary>
public interface IAffectedLedgerBookResolver
{
    /// <summary>
    /// Resolves the distinct durable ledger book ids implicated by <paramref name="impact"/>.
    /// Returns an empty list when the impact has no ledger exposure or no books can be resolved.
    /// </summary>
    Task<IReadOnlyList<Guid>> ResolveAsync(
        SecurityMasterDownstreamImpactDto impact, CancellationToken ct = default);

    /// <summary>
    /// Resolves the books for a revision of <paramref name="securityId"/>. A fund-scoped impact
    /// resolves as <see cref="ResolveAsync"/>; an UNSCOPED impact routes to every ledger book that has
    /// held a lot of the security (review P4, owner decision 2026-11-25) instead of to none.
    /// </summary>
    Task<IReadOnlyList<Guid>> ResolveForSecurityAsync(
        Guid securityId, SecurityMasterDownstreamImpactDto impact, CancellationToken ct = default)
        => ResolveAsync(impact, ct);

    async Task<SecurityAffectedLedgerBooksResult> ResolveWithEvidenceAsync(
        SecurityMasterDownstreamImpactDto impact, CancellationToken ct = default)
        => new(SecurityImpactCompleteness.Unavailable, await ResolveAsync(impact, ct).ConfigureAwait(false),
            "Legacy resolver; completeness is unverified.", [new("BookCoverageUnknown", "The resolver does not provide authoritative coverage evidence.")]);
}

/// <summary>
/// Default <see cref="IAffectedLedgerBookResolver"/> over <see cref="ILedgerJournalStore"/>. When the
/// impact reports ledger exposure for a known fund profile, every durable ledger book registered for
/// that fund is treated as potentially affected and routed through the period-aware lock check.
/// </summary>
/// <remarks>
/// <para>The <see cref="ILedgerJournalStore"/> is an optional dependency (registered only when a
/// durable ledger backend is configured — see <c>LedgerFeatureRegistration</c>, which binds the store
/// via <c>GetService</c>). With no store, no durable book carries a period lock, so the affected set
/// is empty.</para>
/// <para><b>Granularity:</b> the display-oriented <see cref="SecurityMasterDownstreamImpactDto"/> does
/// not carry per-book identifiers, so resolution is at fund-book granularity — conservative by design,
/// since over-including a fund's books yields an extra restatement <i>proposal</i> (operator-reviewed,
/// never auto-applied) whereas under-including would risk a silent mutation of a closed book. An
/// UNSCOPED impact resolves through <see cref="ResolveForSecurityAsync"/> to every book that has held
/// a lot of the security (review P4). Narrowing to the specific posting books that referenced the
/// security via journal-line dimensions remains a later slice.</para>
/// </remarks>
public sealed class LedgerBookAffectedResolver : IAffectedLedgerBookResolver
{
    private readonly ILogger<LedgerBookAffectedResolver> _logger;
    private readonly ILedgerJournalStore? _journalStore;

    public LedgerBookAffectedResolver(
        ILogger<LedgerBookAffectedResolver> logger,
        ILedgerJournalStore? journalStore = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _journalStore = journalStore;
    }

    public async Task<IReadOnlyList<Guid>> ResolveForSecurityAsync(
        Guid securityId, SecurityMasterDownstreamImpactDto impact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(impact);
        if (!string.IsNullOrWhiteSpace(impact.FundProfileId) || _journalStore is null)
        {
            return await ResolveAsync(impact, ct).ConfigureAwait(false);
        }

        try
        {
            // Unscoped: the display impact cannot name the funds, but the lots can. Every book that
            // has held the security routes through the period-lock check; over-inclusion yields an
            // operator-reviewed proposal, never a silent mutation of a closed book.
            return await _journalStore.ListLedgerBookIdsHoldingSecurityAsync(securityId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Resolving ledger books holding {SecurityId} for an unscoped revision failed; period-aware routing sees no books for this publish.",
                securityId);
            return [];
        }
    }

    public async Task<IReadOnlyList<Guid>> ResolveAsync(
        SecurityMasterDownstreamImpactDto impact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(impact);

        if (_journalStore is null)
        {
            // No durable ledger backend ⇒ no book carries an accounting-period lock ⇒ nothing to restate.
            return [];
        }

        // No reported ledger exposure ⇒ the edit did not reach a posting book; skip the lookup.
        if (impact.LedgerExposureCount <= 0)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(impact.FundProfileId))
        {
            // Ledger exposure exists but the impact is not scoped to a single fund profile, so the
            // specific books cannot be resolved from the display impact. Cross-fund expansion is a
            // later slice; surface the gap rather than silently resolving an arbitrary scope.
            _logger.LogWarning(
                "Ledger exposure ({LedgerExposureCount}) reported with no fund profile scope; affected ledger books could not be resolved for period-aware routing.",
                impact.LedgerExposureCount);
            return [];
        }

        try
        {
            var books = await _journalStore
                .ListLedgerBooksAsync(fundProfileId: impact.FundProfileId, ct: ct)
                .ConfigureAwait(false);

            if (books is null)
            {
                // The store should return an empty list rather than null, but treat a null result as
                // "no books resolved" cleanly instead of letting it surface as a caught failure below.
                return [];
            }

            return books
                .Select(static b => b.LedgerBookId)
                .Distinct()
                .ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to resolve affected ledger books for fund profile {FundProfileId}; period-aware routing will see no books for this publish.",
                impact.FundProfileId);
            return [];
        }
    }

    public async Task<SecurityAffectedLedgerBooksResult> ResolveWithEvidenceAsync(
        SecurityMasterDownstreamImpactDto impact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(impact);
        if (_journalStore is null || !impact.IsScoped || string.IsNullOrWhiteSpace(impact.FundProfileId))
            return new(SecurityImpactCompleteness.Unavailable, [], "Book coverage is unavailable.",
                [new("BookCoverageUnavailable", "A durable ledger and an authorized fund scope are required; zero impact has not been established.")]);
        try
        {
            // Enumerate the scoped fund even when workstation run summaries report no exposure.
            var books = await _journalStore.ListLedgerBooksAsync(fundProfileId: impact.FundProfileId, ct: ct).ConfigureAwait(false);
            if (books is null)
                throw new InvalidDataException("The ledger book lookup returned no coverage result.");
            return new(SecurityImpactCompleteness.Partial, books.Select(static book => book.LedgerBookId).Distinct().ToArray(),
                "Conservative: all books in the selected fund; exact security and cross-fund exposure are unverified.",
                [new("ConservativeFundBooks", "Book membership is authoritative; instrument exposure and other funds remain unverified.")]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Impact-preview ledger book lookup failed.");
            return new(SecurityImpactCompleteness.Unavailable, [], "Book lookup failed.",
                [new("BookLookupFailed", "Ledger book coverage could not be established; this is not zero impact.")]);
        }
    }
}
