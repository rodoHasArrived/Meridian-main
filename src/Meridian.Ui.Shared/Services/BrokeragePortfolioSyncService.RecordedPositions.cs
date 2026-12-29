using System.Globalization;
using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    /// <summary>
    /// The positions a sync read together with <paramref name="balance"/>, from the snapshot retained on that
    /// UTC day, or null when none is retained. A snapshot with other cash or equity describes a different
    /// moment and is not used. An accepted read-only balance names its own read. No broker is contacted.
    /// </summary>
    internal async Task<RecordedPositions?> ReadRecordedPositionsAsync(
        Guid fundAccountId, AccountBalanceSnapshotDto balance, CancellationToken ct = default)
    {
        if (balance.AccountId == fundAccountId && ObservedBalanceSource.IsObserved(balance.Source))
        {
            return await ReadObservationAsync(fundAccountId, balance.ExternalReference, ct).ConfigureAwait(false) is { Portfolio: { } read } observed
                && ObservedBalanceSource.For(observed.ProviderId) == balance.Source
                && SameUnit(read.Balance.ReportedCurrency, balance.Currency)
                && read.Balance.ReportedCash == balance.CashBalance
                && read.Balance.ReportedEquity == balance.CashBalance + balance.SecuritiesMarketValue
                    // These readers fail rather than list only some positions; their completeness notes concern amounts.
                    ? new RecordedPositions([.. read.Positions.Select(position => Recorded(position, observed.ProviderId))], IsComplete: true, read.RetrievedAt)
                    : null;
        }

        if (balance.AccountId != fundAccountId || balance.ExternalReference is not { } externalAccountId
            || balance.Source?.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.OrdinalIgnoreCase) != true)
            return null;

        var providerId = balance.Source[BrokerageBalanceSourcePrefix.Length..].Split(':')[0];
        foreach (var (path, digest) in RetainedSnapshots(fundAccountId, providerId, externalAccountId, balance.AsOfDate))
        {
            ct.ThrowIfCancellationRequested();
            var raw = await ReadRetainedSnapshotAsync(path, digest, ct).ConfigureAwait(false);
            if (raw?.Portfolio is not { ComparisonOnly: false } portfolio
                || DateOnly.FromDateTime(raw.CapturedAt.UtcDateTime) != balance.AsOfDate
                || (digest is not null ? raw.PassportScope?.AccountId != fundAccountId.ToString("D") : raw.PassportScope is not null)
                || !SameProvider(raw.ProviderId, providerId)
                || raw.ExternalAccountId != externalAccountId
                || !SameUnit(portfolio.Balance.ReportedCurrency, balance.Currency)
                || portfolio.Balance.ReportedCash != balance.CashBalance
                || portfolio.Balance.ReportedEquity != balance.CashBalance + balance.SecuritiesMarketValue + (balance.AccruedInterest ?? 0m))
                continue;

            return new RecordedPositions(
                [.. portfolio.Positions.Select(position => Recorded(position, providerId))],
                portfolio.IsComplete, raw.CapturedAt);
        }

        return null;
    }

    private static RecordedPosition Recorded(BrokeragePositionSnapshotDto position, string providerId)
        => new(position.Symbol, position.Quantity)
        {
            PositionId = position.PositionId,
            Name = position.Description,
            AssetClass = CatalogAssetClass(providerId, position.AssetClass),
            Currency = position.Currency,
            MarketValue = position.ReportedMarketValue,
            UnrealizedGain = position.ReportedUnrealizedPnl
        };

    // Newest first, so the snapshot nearest the end of the day is tried first.
    private IEnumerable<(string Path, string? Digest)> RetainedSnapshots(
        Guid fundAccountId, string providerId, string externalAccountId, DateOnly day)
    {
        var start = day.ToDateTime(TimeOnly.MinValue).Ticks;
        var scoped = Path.Combine(_options.RootDirectory, "raw", "scoped", fundAccountId.ToString("N"));
        if (Directory.Exists(scoped))
        {
            foreach (var path in Directory.EnumerateFiles(scoped, "*.json").OrderDescending(StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(path).Split('-');
                if (name.Length == 2 && Sha256Digest.IsCanonical(name[1])
                    && long.TryParse(name[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                    && ticks >= start && ticks - start < TimeSpan.TicksPerDay)
                    yield return (path, name[1]);
            }
        }

        // A sync outside a tenant scope keeps its snapshot by provider and account number instead.
        var unscoped = Path.Combine(_options.RootDirectory, "raw", SanitizePathSegment(providerId), SanitizePathSegment(externalAccountId));
        if (!Directory.Exists(unscoped))
            yield break;
        foreach (var path in Directory.EnumerateFiles(unscoped, $"{day:yyyyMMdd}T*.json").OrderDescending(StringComparer.Ordinal))
            yield return (path, null);
    }

    private static async Task<BrokerageRawSyncSnapshot?> ReadRetainedSnapshotAsync(string path, string? digest, CancellationToken ct)
    {
        try
        {
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return digest is null || Sha256Digest.FixedEquals(digest, Sha256Digest.ComputeUtf8(json))
                ? JsonSerializer.Deserialize<BrokerageRawSyncSnapshot>(json, JsonOptions) : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or JsonException)
        {
            return null;
        }
    }
}
