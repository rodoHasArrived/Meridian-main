namespace Meridian.Application.SecurityMaster;

/// <summary>
/// A direct create of a security refused because the Institutional governance profile is in force: the
/// security must be staged as a governed creation draft and approved by a second person. Raised by
/// <see cref="SecurityMasterService"/> itself, so no in-process caller of
/// <c>ISecurityMasterService.CreateAsync</c> can bypass the rule. Callers normally go through
/// <see cref="ISecurityMasterCreationGate"/>, which stages the draft instead.
/// </summary>
public sealed class GovernedCreationRequiredException : InvalidOperationException
{
    /// <summary>The refusal's stable name: the HTTP problem title and the start of every ingest message.</summary>
    public const string Title = "GovernedCreationRequired";

    /// <summary>Why the create is refused and how to proceed.</summary>
    public const string Detail =
        "The Institutional governance profile requires independent approval of new securities, and this host cannot stage "
        + "creation drafts. Propose the security in the browser workstation, or plan the import file there with "
        + "POST /api/security-master/import/plan?stageDrafts=true. A second person then approves the draft before it is published.";

    public GovernedCreationRequiredException()
        : base($"{Title}: {Detail}")
    {
    }
}
