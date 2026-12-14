using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Append-only, effective-dated history of fund-account brokerage links. Each link or relink writes an
/// immutable record under <c>links/{fundAccountId:N}/history/</c>; the existing <c>links/{id:N}.json</c>
/// file stays the current-link pointer that sync, status and carry-forward read.
/// </summary>
public sealed partial class BrokeragePortfolioSyncService
{
    /// <summary>Returns every link the fund account has had, oldest first, with derived effective-to dates.</summary>
    public async Task<BrokerageAccountLinkHistoryDto?> GetLinkHistoryAsync(Guid fundAccountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false) is null)
            return null;

        var records = await EnsureLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
        var periods = records.Select((record, index) => new BrokerageAccountLinkPeriodDto(
            record,
            index + 1 < records.Count ? records[index + 1].EffectiveFrom : null,
            index + 1 == records.Count)).ToArray();
        return new BrokerageAccountLinkHistoryDto(fundAccountId, periods);
    }

    private async Task AppendLinkRecordAsync(WorkstationBrokerageAccountLinkDto link, CancellationToken ct)
    {
        var history = await EnsureLinkHistoryAsync(link.FundAccountId, ct).ConfigureAwait(false);
        var record = new BrokerageAccountLinkRecordDto(
            LinkId: link.LinkId!.Value,
            SchemaVersion: BrokerageAccountLinkRecordDto.CurrentSchemaVersion,
            FundAccountId: link.FundAccountId,
            ProviderId: link.ProviderId,
            ExternalAccountId: link.ExternalAccountId,
            ConnectionId: link.ConnectionId,
            DisplayName: link.DisplayName,
            AccountKind: link.AccountKind,
            EffectiveFrom: link.LinkedAt,
            LinkedBy: link.LinkedBy,
            SupersedesLinkId: history.Count == 0 ? null : history[^1].LinkId)
        { Environment = link.Environment };
        await WriteLinkRecordAsync(record, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the history, first seeding it once from a legacy current-link pointer written before
    /// history existed. The seeded record has a deterministic identity, so concurrent or repeated
    /// seeding writes the same file and never duplicates it.
    /// </summary>
    private async Task<IReadOnlyList<BrokerageAccountLinkRecordDto>> EnsureLinkHistoryAsync(Guid fundAccountId, CancellationToken ct)
    {
        var records = await LoadLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
        if (records.Count > 0)
            return records;

        var legacy = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false);
        if (legacy is null)
            return records;

        await WriteLinkRecordAsync(new BrokerageAccountLinkRecordDto(
            LinkId: LegacyLinkId(legacy),
            SchemaVersion: BrokerageAccountLinkRecordDto.CurrentSchemaVersion,
            FundAccountId: fundAccountId,
            ProviderId: legacy.ProviderId,
            ExternalAccountId: legacy.ExternalAccountId,
            ConnectionId: legacy.ConnectionId,
            DisplayName: legacy.DisplayName,
            AccountKind: legacy.AccountKind,
            EffectiveFrom: legacy.LinkedAt,
            LinkedBy: legacy.LinkedBy,
            SupersedesLinkId: null), ct).ConfigureAwait(false);
        return await LoadLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<BrokerageAccountLinkRecordDto>> LoadLinkHistoryAsync(Guid fundAccountId, CancellationToken ct)
    {
        var directory = BuildLinkHistoryDirectory(fundAccountId);
        if (!Directory.Exists(directory))
            return [];

        var records = new List<BrokerageAccountLinkRecordDto>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
        {
            await using var stream = File.OpenRead(path);
            var record = await JsonSerializer.DeserializeAsync<BrokerageAccountLinkRecordDto>(stream, JsonOptions, ct).ConfigureAwait(false);
            if (record is null || record.FundAccountId != fundAccountId)
                throw new InvalidDataException("A brokerage link history record is unreadable or belongs to another fund account.");
            records.Add(record);
        }

        // Records made at the same instant keep their supersession order.
        var depth = new Dictionary<Guid, int>();
        var byId = records.ToDictionary(record => record.LinkId);
        int Depth(BrokerageAccountLinkRecordDto record)
        {
            if (depth.TryGetValue(record.LinkId, out var known))
                return known;
            depth[record.LinkId] = 0;
            var value = record.SupersedesLinkId is { } previous && byId.TryGetValue(previous, out var parent) ? Depth(parent) + 1 : 0;
            return depth[record.LinkId] = value;
        }

        return records.OrderBy(record => record.EffectiveFrom).ThenBy(Depth).ThenBy(record => record.LinkId).ToArray();
    }

    /// <summary>Writes a record exactly once: it is staged, then moved into place without overwriting.</summary>
    private async Task WriteLinkRecordAsync(BrokerageAccountLinkRecordDto record, CancellationToken ct)
    {
        var directory = BuildLinkHistoryDirectory(record.FundAccountId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{record.EffectiveFrom.UtcDateTime:yyyyMMddHHmmssfffffff}-{record.LinkId:N}.json");
        if (File.Exists(path))
            return;

        var staging = Path.Combine(directory, $".{record.LinkId:N}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, record, JsonOptions, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(staging, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another writer recorded the same record first; records are immutable.
            }
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }

    private static Guid LegacyLinkId(WorkstationBrokerageAccountLinkDto legacy)
    {
        var identity = $"{legacy.FundAccountId:N}\n{legacy.ProviderId}\n{legacy.ExternalAccountId}\n{legacy.LinkedAt.UtcTicks}";
        return new Guid(Sha256Digest.ComputeBytesUtf8(identity).AsSpan(0, 16));
    }

    private string BuildLinkHistoryDirectory(Guid fundAccountId)
        => Path.Combine(_options.RootDirectory, "links", $"{fundAccountId:N}", "history");
}
