using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services.Investigations;

/// <summary>One page of an investigation as the desktop shows it.</summary>
/// <param name="Status">Plain-text change status; never conveyed by colour alone.</param>
/// <param name="NeedsAttention">True when the record changed or is no longer available.</param>
public sealed record InvestigationPageRow(
    string Label,
    string Route,
    string Added,
    string Status,
    string Detail,
    bool NeedsAttention);

/// <summary>
/// Desktop reading of the operator's investigations, kept on the host by the browser workstation.
/// The desktop shows the same pages and the host's change check, and opens a page in the browser
/// workstation; it never edits an investigation or a record.
/// </summary>
public static class InvestigationPresentation
{
    private static readonly IReadOnlyDictionary<string, string> StatusLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Unchanged"] = "Unchanged",
        ["Changed"] = "Changed since added",
        ["NoLongerAvailable"] = "No longer available",
        ["NotCheckable"] = "Not tracked",
        ["Unavailable"] = "Could not check"
    };

    public static string StatusLabel(string status) =>
        StatusLabels.TryGetValue(status, out var label) ? label : status;

    /// <summary>Rows in the order the pages were added; a page the check did not cover says so.</summary>
    public static IReadOnlyList<InvestigationPageRow> BuildRows(InvestigationDto investigation, InvestigationFreshnessDto? freshness)
    {
        ArgumentNullException.ThrowIfNull(investigation);
        var checkedPages = freshness is not null && string.Equals(freshness.InvestigationId, investigation.InvestigationId, StringComparison.Ordinal)
            ? freshness.Pages.ToDictionary(static page => page.Route, StringComparer.Ordinal)
            : new Dictionary<string, InvestigationPageFreshnessDto>(StringComparer.Ordinal);

        return investigation.Pages.Select(page =>
        {
            var added = page.AddedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            if (!checkedPages.TryGetValue(page.Route, out var check))
            {
                return new InvestigationPageRow(page.Label, page.Route, added, "Not checked",
                    freshness is null ? "Changes have not been checked yet." : "This page was not covered by the last check.", false);
            }

            return new InvestigationPageRow(page.Label, page.Route, added, StatusLabel(check.Status), check.Detail,
                check.Status is "Changed" or "NoLongerAvailable");
        }).ToArray();
    }

    /// <summary>A one-line summary of the last change check.</summary>
    public static string Summarize(InvestigationDto investigation, InvestigationFreshnessDto? freshness, string? failure)
    {
        ArgumentNullException.ThrowIfNull(investigation);
        if (failure is not null)
            return $"Changes could not be checked: {failure}";
        if (investigation.Pages.Count == 0)
            return "No pages yet. Add pages from the browser workstation.";
        if (freshness is null)
            return "Changes have not been checked yet.";

        // Only Unchanged, Changed and NoLongerAvailable are findings. A page that is not tracked, could
        // not be read or was not covered was not checked, and must not read as unchanged.
        var rows = BuildRows(investigation, freshness);
        var attention = rows.Count(static row => row.NeedsAttention);
        var unchanged = rows.Count(static row => row.Status == StatusLabels["Unchanged"]);
        var notChecked = rows.Count - attention - unchanged;
        var notCheckedText = $"{notChecked} {(notChecked == 1 ? "page was" : "pages were")} not checked";
        var checkedAt = freshness.CheckedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var finding = (attention, unchanged, notChecked) switch
        {
            (0, _, 0) => "No page's record has changed",
            (0, 0, _) => $"{notCheckedText}, so whether anything changed is not known",
            (0, _, _) => $"No change in the {unchanged} {(unchanged == 1 ? "page" : "pages")} checked; {notCheckedText}",
            _ => $"{attention} {(attention == 1 ? "page needs" : "pages need")} a second look{(notChecked == 0 ? string.Empty : $"; {notCheckedText}")}"
        };
        return $"{finding}. Last check {checkedAt}.";
    }

    /// <summary>
    /// The browser-workstation address for a page, or null when the host address or the route is not
    /// usable. Only in-app paths are opened, so a stored route can never point the desktop elsewhere.
    /// </summary>
    public static string? BrowserWorkstationUrl(string? hostBaseUrl, string route)
    {
        if (string.IsNullOrWhiteSpace(hostBaseUrl) || !Uri.TryCreate(hostBaseUrl, UriKind.Absolute, out var host)
            || (host.Scheme != Uri.UriSchemeHttp && host.Scheme != Uri.UriSchemeHttps))
            return null;
        if (string.IsNullOrWhiteSpace(route) || route[0] != '/' || route.StartsWith("//", StringComparison.Ordinal) || route.Contains('\\'))
            return null;

        var url = $"{host.GetLeftPart(UriPartial.Authority)}/workstation{route}";
        return Uri.TryCreate(url, UriKind.Absolute, out var resolved) && resolved.Host == host.Host ? resolved.ToString() : null;
    }

    public static string FreshnessRoute(string investigationId) =>
        UiApiRoutes.WithParam(UiApiRoutes.WorkstationInvestigationFreshness, "investigationId", investigationId);
}
