using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>One physical CSV data line or JSON array item, numbered from one in the supplied file.</summary>
internal sealed record SecurityMasterImportSourceRow(int SourceRowNumber, CreateSecurityRequest? Request, string? Error);

internal sealed class SecurityMasterPackageRefusal(IReadOnlyList<string> errors)
    : FormatException(string.Join(Environment.NewLine, errors))
{
    internal IReadOnlyList<string> Errors { get; } = errors;
}

internal static class SecurityMasterImportFileReader
{
    internal static IReadOnlyList<SecurityMasterImportSourceRow> ReadRows(
        SecurityMasterCsvParser csvParser, string fileContent, string fileExtension, string actor,
        DateTimeOffset ingestedAtUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (fileContent is null)
        {
            throw new FormatException("Security Master import file content is missing.");
        }

        var extension = SecurityMasterImportService.NormalizeFileExtension(fileExtension);
        var sourceRows = extension switch
        {
            ".csv" => csvParser.ParseRows(fileContent, actor, ingestedAtUtc, ct),
            ".json" => ReadJsonItems(fileContent),
            _ => throw new FormatException($"Unsupported file extension: {fileExtension}")
        };

        var rows = new List<SecurityMasterImportSourceRow>();
        foreach (var row in sourceRows)
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(row.Request is { } request
                ? row with { Request = SecurityMasterImportService.StampImportAuthority(request, actor, ingestedAtUtc) }
                : row);
        }

        return rows;
    }

    private static IEnumerable<SecurityMasterImportSourceRow> ReadJsonItems(string content)
    {
        if (!SecurityMasterExchangePackageReader.TryReadImportRequests(content, out var requests, out var errors))
            throw new SecurityMasterPackageRefusal(errors);
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            var item = i + 1;
            if (request is null || request.Identifiers is null || request.Identifiers.Any(identifier => identifier is null))
            {
                yield return new(item, null, $"JSON item {item}: Expected a security with an identifiers array containing identifier objects.");
                continue;
            }

            yield return new(item, request, null);
        }
    }
}
