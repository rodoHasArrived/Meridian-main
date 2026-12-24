namespace Meridian.Contracts.SecurityMaster;

public sealed record ResolveSecurityRequest(
    SecurityIdentifierKind IdentifierKind,
    string IdentifierValue,
    string? Provider,
    DateTimeOffset? AsOfUtc,
    bool ActiveOnly = false);

/// <summary>
/// Searches or browses securities. A blank <paramref name="Query"/> matches every security that
/// passes the other filters, ordered by display name; page with <paramref name="Take"/> and
/// <paramref name="Skip"/>.
/// </summary>
public sealed record SecuritySearchRequest(
    string Query,
    int Take = 50,
    int Skip = 0,
    bool ActiveOnly = false,
    string? CustomProfileId = null,
    int? ProfileVersion = null,
    string? ProfileFieldKey = null,
    string? ProfileFieldValue = null)
{
    /// <summary>The most securities an HTTP browse (a request with no text or profile filter) returns in one page.</summary>
    public const int MaxBrowseTake = 500;

    public bool PrefixOnly { get; init; }

    /// <summary>
    /// Limits results to one asset class: a <see cref="SecurityAssetClassCatalog"/> name or alias,
    /// in any casing. Blank means every asset class.
    /// </summary>
    public string? AssetClass { get; init; }
}

/// <summary>Reads the newest <paramref name="Take"/> events of a security, newest first.</summary>
public sealed record SecurityHistoryRequest(
    Guid SecurityId,
    int Take = 100);
