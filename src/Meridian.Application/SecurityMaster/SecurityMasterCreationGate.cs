using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Application.SecurityMaster;

/// <summary>What happened to one new security offered to the Security Master.</summary>
public enum SecurityMasterCreationOutcome
{
    /// <summary>The Standard profile applies and the security was created.</summary>
    Created,

    /// <summary>A governed creation draft was staged. The security does not exist until it is approved and published.</summary>
    DraftStaged,

    /// <summary>An earlier creation draft of the same security is still open. Nothing was written.</summary>
    DraftPending,

    /// <summary>A reviewer rejected a draft that proposes exactly this. Nothing was written.</summary>
    DraftRejected,

    /// <summary>Independent approval is required and this host cannot stage a draft. Nothing was written.</summary>
    ApprovalRequired,

    /// <summary>The proposal was refused for what it asked, for example terms the create would refuse. Nothing was written.</summary>
    Refused
}

/// <summary>The outcome for one new security, with a message an operator can act on.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Message">The operator-facing text; null for a plain create.</param>
public sealed record SecurityMasterCreationResult(SecurityMasterCreationOutcome Outcome, string? Message)
{
    /// <summary>The created security. Set only for <see cref="SecurityMasterCreationOutcome.Created"/>.</summary>
    public SecurityDetailDto? Created { get; init; }

    /// <summary>The staged or already open draft revision.</summary>
    public Guid? RevisionId { get; init; }

    /// <summary>The security id the draft carries.</summary>
    public Guid? SecurityId { get; init; }

    /// <summary>The terms an open draft states differently from this request.</summary>
    public IReadOnlyList<string> ChangedFields { get; init; } = [];
}

/// <summary>Who offers the new security, and the evidence and reason a reviewer sees on the draft.</summary>
public sealed record SecurityMasterCreationProposal(string Actor, string Justification, string? EvidenceReference = null)
{
    /// <summary>
    /// True when a person asks for this one security. A repeated load leaves a rejected proposal alone
    /// until its row changes; a person may propose the same security again.
    /// </summary>
    public bool ProposeAgainAfterRejection { get; init; }
}

/// <summary>
/// The one place in-process callers learn whether a new security needs a second person. Every automated
/// ingest and the desktop use it, so the file import, the command line and WPF cannot disagree. Under the
/// Standard profile new securities are created directly. Under the Institutional profile each becomes a
/// governed creation draft, the same draft the browser workstation and the import plan stage.
/// </summary>
public interface ISecurityMasterCreationGate
{
    /// <summary>
    /// Starts one run and reads the profile once for it, so one run cannot create some securities and
    /// stage others.
    /// </summary>
    SecurityMasterCreationRun BeginRun();
}

/// <inheritdoc />
public sealed class SecurityMasterCreationGate : ISecurityMasterCreationGate
{
    private readonly ISecurityMasterGovernanceRequirements? _requirements;
    private readonly IServiceScopeFactory? _scopes;
    private readonly ISecurityMasterRevisionStore? _revisions;

    /// <param name="requirements">Decides the profile; without it securities are created directly.</param>
    /// <param name="scopes">Resolves the scoped workbench command service, when the host composes one.</param>
    /// <param name="revisions">Finds drafts an earlier run left open.</param>
    public SecurityMasterCreationGate(
        ISecurityMasterGovernanceRequirements? requirements,
        IServiceScopeFactory? scopes = null,
        ISecurityMasterRevisionStore? revisions = null)
    {
        _requirements = requirements;
        _scopes = scopes;
        _revisions = revisions;
    }

    /// <summary>
    /// The gate of a caller that composes none. Securities are created directly, and
    /// <see cref="SecurityMasterService"/> still refuses while the Institutional profile is in force.
    /// </summary>
    public static ISecurityMasterCreationGate Direct { get; } = new SecurityMasterCreationGate(null);

    /// <summary>The one line an ingest reports for all the new securities it could not stage.</summary>
    public static string RefusalSummary(int count)
        => $"{GovernedCreationRequiredException.Title}: {count} new securities were not created. {GovernedCreationRequiredException.Detail}";

    /// <inheritdoc />
    public SecurityMasterCreationRun BeginRun()
        => new(_requirements?.Current.Profile == SecurityMasterGovernanceProfile.Institutional, _scopes, _revisions);
}

