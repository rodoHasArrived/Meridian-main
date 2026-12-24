using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.Commands;

// How the provider feeds create securities, and what they do under the Institutional governance profile:
// each new security becomes a creation draft in a validated person's name, or is refused when this host
// cannot stage one. ISecurityMasterCreationGate decides which; the Standard profile is unchanged.
internal sealed partial class SecurityMasterCommands
{
    private sealed class FeedTally
    {
        public int Imported { get; set; }
        public int Staged { get; set; }
        /// <summary>Drafts an earlier run left open. Part of <see cref="Skipped"/>.</summary>
        public int Pending { get; set; }
        /// <summary>Securities a reviewer already refused and the feed still states unchanged. Part of <see cref="Skipped"/>.</summary>
        public int Rejected { get; set; }
        /// <summary>New securities that need approval on a host that cannot stage it. Part of <see cref="Failed"/>.</summary>
        public int Refused { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
        public List<string> Errors { get; } = [];
    }

    /// <summary>
    /// A draft records who proposed it, so that a different person approves it. The Standard profile asks
    /// for nobody new and leaves the provider attribution on the request.
    /// </summary>
    private bool TryResolveProposer(
        string source, SecurityMasterCreationRun creation, ISecurityMasterCliImportAuthority? authority, out string proposer)
    {
        proposer = string.Empty;
        if (!creation.RequiresApproval)
            return true;

        if (authority is not null && authority.TryResolveActor(out var actor) && !string.IsNullOrWhiteSpace(actor))
        {
            proposer = actor.Trim();
            return true;
        }

        Console.Error.WriteLine(
            $"{source} ingest requires a validated operator or workload authority under the Institutional governance profile, " +
            "because each new security is proposed in that person's name and approved by another. " +
            "No securities were created or staged. Use the authenticated workstation/API path until CLI authority is configured.");
        _log.Warning("{Source} ingest refused because no validated CLI authority was available under the Institutional profile", source);
        return false;
    }

    /// <summary>
    /// Creates or stages each request in turn. A security one active owner already holds counts as skipped
    /// and is named with its owner; any other failure is recorded and the ingest continues. Cancellation
    /// ends the ingest.
    /// </summary>
    private static async Task<FeedTally> CreateEachAsync(
        ISecurityMasterService securityMasterService,
        ISecurityMasterStore? store,
        IReadOnlyList<CreateSecurityRequest> requests,
        SecurityMasterCreationRun creation,
        Func<CreateSecurityRequest, SecurityMasterCreationProposal> describe,
        CancellationToken ct)
    {
        var tally = new FeedTally();
        for (var i = 0; i < requests.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var request = requests[i];
            var ticker = request.Identifiers.FirstOrDefault()?.Value ?? "?";
            try
            {
                var known = store is null
                    ? SecurityMasterFeedOwner.None
                    : await SecurityMasterFeedOwnerLookup.FindAsync(store, request, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                if (known.Conflict is not null)
                {
                    tally.Failed++;
                    tally.Errors.Add($"{ticker}: {known.Conflict}");
                }
                else if (known.OwnerId is { } ownerId)
                {
                    tally.Skipped++;
                    if (tally.Skipped <= KnownRowsShown)
                        Console.WriteLine($"  {ticker} is already mastered as {ownerId:D}");
                }
                else
                {
                    Record(tally, ticker,
                        await creation.SubmitAsync(securityMasterService, request, describe(request), ct).ConfigureAwait(false));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation ends the ingest; it is not a per-ticker outcome.
                throw;
            }
            catch (Exception ex) when (SecurityMasterIngestFailureClassifier.IsAlreadyMastered(ex))
            {
                tally.Skipped++;
            }
            catch (Exception ex)
            {
                tally.Failed++;
                tally.Errors.Add($"{ticker}: {ex.Message}");
            }

            if ((i + 1) % ProgressReportInterval == 0 || i == requests.Count - 1)
                Console.WriteLine($"  Progress: {i + 1}/{requests.Count} ({tally.Imported} imported, {tally.Failed} failed, {tally.Skipped} skipped)");
        }

        if (tally.Refused > 0)
            tally.Errors.Insert(0, SecurityMasterCreationGate.RefusalSummary(tally.Refused));
        return tally;
    }

    private static void Record(FeedTally tally, string ticker, SecurityMasterCreationResult result)
    {
        switch (result.Outcome)
        {
            case SecurityMasterCreationOutcome.Created:
                tally.Imported++;
                break;
            case SecurityMasterCreationOutcome.DraftStaged:
                tally.Staged++;
                break;
            case SecurityMasterCreationOutcome.DraftPending:
                tally.Pending++;
                tally.Skipped++;
                if (tally.Pending <= KnownRowsShown)
                    Console.WriteLine($"  {ticker}: {result.Message}");
                break;
            case SecurityMasterCreationOutcome.DraftRejected:
                tally.Rejected++;
                tally.Skipped++;
                if (tally.Rejected <= KnownRowsShown)
                    Console.WriteLine($"  {ticker}: {result.Message}");
                break;
            case SecurityMasterCreationOutcome.ApprovalRequired:
                // One summary line covers these: the reason and the way forward are the same for each.
                tally.Refused++;
                tally.Failed++;
                break;
            default:
                tally.Failed++;
                tally.Errors.Add($"{ticker}: {result.Message}");
                break;
        }
    }

    private static void PrintFeedSummary(FeedTally tally, SecurityMasterCreationRun creation)
        => PrintSummary(tally.Imported, tally.Skipped, tally.Failed, null, tally.Errors,
            creation.RequiresApproval || tally.Refused > 0 ? (tally.Staged, tally.Pending, tally.Rejected, tally.Refused) : null);

    private static void PrintSummary(
        int imported, int skipped, int failed, int? conflictsDetected, IReadOnlyList<string> errors,
        (int Staged, int Pending, int Rejected, int Refused)? approval = null)
    {
        Console.WriteLine();
        Console.WriteLine("Import complete:");
        Console.WriteLine($"  Imported  : {imported}");
        if (approval is { } drafts)
        {
            Console.WriteLine($"  Creation drafts staged : {drafts.Staged}");
            Console.WriteLine($"  Drafts awaiting review : {drafts.Pending}");
            Console.WriteLine($"  Drafts rejected before : {drafts.Rejected}");
            Console.WriteLine($"  Creations refused      : {drafts.Refused}");
        }

        Console.WriteLine($"  Skipped   : {skipped}");
        Console.WriteLine($"  Failed    : {failed}");
        Console.WriteLine($"  Conflicts : {conflictsDetected?.ToString() ?? "unknown"}");

        if (errors.Count > 0)
        {
            Console.WriteLine($"  Errors ({errors.Count}):");
            foreach (var error in errors.Take(20))
                Console.WriteLine($"    - {error}");
            if (errors.Count > 20)
                Console.WriteLine($"    ... and {errors.Count - 20} more");
        }
    }
}
