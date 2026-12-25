using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster.CorporateActions;

/// <summary>
/// Walks a source correction back to the nearest accepted proposal in the same provider event chain.
/// Acceptance uses the result as the canonical predecessor, so every reader that needs to know which
/// action a proposal replaces calls this walk instead of repeating it.
/// </summary>
public static class CorporateActionSourceAncestry
{
    /// <summary>
    /// Returns the canonical action accepted from the nearest ancestor, or null when no ancestor was
    /// accepted. Throws when the chain has a cycle, a missing link, or leaves the provider event.
    /// </summary>
    public static async Task<Guid?> ResolveAcceptedAncestorAsync(
        CorporateActionSourceProposalDto proposal,
        Guid sourceParentId,
        Func<Guid, CancellationToken, Task<CorporateActionSourceProposalDto?>> getSourceProposal,
        CancellationToken ct)
    {
        var visited = new HashSet<Guid>();
        var currentId = sourceParentId;
        while (true)
        {
            if (!visited.Add(currentId))
            {
                throw new CorporateActionSourceConflictException(
                    "The source-proposal amendment chain contains a cycle.");
            }

            var ancestor = await getSourceProposal(currentId, ct).ConfigureAwait(false)
                ?? throw new CorporateActionNotFoundException(
                    "Superseded corporate-action source proposal", currentId);
            if (ancestor.SecurityId != proposal.SecurityId
                || !string.Equals(
                    ancestor.ProviderIdentity.ProviderId,
                    proposal.ProviderIdentity.ProviderId,
                    StringComparison.Ordinal)
                || !string.Equals(
                    ancestor.ProviderIdentity.SourceEventId,
                    proposal.ProviderIdentity.SourceEventId,
                    StringComparison.Ordinal))
            {
                throw new CorporateActionSourceConflictException(
                    "A source correction must remain in the same provider event and security amendment chain.");
            }

            if (ancestor.AcceptedCorporateActionId is { } acceptedCorporateActionId)
            {
                return acceptedCorporateActionId;
            }

            if (ancestor.SupersedesProposalId is not { } nextId)
            {
                return null;
            }

            currentId = nextId;
        }
    }
}