/// <summary>One ingest run, or one operator create. Not safe for concurrent use.</summary>
public sealed class SecurityMasterCreationRun
{
    private readonly IServiceScopeFactory? _scopes;
    private readonly ISecurityMasterRevisionStore? _revisions;
    private readonly OpenCreationChecks _checks = new();
    private Dictionary<(SecurityIdentifierKind Kind, string Value, string Scope), List<ProposedDraft>>? _open;
    private Dictionary<(SecurityIdentifierKind Kind, string Value, string Scope), List<ProposedDraft>>? _rejected;

    internal SecurityMasterCreationRun(bool requiresApproval, IServiceScopeFactory? scopes, ISecurityMasterRevisionStore? revisions)
    {
        RequiresApproval = requiresApproval;
        _scopes = scopes;
        _revisions = revisions;
    }

    /// <summary>True when a new security needs an independent approver.</summary>
    public bool RequiresApproval { get; }

    /// <summary>
    /// Creates the security under the Standard profile, or stages it for approval under the Institutional
    /// one. A failed write throws, as the underlying service does.
    /// </summary>
    public async Task<SecurityMasterCreationResult> SubmitAsync(
        ISecurityMasterService service, CreateSecurityRequest request, SecurityMasterCreationProposal proposal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(request);
        if (RequiresApproval)
            return await StageAsync(request, proposal, ct).ConfigureAwait(false);

        try
        {
            var created = await service.CreateAsync(request, ct).ConfigureAwait(false);
            return new(SecurityMasterCreationOutcome.Created, null) { Created = created };
        }
        catch (GovernedCreationRequiredException refusal)
        {
            // The caller composed no gate, or the profile became Institutional during the run.
            return new(SecurityMasterCreationOutcome.ApprovalRequired, refusal.Message);
        }
    }

    /// <summary>
    /// Stages the security as a governed creation draft in the proposer's name. A rerun finds the draft an
    /// earlier run left open by its identifiers, because provider and file rows get a new security id each time.
    /// It finds a rejected draft the same way: a reviewer who refused a proposal is not asked again until the
    /// row changes or a person asks.
    /// </summary>
    public async Task<SecurityMasterCreationResult> StageAsync(
        CreateSecurityRequest request, SecurityMasterCreationProposal proposal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentException.ThrowIfNullOrWhiteSpace(proposal.Actor);

        request = SecurityMasterService.WithStatedCurrency(request);
        if (await FindEarlierDraftAsync(request, proposal.ProposeAgainAfterRejection, ct).ConfigureAwait(false) is { } earlier)
            return earlier;

        using var scope = _scopes?.CreateScope();
        if (scope?.ServiceProvider.GetService<ISecurityMasterWorkbenchCommandService>() is not { } workbench)
            return new(SecurityMasterCreationOutcome.ApprovalRequired, new GovernedCreationRequiredException().Message);

        try
        {
            var draft = new ProposeSecurityCreationRequest(request, proposal.EvidenceReference, proposal.Justification, proposal.Actor);
            var staged = workbench is SecurityMasterWorkbenchCommandService service
                ? await service.ProposeCreationCoreAsync(draft, null, ct, _checks).ConfigureAwait(false)
                : await workbench.ProposeSecurityCreationAsync(draft, ct).ConfigureAwait(false);
            Remember(staged.RevisionId, request with { SecurityId = staged.SecurityId });
            return new(SecurityMasterCreationOutcome.DraftStaged,
                $"Draft {staged.RevisionId:D} was staged for approval. The security does not exist until a second person approves it and it is published.")
            { RevisionId = staged.RevisionId, SecurityId = staged.SecurityId };
        }
        catch (ArgumentException refusal)
        {
            return new(SecurityMasterCreationOutcome.Refused, refusal.Message);
        }
    }

    /// <summary>
    /// The open or rejected draft that already covers the request, or null when it may be staged. For a
    /// caller that stages through its own delegate; it then calls <see cref="Remember"/>.
    /// </summary>
    internal async Task<SecurityMasterCreationResult?> FindEarlierDraftAsync(
        CreateSecurityRequest request, bool proposeAgainAfterRejection, CancellationToken ct)
        => await FindOpenDraftAsync(request, ct).ConfigureAwait(false)
            ?? (proposeAgainAfterRejection ? null : await FindRejectedAsync(request, ct).ConfigureAwait(false));

