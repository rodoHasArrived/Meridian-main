namespace Meridian.Contracts.Workstation;

/// <summary>
/// Environment classifications an installation may declare. A classification is configuration the
/// administrator states, never something inferred from data or strategy-run modes: an installation
/// that does not declare one reports <see cref="Unclassified"/>, and clients must not treat it as
/// production or as safe for research.
/// </summary>
public static class InstallationEnvironmentVocabulary
{
    public const string Production = "production";
    public const string Research = "research";
    public const string Demonstration = "demonstration";
    public const string Development = "development";
    public const string Rehearsal = "rehearsal";
    public const string DisasterRecovery = "disaster-recovery";
    public const string Unclassified = "unclassified";

    /// <summary>Every classification an administrator may declare (excludes <see cref="Unclassified"/>).</summary>
    public static IReadOnlyList<string> Declarable { get; } =
        [Production, Research, Demonstration, Development, Rehearsal, DisasterRecovery];
}

/// <summary>
/// Which Meridian installation answered, so a client can tell one host from another before it
/// exchanges personal workspace state with it. Reachability is not identity: a client that synced
/// with one installation must not silently push the same workspace to a different one.
/// </summary>
/// <param name="InstallationId">
/// Stable random identity minted once per data root. A data root copied to a different path is a
/// different installation and is re-identified, recording <paramref name="ClonedFromInstallationId"/>.
/// </param>
/// <param name="EnvironmentClassification">One of <see cref="InstallationEnvironmentVocabulary"/>.</param>
/// <param name="EnvironmentDeclared">False when no classification was configured (reported as unclassified).</param>
/// <param name="ClonedFromInstallationId">The identity this installation's data root was copied from, if it was.</param>
/// <param name="InstallationCreatedAt">When this identity was minted.</param>
/// <param name="ApplicationVersion">The host build's informational version.</param>
/// <param name="WorkspaceSyncProtocolVersion">The personal-workspace exchange protocol this host speaks.</param>
/// <param name="ObservedAt">Host clock when the identity was read (informational; never used for ordering).</param>
/// <param name="OperatorWorkspaceFingerprint">
/// Non-reversible fingerprint of the calling operator's personal workspace on this installation, so a
/// shared browser can notice a different operator before exchanging anything. Null without a signed-in operator.
/// </param>
public sealed record HostIdentityDto(
    string InstallationId,
    string EnvironmentClassification,
    bool EnvironmentDeclared,
    string? ClonedFromInstallationId,
    DateTimeOffset InstallationCreatedAt,
    string ApplicationVersion,
    int WorkspaceSyncProtocolVersion,
    DateTimeOffset ObservedAt,
    string? OperatorWorkspaceFingerprint = null);

/// <summary>
/// Kinds of personal workspace item the host will hold. Personal workspace state is the operator's
/// own presentation and analytical context; it is never authoritative financial state, so it may be
/// edited offline and exchanged by revision. Financial records, approvals and orders are never
/// personal workspace items.
/// </summary>
public static class PersonalWorkspaceItemKinds
{
    /// <summary>A saved browser workstation layout (route, operating scope, density, companion panes).</summary>
    public const string SavedLayout = "saved-layout";

    /// <summary>
    /// A saved panel workspace (which panels, their arrangement, and the context they share). The
    /// document grants nothing: every panel's figures are read under the operator's own permissions.
    /// </summary>
    public const string PanelWorkspace = "panel-workspace";

    /// <summary>
    /// Unsaved Strategy Builder work, with the saved revision it started from. A proposal only: the
    /// host stores it for the operator's other devices and never runs it or writes it over a saved
    /// definition. Saving goes through the definition store's own revision check.
    /// </summary>
    public const string StrategyDraft = "strategy-draft";

    public static IReadOnlyList<string> All { get; } = [SavedLayout, StrategyDraft, PanelWorkspace];
}

/// <summary>Outcomes of a personal workspace change. Conflicts are an expected outcome, not an error.</summary>
public static class PersonalWorkspaceChangeOutcomes
{
    /// <summary>The change was accepted and produced <see cref="PersonalWorkspaceChangeResultDto.Item"/>'s revision.</summary>
    public const string Applied = "applied";

