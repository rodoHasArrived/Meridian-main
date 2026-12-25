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
    private bool RequiresGovernedCreation
        => _governanceRequirements?.Current.Profile == SecurityMasterGovernanceProfile.Institutional;

    private async Task<SecurityWriteResult> StageCreationAsync(
        CreateSecurityRequest request,
        Func<CreateSecurityRequest, CancellationToken, Task<Guid>>? stageDraft,
        bool dryRun,
        CancellationToken ct)
    {
        if (stageDraft is null)
            return SecurityWriteResult.CreationRefused;

        // The security id is derived from the filer and ticker, so a rerun finds its own drafts.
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

        if (!dryRun)
            await stageDraft(request, ct).ConfigureAwait(false);

        return SecurityWriteResult.DraftStaged;
    }

    private static string GovernedCreationRefusal(int count)
        => $"GovernedCreationRequired: {count} new securities were not created. The Institutional governance profile requires "
            + "independent approval of new securities, and this caller cannot stage creation drafts. Run the ingest from the workstation host.";
}