    private async Task<SecurityMasterCreationResult?> FindOpenDraftAsync(CreateSecurityRequest request, CancellationToken ct)
    {
        if (_revisions is null)
            return null;

        _open ??= await LoadAsync(
            [SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, SecurityMasterRevisionStateDto.Approved], ct)
            .ConfigureAwait(false);
        var matches = Keys(request)
            .SelectMany(key => _open.TryGetValue(key, out var drafts) ? drafts : [])
            .DistinctBy(static draft => draft.RevisionId)
            .ToArray();
        if (matches.Length == 0)
            return null;
        if (matches.Any(static draft => draft.Scoped))
            return new(SecurityMasterCreationOutcome.Refused, "An identifier matches a pending listing. Review existing claims first.");
        if (matches.Length > 1)
        {
            return new(SecurityMasterCreationOutcome.Refused,
                $"its identifiers are proposed by {matches.Length} open creation drafts ({string.Join(", ", matches.Select(static draft => draft.RevisionId).Order())}); discard the duplicates first");
        }

        var match = matches[0];
        if (SecurityMasterFeedOwnerLookup.ContradictedIdentifier(request.Identifiers, match.Security.Identifiers) is { } contradicted)
        {
            return new(SecurityMasterCreationOutcome.Refused,
                $"open creation draft {match.RevisionId:D} proposes the ticker with a different {contradicted.Kind}; review ticker reuse");
        }

        var changed = SecurityStatedTerms.Changed(match.Security, request);
        return new(SecurityMasterCreationOutcome.DraftPending,
            changed.Count == 0
                ? $"Draft {match.RevisionId:D} of this security is already awaiting approval."
                : $"Draft {match.RevisionId:D} of this security is already awaiting approval with different terms ({string.Join(", ", changed)}). Discard it before proposing the new terms.")
        {
            RevisionId = match.RevisionId,
            SecurityId = match.Security.SecurityId,
            ChangedFields = changed
        };
    }

    private async Task<SecurityMasterCreationResult?> FindRejectedAsync(CreateSecurityRequest request, CancellationToken ct)
    {
        if (_revisions is null)
            return null;

        _rejected ??= await LoadAsync([SecurityMasterRevisionStateDto.Rejected], ct).ConfigureAwait(false);
        var match = Keys(request)
            .SelectMany(key => _rejected.TryGetValue(key, out var drafts) ? drafts : [])
            .FirstOrDefault(draft => SecurityMasterSecurityCreation.ProposesTheSame(draft.Security, request));
        if (match is { Scoped: true })
            return new(SecurityMasterCreationOutcome.Refused, "An earlier listing needs individual review.");
        return match is null
            ? null
            : new(SecurityMasterCreationOutcome.DraftRejected,
                $"Draft {match.RevisionId:D} proposed exactly this security and was rejected, so it was not staged again. Correct the source, or propose the security yourself.")
            { RevisionId = match.RevisionId };
    }

    // Every revision, not a page of them: a full provider load can leave thousands, and one that is missed
    // would be staged twice.
    private async Task<Dictionary<(SecurityIdentifierKind Kind, string Value, string Scope), List<ProposedDraft>>> LoadAsync(
        SecurityMasterRevisionStateDto[] states, CancellationToken ct)
    {
        var index = new Dictionary<(SecurityIdentifierKind Kind, string Value, string Scope), List<ProposedDraft>>();
        var revisions = await _revisions!.ListByStatesAsync(states, int.MaxValue, ct).ConfigureAwait(false);
        foreach (var revision in revisions.Where(SecurityMasterSecurityCreation.IsCreationRevision))
        {
            if (SecurityMasterSecurityCreation.TryRead(revision) is { } security)
                Add(index, new(revision.RevisionId, security with { SecurityId = revision.SecurityId },
                    revision.FundProfileId is not null || revision.ImportMember is not null));
        }

        return index;
    }

    /// <summary>Lets later rows of this run find a draft staged after the open drafts were read.</summary>
    internal void Remember(Guid revisionId, CreateSecurityRequest security)
    {
        if (_open is not null)
            Add(_open, new(revisionId, security));
    }

    private static void Add(Dictionary<(SecurityIdentifierKind Kind, string Value, string Scope), List<ProposedDraft>> index, ProposedDraft draft)
    {
        foreach (var key in Keys(draft.Security))
        {
            if (!index.TryGetValue(key, out var drafts))
                index[key] = drafts = [];
            drafts.Add(draft);
        }
    }

    private static IEnumerable<(SecurityIdentifierKind Kind, string Value, string Scope)> Keys(CreateSecurityRequest request)
        => SecurityMasterSecurityCreation.IdentityKeys(request);

    private sealed record ProposedDraft(Guid RevisionId, CreateSecurityRequest Security, bool Scoped = false);
}
