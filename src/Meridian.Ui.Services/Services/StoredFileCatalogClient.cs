using System.Globalization;
using Meridian.Contracts.Api;

namespace Meridian.Ui.Services;

/// <summary>One stored market-data file as the host's catalog describes it.</summary>
/// <param name="EventCount">
/// Null when the catalog holds no count. The catalog stores zero for a file it never counted, such as
/// Parquet, so zero is not evidence of an empty file.
/// </param>
public sealed record StoredFileEntry(
    string Symbol, string DataType, string Source, DateOnly? Date, string Format, long? SizeBytes, long? EventCount);

/// <summary>The stored-file listing, or why it could not be read.</summary>
public sealed record StoredFileCatalogResult(IReadOnlyList<StoredFileEntry> Files, bool Truncated, string? Error)
{
    public static StoredFileCatalogResult Failed(string error) => new([], false, error);
}

/// <summary>Lists stored market-data files.</summary>
public interface IStoredFileCatalogClient
{
    Task<StoredFileCatalogResult> LoadAsync(CancellationToken ct = default);
}

/// <summary>
/// Reads the listing through the same data-query route the browser's Data query page uses, so both
/// workstations describe the same catalog under the same permission.
/// </summary>
public sealed class StoredFileCatalogClient : IStoredFileCatalogClient
{
    /// <summary>The most files one listing holds. The host also applies its own row limit.</summary>
    internal const int MaxFiles = 10_000;

    // The host keeps every row the query produces against a quota all operators share, so the query is
    // bounded here. The extra row tells a full listing from one that was cut short.
    internal static readonly string Sql =
        "SELECT symbol, event_type, source, date, format, size_bytes, event_count FROM meridian_files "
        + "ORDER BY date DESC NULLS LAST, symbol, event_type "
        + $"LIMIT {MaxFiles + 1}";
    private const int ColumnCount = 7;

    private readonly ApiClientService _api;

    public StoredFileCatalogClient() : this(ApiClientService.Instance) { }

    internal StoredFileCatalogClient(ApiClientService api) => _api = api;

    public async Task<StoredFileCatalogResult> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var response = await _api
            .PostWithResponseAsync<QueryResponse>(UiApiRoutes.WorkstationDataQuery, new { sql = Sql }, ct)
            .ConfigureAwait(false);
        if (!response.Success || response.Data is null)
            return StoredFileCatalogResult.Failed(Reason(response));
        // A refused or failed query arrives as a successful response that says so.
        if (!response.Data.Success || response.Data.Rows is null)
            return StoredFileCatalogResult.Failed(response.Data.Error ?? "The host could not read the file list.");
        if (response.Data.Rows.Any(row => row.Length != ColumnCount))
            return StoredFileCatalogResult.Failed("The host returned a file list this version cannot read.");

        return new StoredFileCatalogResult(
            response.Data.Rows.Take(MaxFiles).Select(ToEntry).ToArray(),
            response.Data.Truncated || response.Data.Rows.Count > MaxFiles,
            null);
    }

    /// <summary>A plain sentence for the operator, never the raw response body.</summary>
    private static string Reason(ApiResponse<QueryResponse> response)
    {
        // Without a status there was no response, so the message is the client's own.
        var reason = response.StatusCode == 0
            ? response.ErrorMessage
            : MarketDataLifecycleClient.ProblemDetail(response.ErrorMessage);
        return !string.IsNullOrWhiteSpace(reason) ? reason
            : response.StatusCode is 0 or 200 ? "The host did not return a file list."
            : $"The host did not return a file list (HTTP {response.StatusCode}).";
    }

    private static StoredFileEntry ToEntry(string?[] row) => new(
        row[0] ?? string.Empty,
        row[1] ?? string.Empty,
        row[2] ?? string.Empty,
        // DATE is written as a date or as a timestamp depending on the host's driver; both start with the date.
        row[3] is { Length: >= 10 } date && DateOnly.TryParseExact(
            date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null,
        row[4] ?? string.Empty,
        ParseCount(row[5]),
        ParseCount(row[6]) is > 0 and var events ? events : null);

    private static long? ParseCount(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    internal sealed record QueryResponse(bool Success, string? Error, IReadOnlyList<string?[]>? Rows, bool Truncated);
}
