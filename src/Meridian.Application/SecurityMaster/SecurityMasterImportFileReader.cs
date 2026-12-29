using System.Text.Json;
using Meridian.Core.Serialization;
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
        if (SecurityMasterExchangePackageReader.IsPackageDocument(content))
        {
            // Retain all-or-nothing package validation, including control totals and the content hash.
            var read = SecurityMasterExchangePackageReader.Read(content);
            if (!read.IsValid || read.Package is null)
                throw new SecurityMasterPackageRefusal(read.Errors);
            var number = 0;
            foreach (var request in read.Package.Securities)
                yield return Item(++number, request);
            yield break;
        }

        using var document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("A Security Master JSON import must contain an array or exchange package.");
        var item = 0;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            item++;
            SecurityMasterImportSourceRow row;
            try
            {
                row = Item(item, element.Deserialize(SecurityMasterJsonContext.Default.CreateSecurityRequest));
            }
            catch (JsonException error)
            {
                row = new(item, null, $"JSON item {item}: {error.Message}");
            }
            yield return row;
        }

        static SecurityMasterImportSourceRow Item(int index, CreateSecurityRequest? request)
            => request?.Identifiers is null || request.Identifiers.Any(identifier => identifier is null)
                ? new(index, null, $"JSON item {index}: Expected a security with an identifiers array containing identifier objects.")
                : new(index, request, null);
    }
}
