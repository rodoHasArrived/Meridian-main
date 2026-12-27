using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Application.Services;

/// <summary>The last result of the nightly restore check, which proves that a backup can be restored.</summary>
/// <param name="LastPassedAtUtc">When a backup was last proven restorable, or null when none ever was.</param>
/// <param name="FailingSinceUtc">When the current run of failures began, or null after a pass.</param>
/// <param name="OverdueAtUtc">When a later check should have reported.</param>
public sealed record RestoreCheckStatus(
    int SchemaVersion,
    string Status,
    DateTimeOffset CompletedAtUtc,
    DateTimeOffset? LastPassedAtUtc,
    int ConsecutiveFailures,
    DateTimeOffset? FailingSinceUtc,
    DateTimeOffset OverdueAtUtc)
{
    [JsonIgnore]
    public bool Passed => Status == "passed";
}

/// <summary>Reads the result that <c>invoke-nightly-restore-check.ps1</c> leaves in the data root.</summary>
public static class RestoreCheckStatusReader
{
    public const string RelativePath = "_restore-check/status.json";

    /// <summary>
    /// The latest result in any of <paramref name="dataRoots"/>, or null when no check has ever reported
    /// there. The host's configuration and <c>MDC_DATA_ROOT</c> can name different roots, and the check
    /// uses the variable unless told otherwise.
    /// </summary>
    public static async Task<RestoreCheckStatus?> ReadLatestAsync(IEnumerable<string> dataRoots, CancellationToken ct = default)
    {
        RestoreCheckStatus? latest = null;
        foreach (var root in dataRoots.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal))
        {
            var status = await ReadAsync(root, ct).ConfigureAwait(false);
            if (status is not null && (latest is null || status.CompletedAtUtc > latest.CompletedAtUtc))
                latest = status;
        }

        return latest;
    }

    /// <summary>
    /// The last result, or null when no check has ever reported to this data root.
    /// </summary>
    /// <exception cref="InvalidDataException">The result is there but cannot be understood.</exception>
    public static async Task<RestoreCheckStatus?> ReadAsync(string dataRoot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        try
        {
            await using var stream = new FileStream(
                Path.Combine(dataRoot, RelativePath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var status = await JsonSerializer.DeserializeAsync(stream, RestoreCheckJsonContext.Default.RestoreCheckStatus, ct).ConfigureAwait(false);
            return status is { SchemaVersion: 1, Status: "passed" or "failed" }
                ? status
                : throw new InvalidDataException("The restore check result has an unknown format.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The restore check result is damaged.", ex);
        }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(RestoreCheckStatus))]
internal sealed partial class RestoreCheckJsonContext : JsonSerializerContext;
