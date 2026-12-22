namespace Meridian.Application.Setup;

/// <summary>
/// The one declaration of which Setup Assistant capabilities a workstation page needs. The API,
/// browser workstation, desktop workstation, CLI and MCP server all resolve pages here, so no
/// client keeps its own route table.
/// </summary>
/// <remarks>
/// A page is listed only when its primary data comes from the capability's prerequisites. A page
/// that reads another store, or reports its own source status, maps to nothing: an absent
/// declaration means "not assessed", never "ready".
/// </remarks>
public static class SetupPageCapabilities
{
    private const int MaximumPageLength = 512;

    private sealed record PageDeclaration(string Route, bool IncludesChildren, string[] CapabilityIds);

    private static readonly PageDeclaration[] Declarations =
    [
        new("/trading", true, ["paper-execution"]),
        new("/data", true, ["market-data-collection"]),
        new("/strategy", true, ["historical-research"]),
        // Only the workspace home reads fund accounts first. NAV, account activity and the other
        // undeclared portfolio pages combine several stores and report their own source status.
        new("/portfolio", false, ["portfolio-records"]),
        new("/portfolio/loan-book", true, ["loan-servicing"]),
        // Loan debt service is one of the agenda's sources. The agenda cannot tell that the loans
        // behind it are held in memory, so the page has to say it.
        new("/portfolio/obligations", true, ["loan-servicing"]),
        new("/accounting", true, ["investment-accounting"]),
        // The approvals page lists journal approvals and bank payments. Its inbox is another page.
        new("/accounting/approvals", false, ["investment-accounting", "payment-approvals"]),
        new("/accounting/factor-paydown", true, ["investment-accounting", "asset-operations"]),
        new("/accounting/security-master", true, ["security-master"]),
        // Margin control reads ingested collateral files, not the ledger.
        new("/accounting/margin-control", true, []),
        new("/reporting", true, ["governed-reporting"]),
        new("/records/instrument", true, ["security-master"])
    ];

    /// <summary>Every declared route, for checking the declarations against the browser's routes.</summary>
    public static IReadOnlyList<string> DeclaredRoutes { get; } =
        Declarations.Select(static declaration => declaration.Route).ToArray();

    /// <summary>
    /// Normalizes a workstation page path: the query, fragment and trailing slash are dropped.
    /// Returns null when the value is not an absolute page path.
    /// </summary>
    public static string? NormalizePage(string? page)
    {
        if (string.IsNullOrWhiteSpace(page))
            return null;

        var path = page.Trim();
        var end = path.IndexOfAny(['?', '#']);
        if (end >= 0)
            path = path[..end];
        if (path.Length is 0 or > MaximumPageLength
            || path[0] != '/'
            || path.StartsWith("//", StringComparison.Ordinal)
            || path.Any(char.IsControl))
        {
            return null;
        }

        var trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    /// <summary>
    /// The capabilities a page needs, from its most specific declaration; empty when the page has
    /// none. Expects a path from <see cref="NormalizePage"/>.
    /// </summary>
    public static IReadOnlyList<string> Resolve(string page)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(page);
        return Declarations
            .Where(declaration => page.Equals(declaration.Route, StringComparison.OrdinalIgnoreCase)
                || (declaration.IncludesChildren && page.StartsWith(declaration.Route + "/", StringComparison.OrdinalIgnoreCase)))
            .MaxBy(static declaration => declaration.Route.Length)
            ?.CapabilityIds ?? [];
    }
}
