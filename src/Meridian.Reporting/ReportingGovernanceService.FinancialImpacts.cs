using System.Collections.Immutable;
using System.Text.Json;
using Meridian.Contracts.Integrity;

namespace Meridian.Reporting;

public sealed partial class ReportingGovernanceService
{
    /// <summary>Each visible affected series is opened in one transaction. Exact retries reuse the original registration.</summary>
    public ValueTask<FinancialImpactRegisterDto> OpenImpactsAsync(
        FinancialImpactOpenDto command, FinancialCorrectionSimulationDto simulation, IReadOnlyList<FinancialImpactTarget> targets,
        ReportingAuthorityScope authority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(simulation);
        ArgumentNullException.ThrowIfNull(targets);
        ValidateImpactText(command.CorrectionReference, 256);
        ValidateImpactText(command.Owner, 256);
        ValidateImpactText(command.RequiredAction, 1000);
        if (command.SimulationId != simulation.SimulationId || !Sha256Digest.IsCanonical(command.SimulationId)
            || targets.Count == 0 || targets.Select(item => item.RunId).Distinct(StringComparer.Ordinal).Count() != targets.Count)
            throw new ReportingGovernanceException("Select a verified preview with one or more affected published reports.");

        return _repository.ExecuteTransactionAsync(async (tx, ct) =>
        {
            var store = ImpactStore(tx);
            var source = await GetRequiredRunAsync(tx, authority.TenantId, simulation.Proposal.RunId, ct);
            EnsureAuthority(authority, source.Scope, ReportingGovernancePermission.RequestRestatement, humanRequired: true);
            EnsureAccess(source.Access, authority);
            if (source.Snapshot.SnapshotHash != simulation.SnapshotHash)
                throw new ReportingGovernanceConcurrencyException("The source snapshot changed. Preview the correction again.");
            var rows = ImmutableArray.CreateBuilder<FinancialImpactRevisionDto>();
            var series = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in targets.OrderBy(item => item.RunId, StringComparer.Ordinal))
            {
                var run = await GetRequiredRunAsync(tx, authority.TenantId, target.RunId, ct);
                EnsureAuthority(authority, run.Scope, ReportingGovernancePermission.RequestRestatement, humanRequired: true);
                EnsureAccess(run.Access, authority);
                if (run.Scope != (source.Scope with { PeriodId = run.Scope.PeriodId }) || run.Release is not { } release
                    || target.SnapshotHash != run.Snapshot.SnapshotHash || target.ManifestHash != release.ManifestHash)
                    throw new ReportingGovernanceException("The affected publication no longer matches the proposed correction scope.");
                if (!series.Add(run.SeriesId))
                    throw new ReportingGovernanceException("Select the latest affected release of each series.");
                await EnsureCurrentPublicationAsync(tx, run, ct);

                var history = await store.ReadImpactsAsync(authority.TenantId, run.SeriesId, ct);
                var identity = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new[]
                {
                    authority.TenantId, run.RunId, simulation.Proposal.JournalEntryId.ToString("D"), command.CorrectionReference
                }));
                var existing = history.FirstOrDefault(row => row.ImpactId == identity);
                if (existing is not null)
                {
                    if (existing.SimulationId != simulation.SimulationId || existing.Owner != command.Owner
                        || existing.RequiredAction != command.RequiredAction || existing.Actor != authority.ActorId)
                        throw new ReportingGovernanceConcurrencyException("A different review already uses this correction reference.");
                    rows.Add(existing);
                    continue;
                }
                var revision = new FinancialImpactRevisionDto(identity, 1, null, "", run.Scope, run.SeriesId,
                    new(run.RunId, run.Revision, run.Snapshot.SnapshotHash, release.ManifestHash, release.Artifacts),
                    command.CorrectionReference, simulation.Proposal.JournalEntryId, simulation.SimulationId,
                    simulation.Proposal.RunId, simulation.PreparedBy, command.Owner, command.RequiredAction,
                    "Potential", "Open", authority.ActorId, _timeProvider.GetUtcNow(), simulation.Proposal.Reason,
                    simulation.SimulationId);
                rows.Add(await AppendImpactAsync(store, revision, ct));
            }
            return new FinancialImpactRegisterDto(rows.ToImmutable());
        }, cancellationToken);
    }

    public ValueTask<FinancialImpactRegisterDto> ReadImpactsAsync(string runId,
        ReportingAuthorityScope authority, CancellationToken cancellationToken = default)
    {
        return _repository.ExecuteTransactionAsync(async (tx, ct) =>
        {
            var run = await GetRequiredRunAsync(tx, authority.TenantId, runId, ct);
            if (authority.OrganizationId != run.Scope.OrganizationId || authority.CompanyId != run.Scope.CompanyId)
                throw new ReportingGovernanceAuthorizationException("The register belongs to a different reporting scope.");
            EnsureAccess(run.Access, authority);
            var history = await ImpactStore(tx).ReadImpactsAsync(authority.TenantId, run.SeriesId, ct);
            // A correction can originate in another template with a more restrictive audience.
            // Recheck every linked publication and simulation source before returning a single note.
            var visible = new HashSet<string>(StringComparer.Ordinal);
            var referenced = history.SelectMany(row => new[] { row.Publication.RunId, row.SimulationRunId, row.ReplacementRunId })
                .OfType<string>().Distinct(StringComparer.Ordinal);
            foreach (var ids in referenced.Chunk(IReportingGovernanceTransaction.MaximumRunReadBatchSize))
                foreach (var item in await tx.GetRunsAsync(authority.TenantId, ids, ct))
                {
                    if (item.Scope != (run.Scope with { PeriodId = item.Scope.PeriodId }))
                        continue;
                    try
                    { EnsureAccess(item.Access, authority); }
                    catch (ReportingGovernanceAuthorizationException) { continue; }
                    visible.Add(item.RunId);
                }
            // Never display a stale earlier decision as current if a later review is restricted.
            var allowed = history.GroupBy(row => row.ImpactId).Where(group => group.All(row =>
                visible.Contains(row.Publication.RunId) && visible.Contains(row.SimulationRunId)
                && (row.ReplacementRunId is null || visible.Contains(row.ReplacementRunId)))).ToArray();
            var result = new FinancialImpactRegisterDto([.. allowed.SelectMany(group => group)]);
            if (allowed.Length == 0 || authority.Origin != ReportingCommandOrigin.HumanOperator)
                return result;
            var members = await tx.ListRunsBySeriesAsync(run.Scope.TenantId, run.SeriesId, ct);
            var currentId = members.Where(member => member.Release is not null).MaxBy(member => member.Revision)?.RunId;
            return result with
            {
                Actions = [.. allowed.Where(group => group.Last().Publication.RunId == currentId)
                    .Select(group => AvailableImpactActions(group.Last(), group, authority))]
            };
        }, cancellationToken);
    }

    public ValueTask<FinancialImpactRevisionDto> DecideImpactAsync(FinancialImpactDecisionDto command,
        FinancialCorrectionSimulationDto simulation, ReportingAuthorityScope authority,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateImpactText(command.Note, 1000);
        if (!Sha256Digest.IsCanonical(command.ImpactId) || command.ExpectedVersion < 1)
            throw new ArgumentException("Select a retained impact and positive expected revision.");
        var checker = command.Decision is "Complete" or "Document" or "Return";
        return _repository.ExecuteTransactionAsync(async (tx, ct) =>
        {
            var store = ImpactStore(tx);
            var run = await GetRequiredRunAsync(tx, authority.TenantId, command.RunId, ct);
            EnsureAuthority(authority, run.Scope, checker ? ReportingGovernancePermission.ApproveRestatement
                : ReportingGovernancePermission.RequestRestatement, humanRequired: true);
            EnsureAccess(run.Access, authority);
            var history = (await store.ReadImpactsAsync(authority.TenantId, run.SeriesId, ct))
                .Where(row => row.ImpactId == command.ImpactId && row.Publication.RunId == run.RunId).ToArray();
            var previous = history.LastOrDefault() ?? throw new ReportingGovernanceNotFoundException("The affected publication was not found.");
            var source = await GetRequiredRunAsync(tx, authority.TenantId, previous.SimulationRunId, ct);
            EnsureAccess(source.Access, authority);
            if (simulation.Proposal.RunId != source.RunId || simulation.SnapshotHash != source.Snapshot.SnapshotHash
                || simulation.Proposal.JournalEntryId != previous.JournalEntryId || !Sha256Digest.IsCanonical(simulation.SimulationId)
                || simulation.SimulationId != (command.Decision == "Reassess" ? command.SimulationId : previous.SimulationId))
                throw new ReportingGovernanceException("The reviewed proposal must match the retained journal and impact.");
            var retry = history.SingleOrDefault(row => row.Version == command.ExpectedVersion + 1);
            if (retry is not null && retry.Actor == authority.ActorId && retry.Note == command.Note
                && retry.Decision == command.Decision && retry.SimulationId == simulation.SimulationId
                && (command.ReplacementRunId is null || retry.ReplacementRunId == command.ReplacementRunId))
                return retry;
            EnsureExpectedVersion(previous.Version, command.ExpectedVersion, command.ImpactId);
            await EnsureCurrentPublicationAsync(tx, run, ct);

            if (checker && !IndependentReviewer(previous, history, authority.ActorId))
                throw new ReportingGovernanceAuthorizationException("The impact preparer or owner cannot independently review this correction.");
            var next = previous with
            {
                Version = checked(previous.Version + 1),
                PreviousHash = previous.RevisionHash,
                Decision = command.Decision,
                Actor = authority.ActorId,
                AtUtc = _timeProvider.GetUtcNow(),
                Note = command.Note
            };
            switch (command.Decision)
            {
                case "Confirm" when previous.Status == "Potential":
                    next = next with { Status = "Confirmed" };
                    break;
                case "Remediate" when previous.Status == "Confirmed":
                    next = next with { Status = "Remediation" };
                    break;
                case "SubmitReview" when previous.Status == "Remediation":
                case "Complete" when previous is { Status: "Review", ReplacementRunId: not null }:
                    var replacementId = checker ? previous.ReplacementRunId : command.ReplacementRunId;
                    ValidateImpactText(replacementId, 256);
                    var replacement = await GetRequiredRunAsync(tx, authority.TenantId, replacementId!, ct);
                    EnsureAccess(replacement.Access, authority);
                    if (replacement.RestatementOfRunId != run.RunId || replacement.SeriesId != run.SeriesId
                        || replacement.Scope != run.Scope || replacement.Revision != run.Revision + 1
                        || replacement.GovernanceState != GovernedReportingState.Approved || replacement.Approval is null
                        || replacement.ExecutionState != GovernedReportingExecutionState.Succeeded
                        || checker && !MatchesReviewedReplacement(previous, replacement))
                        throw new ReportingGovernanceException("Review requires the approved replacement for this exact publication and snapshot.");
                    var proof = await VerifyCorrectionAsync(previous, source, run, replacement, checker, ct).ConfigureAwait(false);
                    next = next with
                    {
                        Status = checker ? "Completed" : "Review",
                        CorrectionProof = proof,
                        ReplacementRunId = replacement.RunId,
                        ReplacementSnapshotHash = replacement.Snapshot.SnapshotHash,
                        ReplacementVersion = replacement.Version,
                        EvidenceReference = proof.ComputeHash()
                    };
                    break;
                case "SubmitDisposition" when previous.Status is "Potential" or "Confirmed":
                case "Document" when previous is { Status: "Review", Materiality: not null }:
                    var disposition = await ReviewMaterialityAsync(run, simulation, ct);
                    if (checker && previous.Materiality != disposition)
                        throw new ReportingGovernanceConcurrencyException("Materiality inputs changed. Reassess the correction.");
                    next = next with { Status = checker ? "Documented" : "Review", Materiality = disposition };
                    break;
                case "Return" when previous.Status == "Review":
                case "Reassess":
                    next = next with
                    {
                        Status = checker ? "Confirmed" : "Potential",
                        SimulationId = simulation.SimulationId,
                        PreparedBy = simulation.PreparedBy,
                        ReplacementRunId = null,
                        ReplacementSnapshotHash = null,
                        ReplacementVersion = null,
                        Materiality = null,
                        CorrectionProof = null,
                        EvidenceReference = simulation.SimulationId
                    };
                    break;
                default:
                    throw new ReportingGovernanceException("This impact decision is unavailable at the current review stage.");
            }
            return await AppendImpactAsync(store, next, ct);
        }, cancellationToken);
    }

    private static async ValueTask EnsureCurrentPublicationAsync(
        IReportingGovernanceTransaction tx, GovernedReportingRun run, CancellationToken ct)
    {
        var members = await tx.ListRunsBySeriesAsync(run.Scope.TenantId, run.SeriesId, ct);
        if (run.Release is null || members.Where(item => item.Release is not null).MaxBy(item => item.Revision)?.RunId != run.RunId)
            throw new ReportingGovernanceConcurrencyException("The reporting series advanced. Review its latest published revision.");
    }

    private static FinancialImpactActionDto AvailableImpactActions(FinancialImpactRevisionDto current,
        IEnumerable<FinancialImpactRevisionDto> history, ReportingAuthorityScope authority)
    {
        var commands = ImmutableArray.CreateBuilder<string>();
        if (authority.HasPermission(ReportingGovernancePermission.RequestRestatement))
        {
            switch (current.Status)
            {
                case "Potential":
                    commands.Add("Confirm");
                    break;
                case "Confirmed":
                    commands.Add("Remediate");
                    break;
                case "Remediation":
                    commands.Add("SubmitReview");
                    break;
            }
            if (current.Status is "Potential" or "Confirmed" && current.SimulationRunId == current.Publication.RunId)
                commands.Add("SubmitDisposition");
            commands.Add("Reassess");
        }
        if (current.Status == "Review" && authority.HasPermission(ReportingGovernancePermission.ApproveRestatement)
            && IndependentReviewer(current, history, authority.ActorId))
        {
            commands.Add(current.Materiality is null ? "Complete" : "Document");
            commands.Add("Return");
        }
        return new(current.ImpactId, current.Version, commands.ToImmutable());
    }

    private static bool IndependentReviewer(FinancialImpactRevisionDto previous,
        IEnumerable<FinancialImpactRevisionDto> history, string actor) =>
        !SameActor(previous.Owner, actor) && !SameActor(previous.PreparedBy, actor)
        && !history.Any(row => row.Decision is not ("Return" or "Complete" or "Document") && SameActor(row.Actor, actor));

    private static bool SameActor(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static void ValidateImpactText(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Length > maximum || value.Any(char.IsControl))
            throw new ArgumentException("Supply a nonempty, trimmed impact reference, owner and review note within their limits.");
    }

    private static IFinancialRestatementTransaction ImpactStore(IReportingGovernanceTransaction tx) =>
        tx as IFinancialRestatementTransaction ?? throw new ReportingGovernanceException("The durable correction register is unavailable.");

    private static async ValueTask<FinancialImpactRevisionDto> AppendImpactAsync(
        IFinancialRestatementTransaction store, FinancialImpactRevisionDto revision, CancellationToken ct)
    {
        var signed = revision with { RevisionHash = revision.ComputeHash() };
        await store.AppendImpactAsync(signed, ct);
        return signed;
    }
}
