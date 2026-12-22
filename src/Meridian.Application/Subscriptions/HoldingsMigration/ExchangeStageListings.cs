using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// The identifying header of one retained holdings stage. A listing reads headers only: the stage's
/// content hash is verified when the stage itself is opened, never by the listing.
/// </summary>
public sealed record HoldingsStageSummary(
    string StageId,
    string TenantId,
    string CompanyId,
    string ProfileId,
    int ProfileRevision,
    string SourceSystem,
    string SourceFileName,
    string? AccountId,
    DateOnly? AsOfDate,
    string StagedBy,
    DateTimeOffset StagedAtUtc,
    HoldingsStageStatus Status) : IExchangeStageHeader;

/// <summary>The identifying header of one retained activity stage. See <see cref="HoldingsStageSummary"/>.</summary>
public sealed record AccountActivityStageSummary(
    string StageId,
    string TenantId,
    string CompanyId,
    string ProfileId,
    int ProfileRevision,
    string SourceSystem,
    string SourceFileName,
    string? AccountId,
    DateOnly? FirstTradeDate,
    DateOnly? LastTradeDate,
    string StagedBy,
    DateTimeOffset StagedAtUtc,
    ActivityStageStatus Status) : IExchangeStageHeader;

/// <summary>
/// The most recently retained stages of one tenant and company, newest first.
/// <paramref name="Truncated"/> says older stages exist beyond the limit; <paramref name="Unreadable"/>
/// counts retained files whose header could not be read, so a damaged record is never silently absent.
/// </summary>
public sealed record HoldingsStageList(IReadOnlyList<HoldingsStageSummary> Stages, bool Truncated, int Unreadable);

/// <inheritdoc cref="HoldingsStageList"/>
public sealed record AccountActivityStageList(IReadOnlyList<AccountActivityStageSummary> Stages, bool Truncated, int Unreadable);

/// <summary>The latest revision of each saved mapping profile, with the built-in canonical profile first.</summary>
public sealed record AccountActivityProfileList(IReadOnlyList<AccountActivityProfileRecord> Profiles, int Unreadable);

public enum AccountActivityRetentionState
{
    /// <summary>The preview is still current and may be retained.</summary>
    Open,
    /// <summary>The preview is current but holds no new transaction or correction, so retaining it would append nothing.</summary>
    NothingToRetain,
    /// <summary>The stage has file-level blocking diagnostics.</summary>
    Blocked,
    /// <summary>The mapping profile or the account's register changed after the preview; restage the file.</summary>
    Outdated,
    /// <summary>This stage's observations are in the register; the receipt says what was appended.</summary>
    Retained
}

/// <summary>
/// Whether a retained preview has been appended to the account's activity register, read back from the
/// hash-chained register itself, so the answer survives a restart and does not depend on the caller
/// having kept the original receipt.
/// </summary>
public sealed record AccountActivityStageRetention(
    string StageId,
    AccountActivityRetentionState State,
    string Detail,
    int RegisterEntries,
    AccountActivityRetentionReceipt? Receipt);

internal interface IExchangeStageHeader
{
    string StageId { get; }
    string TenantId { get; }
    string CompanyId { get; }
    DateTimeOffset StagedAtUtc { get; }
}

internal static class ExchangeStageListing
{
    public const int DefaultLimit = 25;
    public const int MaxLimit = 100;

    /// <summary>
    /// Reads the headers of the newest stages in one scope directory. A stage file is written once, at
    /// staging, so its write time orders the listing without opening every retained file.
    /// </summary>
    public static async Task<(IReadOnlyList<T> Stages, bool Truncated, int Unreadable)> ReadAsync<T>(
        string directory, string tenantId, string companyId, int? limit, JsonTypeInfo<T> typeInfo, CancellationToken ct)
        where T : class, IExchangeStageHeader
    {
        var take = limit ?? DefaultLimit;
        if (take is < 1 or > MaxLimit)
            throw new ArgumentException($"The stage listing limit must be between 1 and {MaxLimit}.");
        if (!Directory.Exists(directory))
            return ([], false, 0);
        var files = new DirectoryInfo(directory).GetFiles("*.json")
            .OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal).ToArray();
        var stages = new List<T>();
        var unreadable = 0;
        foreach (var file in files.Take(take))
        {
            try
            {
                await using var stream = file.OpenRead();
                var header = await JsonSerializer.DeserializeAsync(stream, typeInfo, ct);
                if (header is null || header.TenantId != tenantId || header.CompanyId != companyId
                    || header.StageId != Path.GetFileNameWithoutExtension(file.Name))
                    unreadable++;
                else
                    stages.Add(header);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                unreadable++;
            }
        }
        return (stages.OrderByDescending(stage => stage.StagedAtUtc).ThenBy(stage => stage.StageId, StringComparer.Ordinal).ToArray(),
            files.Length > take, unreadable);
    }
}
