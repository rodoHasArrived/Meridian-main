using System.Globalization;
using System.Text;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>The <c>X-Meridian-Exchange-*</c> response headers every file exchange export carries.</summary>
internal static class ExchangeExportHeaders
{
    public static void Write(HttpContext context, HoldingsExportResult export)
    {
        context.Response.Headers["X-Meridian-Exchange-Schema"] = $"{export.SchemaId}/{export.SchemaVersion}";
        context.Response.Headers["X-Meridian-Exchange-Content-Hash"] = export.ContentHash;
        context.Response.Headers["X-Meridian-Exchange-Omitted-Fields"] = export.OmittedFields.Count == 0
            ? "none" : HeaderText(string.Join("; ", export.OmittedFields));
    }

    /// <summary>
    /// Omitted fields name source columns, and a response header holds printable ASCII only: the server refuses
    /// the whole response otherwise. Any other character is written as <c>\uXXXX</c>.
    /// </summary>
    internal static string HeaderText(string value)
    {
        const int limit = 4_000;
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (builder.Length >= limit)
                return builder.Append("...").ToString();
            _ = c is >= ' ' and <= '~' ? builder.Append(c) : builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
        }
        return builder.ToString();
    }
}
