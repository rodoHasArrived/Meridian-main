using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

// Under the Institutional governance profile a new security needs a second person, whatever proposes it.
// The ingest stages the same governed creation draft the import plan stages; enrichment of securities
// that already exist keeps the system-ingest path.
public sealed partial class EdgarIngestOrchestrator
{
    private readonly ISecurityMasterGovernanceRequirements? _governanceRequirements;
    private readonly ISecurityMasterRevisionStore? _revisions;

    // Read once per run, so one run cannot create some securities and stage others.
    private SecurityMasterCreationRun BeginCreationRun()
        => new SecurityMasterCreationGate(_governanceRequirements, revisions: _revisions).BeginRun();

    private async Task<SecurityWriteResult> StageCreationAsync(
        SecurityMasterCreationRun creation,
        CreateSecurityRequest request,
        Func<CreateSecurityRequest, CancellationToken, Task<Guid>>? stageDraft,
        bool dryRun,
        CancellationToken ct)
    {
        if (stageDraft is null)
            return SecurityWriteResult.CreationRefused;

        // The security id is derived from the filer and ticker, so a rerun finds its own drafts, unreadable ones included.
        if (_revisions is not null)
        {
            var drafts = (await _revisions.ListBySecurityAsync(request.SecurityId, ct).ConfigureAwait(false))
                .Where(SecurityMasterSecurityCreation.IsCreationRevision)
                .ToArray();
            if (drafts.Any(static draft => draft.State is SecurityMasterRevisionStateDto.Draft
                or SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved))
            {
                return SecurityWriteResult.DraftPending;
            }

            // A reviewer refused this proposal. It is asked again only when EDGAR says something else.
            if (drafts.Any(draft => draft.State is SecurityMasterRevisionStateDto.Rejected
                && (SecurityMasterSecurityCreation.TryRead(draft) is not { } rejected || SecurityMasterSecurityCreation.ProposesTheSame(rejected, request))))
            {
                return SecurityWriteResult.DraftRejected;
            }
        }

        // Another feed, a file or a person may have proposed the ticker under another security id. A series
        // id is left out: every share class of a fund carries it, so it does not name one security.
        var earlier = await creation.FindEarlierDraftAsync(
            request with { Identifiers = [.. request.Identifiers.Where(static identifier => identifier.Provider != SeriesProvider)] },
            proposeAgainAfterRejection: false, ct).ConfigureAwait(false);
        if (earlier is not null)
        {
            await RequireSameFilerAsync(earlier, request, ct).ConfigureAwait(false);
            return earlier.Outcome switch
            {
                SecurityMasterCreationOutcome.DraftPending => SecurityWriteResult.DraftPending,
                SecurityMasterCreationOutcome.DraftRejected => SecurityWriteResult.DraftRejected,
                _ => throw new InvalidOperationException(earlier.Message)
            };
        }

        if (!dryRun)
            creation.Remember(await stageDraft(request, ct).ConfigureAwait(false), request);

        return SecurityWriteResult.DraftStaged;
    }

    /// <summary>A reused ticker must not be read as the same security: an open draft of another filer is an error to review.</summary>
    private async Task RequireSameFilerAsync(SecurityMasterCreationResult earlier, CreateSecurityRequest request, CancellationToken ct)
    {
        if (earlier is not { Outcome: SecurityMasterCreationOutcome.DraftPending, RevisionId: { } revisionId } || _revisions is null
            || await _revisions.GetAsync(revisionId, ct).ConfigureAwait(false) is not { } revision
            || SecurityMasterSecurityCreation.TryRead(revision) is not { } draft)
            return;

        var filers = Filers(draft);
        if (filers.Length > 0 && !filers.Intersect(Filers(request), StringComparer.Ordinal).Any())
            throw new InvalidOperationException($"open creation draft {revisionId:D} proposes the ticker with a different CIK; review ticker reuse");

        static string[] Filers(CreateSecurityRequest security) =>
            [.. security.Identifiers.Where(static identifier => identifier.Kind == SecurityIdentifierKind.Cik).Select(static identifier => EdgarIdentity.NormalizeCik(identifier.Value))];
    }

    private static string GovernedCreationRefusal(int count)
        => $"GovernedCreationRequired: {count} new securities were not created. The Institutional governance profile requires "
            + "independent approval of new securities, and this caller cannot stage creation drafts. Run the ingest from the workstation host.";
}
