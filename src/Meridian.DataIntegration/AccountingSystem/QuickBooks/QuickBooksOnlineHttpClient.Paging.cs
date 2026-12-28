using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Meridian.DataIntegration.AccountingSystem.QuickBooks;

public sealed partial class QuickBooksOnlineHttpClient
{
    // QuickBooks queries return a partial result by default. Bound the work and require
    // stable, nonrepeating identities before retaining the combined import.
    private async IAsyncEnumerable<JsonElement> ReadQueryAsync(QuickBooksOnlineConnection connection, string token,
        string resource, string condition, [EnumeratorCancellation] CancellationToken ct)
    {
        const int pageSize = 1000;
        const int maxPages = 100;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var first = seen.Count + 1;
            var query = FormattableString.Invariant($"select * from {resource}{condition} orderby Id startposition {first} maxresults {pageSize}");
            using var response = await GetJsonAsync(BuildQueryUri(connection, query), token, ct).ConfigureAwait(false);
            if (TryGetProperty(response.RootElement, "Fault", out _) || TryGetProperty(response.RootElement, "Warnings", out _) ||
                !TryGetProperty(response.RootElement, "QueryResponse", out var result) || result.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("QuickBooks did not return the requested query response.");
            var more = ReadBool(result, "hasMore");
            if (more is null && TryGetProperty(result, "hasMore", out _) ||
                new[] { "startPosition", "totalCount", "maxResults" }.Any(name =>
                    TryGetProperty(result, name, out _) && ReadString(result, name) is null))
                throw new InvalidOperationException("QuickBooks returned malformed pagination metadata.");
            if (ReadString(result, "startPosition") is { } position &&
                (!int.TryParse(position, NumberStyles.None, CultureInfo.InvariantCulture, out var observed) || observed != first))
                throw new InvalidOperationException("QuickBooks returned a different page than requested.");
            if (ReadString(result, "totalCount") is { } count)
            {
                if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
                    || total.HasValue && total.Value != amount || amount > maxPages * pageSize)
                    throw new InvalidOperationException("QuickBooks population changed or exceeds the page limit.");
                total = amount;
            }
            if (!TryGetProperty(result, resource, out var rows))
            {
                if (more == true || total.HasValue && total.Value != seen.Count || ReadString(result, "maxResults") is not (null or "0"))
                    throw new InvalidOperationException("QuickBooks omitted a required result page.");
                yield break;
            }
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > pageSize ||
                ReadString(result, "maxResults") is { } returned &&
                (!int.TryParse(returned, NumberStyles.None, CultureInfo.InvariantCulture, out var records) || records != rows.GetArrayLength()) ||
                rows.GetArrayLength() < pageSize && !total.HasValue && more == true)
                throw new InvalidOperationException("QuickBooks returned an invalid page.");
            foreach (var record in rows.EnumerateArray())
            {
                var id = ReadString(record, "Id");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id.Trim()))
                    throw new InvalidOperationException("QuickBooks returned a missing or duplicate record identity.");
                yield return record;
            }
            if (total.HasValue && (seen.Count > total || rows.GetArrayLength() == 0 && total > seen.Count ||
                more.HasValue && more.Value != (seen.Count < total)))
                throw new InvalidOperationException("QuickBooks page counts disagree with the provider total.");
            if (total.HasValue ? seen.Count == total.Value : rows.GetArrayLength() < pageSize)
                yield break;
        }
        throw new InvalidOperationException("The QuickBooks population exceeded the safe page limit. Review a smaller date range.");
    }

    private static decimal ReadBalance(JsonElement column)
    {
        var text = ReadString(column, "value") ?? throw new InvalidOperationException("QuickBooks omitted a report amount.");
        return text.Length == 0 ? 0m : ParseDecimal(text)
            ?? throw new InvalidOperationException("Invalid QuickBooks trial balance amount.");
    }

    private static IReadOnlyDictionary<string, string>? ReadPostingDimensions(JsonElement detail)
    {
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in new[] { "Class", "Department" })
        {
            if (!TryGetProperty(detail, key + "Ref", out _))
                continue;
            var id = ReadReferenceValue(detail, key + "Ref");
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("A QuickBooks dimension has no identifier.");
            values.Add(key.ToLowerInvariant(), id);
        }
        return values.Count == 0 ? null : values;
    }
}
