using System.Globalization;
using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Archival;
using Meridian.Ui.Shared.Serialization;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <remarks>
/// Margin loan history: one JSON line for each new account report, in one file per link and UTC month.
/// It indexes figures the raw sync snapshots already hold. Lines are only added, never rewritten.
/// Concurrency posture: a per-link cross-process file lock covers the chronological check across
/// UTC months and the atomic append. Readers see a complete file before or after replacement.
/// </remarks>
public sealed partial class BrokeragePortfolioSyncService
{
    /// <summary>
    /// The loan each visible linked account reported on each recorded day from <paramref name="from"/> to
    /// <paramref name="to"/>. Read from retained records for the current link; no broker is contacted.
    /// </summary>
    public async Task<MarginLoanHistoryDto> GetMarginLoanHistoryAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        DateOnly from,
        DateOnly to,
        DateTimeOffset generatedAt,
        CancellationToken ct = default)
    {
        if (from > to)
            throw new ArgumentException("The first date must not be after the last date.", nameof(from));

        var states = await GetReportedAccountStatesAsync(authorizeFundAccounts, ct).ConfigureAwait(false);
        var sources = new List<MarginLoanHistorySource>(states.Count);
        foreach (var state in states)
            sources.Add(await ReadMarginLoanHistoryAsync(state, from, to, ct).ConfigureAwait(false));
        return MarginLoanHistory.Build(sources, from, to, generatedAt);
    }

    /// <summary>
    /// Records the loan figure of the account report this sync read. A failure to write is logged and
    /// never fails the sync or changes the projection.
    /// </summary>
    private async Task AppendMarginLoanObservationAsync(BrokerReportedAccountStateDto? state, string rawPath, CancellationToken ct)
    {
        if (state?.ReportedAt is not { } reportedAt || BrokerObservationFreshness.IsFutureDated(reportedAt, state.SyncedAt))
            return;

        try
        {
            var directory = BuildMarginLoanHistoryDirectory(state);
            await using var lease = await CrossProcessFileLock.AcquireAsync(
                Path.Combine(directory, ".append.lock"), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            var month = MonthFileName(MarginLoanHistory.UtcDate(reportedAt));
            // A late report can predate the first observation in the next file. Only a valid
            // observation for this link counts, so an empty or damaged file cannot block a write.
            foreach (var later in Directory.EnumerateFiles(directory, "*.jsonl"))
            {
                ct.ThrowIfCancellationRequested();
                if (string.CompareOrdinal(Path.GetFileName(later), month) <= 0)
                    continue;
                var text = await File.ReadAllTextAsync(later, ct).ConfigureAwait(false);
                if (ParseMarginLoanLines(text, state, later).Lines.Count > 0)
                    return;
            }

            var path = Path.Combine(directory, month);
            var existing = File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : string.Empty;
            var (recorded, _) = ParseMarginLoanLines(existing, state, path);
            if (recorded.Any(line => line.ReportedAt >= reportedAt))
                return;

            var json = JsonSerializer.Serialize(new MarginLoanObservation(
                state.FundAccountId, state.ProviderId, state.ExternalAccountId, state.ConnectionId, state.Environment, state.LinkId,
                reportedAt, state.SyncedAt, state.Currency, state.MarginDebit, state.Cash, state.SettledCash, state.ShortMarketValue,
                state.IsComplete, Path.GetRelativePath(_options.RootDirectory, rawPath).Replace('\\', '/')),
                MarginLoanHistoryJsonContext.Default.MarginLoanObservation);
            // A damaged last line may have no line ending. Without one, the new record would join it.
            string[] lines = existing.Length > 0 && existing[^1] != '\n' ? [string.Empty, json] : [json];
            await AtomicFileWriter.AppendLinesAsync(path, lines, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            _logger.LogWarning(
                "Margin loan history could not be updated; the sync projection is unaffected. Failure type {FailureType}",
                ex.GetType().Name);
        }
    }

    private async Task<MarginLoanHistorySource> ReadMarginLoanHistoryAsync(
        BrokerReportedAccountStateDto account, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var observations = new List<MarginLoanObservation>();
        var readable = true;
        var unreadableLines = 0;
        var earlier = false;
        var directory = BuildMarginLoanHistoryDirectory(account);
        try
        {
            var files = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.jsonl") : [];
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                // Month names sort as text. Files outside the requested dates are not opened.
                var name = Path.GetFileName(path);
                if (string.CompareOrdinal(name, MonthFileName(from)) < 0)
                {
                    earlier = true;
                    continue;
                }
                if (string.CompareOrdinal(name, MonthFileName(to)) > 0)
                    continue;

                try
                {
                    var (lines, unreadable) = ParseMarginLoanLines(
                        await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), account, path);
                    observations.AddRange(lines);
                    unreadableLines += unreadable;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    readable = false;
                    LogMarginLoanReadFailure(ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            readable = false;
            LogMarginLoanReadFailure(ex);
        }

        return new MarginLoanHistorySource(account, observations,
            earlier || observations.Any(line => MarginLoanHistory.UtcDate(line.ReportedAt) < from),
            readable && unreadableLines == 0, unreadableLines);
    }

    private void LogMarginLoanReadFailure(Exception ex)
        => _logger.LogWarning("Margin loan history could not be read. Failure type {FailureType}", ex.GetType().Name);

    // A line that does not parse, names another link or sits in another month's file is not used.
    private static (List<MarginLoanObservation> Lines, int Unreadable) ParseMarginLoanLines(
        string text, BrokerReportedAccountStateDto account, string path)
    {
        var lines = new List<MarginLoanObservation>();
        var unreadable = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            MarginLoanObservation? parsed = null;
            try
            {
                parsed = JsonSerializer.Deserialize(line, MarginLoanHistoryJsonContext.Default.MarginLoanObservation);
            }
            catch (JsonException)
            {
                // Counted below. The line stays in the file.
            }

            if (parsed is not null && MarginLoanLineIsFor(parsed, account)
                && MonthFileName(MarginLoanHistory.UtcDate(parsed.ReportedAt)) == Path.GetFileName(path))
                lines.Add(parsed);
            else
                unreadable++;
        }
        return (lines, unreadable);
    }

    private static bool MarginLoanLineIsFor(MarginLoanObservation line, BrokerReportedAccountStateDto account)
        => line.FundAccountId == account.FundAccountId
            && SameProvider(line.ProviderId, account.ProviderId)
            && line.ExternalAccountId == account.ExternalAccountId
            && line.ConnectionId == account.ConnectionId
            && line.LinkId == account.LinkId
            && string.Equals(line.Environment?.Trim(), account.Environment?.Trim(), StringComparison.Ordinal);

    private string BuildMarginLoanHistoryDirectory(BrokerReportedAccountStateDto account)
        => Path.Combine(_options.RootDirectory, "margin-loan-history", account.FundAccountId.ToString("N"), AccountLinkKey(account));

    private static string MonthFileName(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".jsonl";
}