    /// <summary>
    /// The change was accepted earlier (its change id is recorded, or the stored item already holds
    /// exactly this content). Returned when a client retries after a lost acknowledgment; nothing is
    /// applied twice.
    /// </summary>
    public const string AlreadyApplied = "already-applied";

    /// <summary>
    /// The item moved on since the client's base revision and the content differs. Nothing was
    /// changed; the current item is returned so the client can keep both versions.
    /// </summary>
    public const string Conflict = "conflict";

    /// <summary>
    /// The client's change was addressed to a different installation. Nothing was changed. Clients
    /// must not retry against this host without the operator explicitly rebinding.
    /// </summary>
    public const string WrongInstallation = "wrong-installation";

    /// <summary>
    /// The change was made for a different operator than the one now signed in, for example after a
    /// sign-in from another tab while a client was still sending. Nothing was changed.
    /// </summary>
    public const string WrongOperator = "wrong-operator";
}

/// <summary>One personal workspace item held by the host, including deletion tombstones.</summary>
/// <param name="ItemId">Client-chosen stable identity of the item.</param>
/// <param name="Kind">One of <see cref="PersonalWorkspaceItemKinds"/>.</param>
/// <param name="Revision">Host-assigned, strictly increasing per operator; the only ordering clients may rely on.</param>
/// <param name="Deleted">True for a tombstone, kept so other devices learn of the deletion.</param>
/// <param name="Name">Display name, null for a tombstone.</param>
/// <param name="Content">Opaque, size-bounded client document (never executed by the host), null for a tombstone.</param>
/// <param name="ContentSha256">Lower-case hex SHA-256 of name and content, used for idempotent convergence.</param>
/// <param name="UpdatedAt">Host clock at acceptance; informational only.</param>
/// <param name="UpdatedByDeviceId">The client device that made the change, if it said.</param>
public sealed record PersonalWorkspaceItemDto(
    string ItemId,
    string Kind,
    long Revision,
    bool Deleted,
    string? Name,
    string? Content,
    string ContentSha256,
    DateTimeOffset UpdatedAt,
    string? UpdatedByDeviceId);

/// <summary>
/// The operator's personal workspace items changed after <paramref name="Since"/>, with the
/// watermark a client stores once it has durably applied them.
/// <paramref name="OperatorWorkspaceFingerprint"/> says whose items they are, so a client can refuse another operator's.
/// </summary>
public sealed record PersonalWorkspaceSnapshotDto(
    string InstallationId,
    long Since,
    long Watermark,
    IReadOnlyList<PersonalWorkspaceItemDto> Items,
    string? OperatorWorkspaceFingerprint = null);

/// <summary>
/// A client's change to one personal workspace item.
/// </summary>
/// <param name="ChangeId">Client-generated unique id; a retry of the same change reuses it.</param>
/// <param name="Kind">One of <see cref="PersonalWorkspaceItemKinds"/>.</param>
/// <param name="BaseRevision">The revision the client edited, or null/0 when creating the item.</param>
/// <param name="Deleted">True to delete (leaves a tombstone).</param>
/// <param name="Name">Display name; required unless deleting.</param>
/// <param name="Content">Opaque client document; required unless deleting.</param>
/// <param name="DeviceId">Client device identity (random, local); informational.</param>
/// <param name="ExpectedInstallationId">The installation the client believes it is talking to.</param>
/// <param name="ExpectedOperatorFingerprint">
/// The operator workspace fingerprint the client is bound to. When given, the host refuses the change for any other operator.
/// </param>
public sealed record PersonalWorkspaceChangeRequest(
    string ChangeId,
    string Kind,
    long? BaseRevision,
    bool Deleted,
    string? Name,
    string? Content,
    string? DeviceId,
    string ExpectedInstallationId,
    string? ExpectedOperatorFingerprint = null);

/// <summary>The outcome of a <see cref="PersonalWorkspaceChangeRequest"/>.</summary>
/// <param name="Outcome">One of <see cref="PersonalWorkspaceChangeOutcomes"/>.</param>
/// <param name="ChangeId">The request's change id, echoed.</param>
/// <param name="Item">The item as the host now holds it (null only for wrong-installation or an unknown item).</param>
/// <param name="Watermark">The operator's current workspace revision.</param>
public sealed record PersonalWorkspaceChangeResultDto(
    string Outcome,
    string ChangeId,
    PersonalWorkspaceItemDto? Item,
    long Watermark);
