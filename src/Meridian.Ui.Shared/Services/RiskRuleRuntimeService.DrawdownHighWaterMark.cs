using System.Globalization;
using System.Text.Json;
using Meridian.Execution.Models;
using Meridian.Execution.Services;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Drawdown high-water mark for the enforced drawdown guardrail: the persisted peak the
/// guardrail measures from, its fail-closed hydration, and the audited operator reset.
/// </summary>
public sealed partial class RiskRuleRuntimeService
{
    // Drawdown high-water mark, held as the peak cumulative P&L (not peak equity) so deposits
    // and withdrawals move the capital baseline without moving the peak. Never below zero: the
    // starting capital is always a peak, so drawdown from peak is never smaller than the loss
    // since inception. Persisted beside the threshold snapshot so a restart cannot forget it.
    private decimal _peakCumulativePnl;
    private decimal? _highWaterMarkBaseline;
    private DateTimeOffset? _highWaterMarkObservedAt;
    private bool _highWaterMarkNotDurable;

    // Serializes high-water-mark file writes. Each writer re-reads the live peak inside this
    // lock, so a slower writer can never persist an older (lower) peak over a newer one, and a
    // reset cannot be overwritten by an observation that read the peak before it.
    private readonly Lock _highWaterMarkWriteGate = new();

    /// <summary>Relative capital-baseline move beyond which the dashboard warns the peak may belong to a previous book.</summary>
    private const decimal BaselineChangeWarningFraction = 0.005m;

    /// <summary>
    /// Persisted drawdown high-water mark, stored beside the threshold snapshot and named after
    /// it (<c>risk-rules.json</c> → <c>risk-rules.drawdown-hwm.json</c>) so two snapshots sharing a
    /// directory never share a peak. Kept in its own file because it moves with the book, not
    /// with operator configuration.
    /// </summary>
    private string HighWaterMarkPath
    {
        get
        {
            var fullPath = Path.GetFullPath(_options.SnapshotPath);
            return Path.Combine(
                Path.GetDirectoryName(fullPath) ?? ".",
                Path.GetFileNameWithoutExtension(fullPath) + ".drawdown-hwm.json");
        }
    }

    /// <summary>
    /// Peak cumulative P&amp;L the drawdown guardrail measures from. Zero until the book has
    /// been observed above its starting capital.
    /// </summary>
    public decimal DrawdownPeakCumulativePnl { get { lock (_gate) { return _peakCumulativePnl; } } }

    /// <summary>
    /// Raises the persisted high-water mark when the book's cumulative P&amp;L exceeds it and
    /// returns the peak to measure from. A failed write keeps the higher in-memory peak — the
    /// stricter reading — and is reported on the dashboard instead of rejecting the order.
    /// </summary>
    private decimal ObserveHighWaterMark(decimal portfolioValue, decimal totalPnl)
    {
        var baseline = portfolioValue - totalPnl;
        bool raised = false;
        decimal peak;
        lock (_gate)
        {
            if (totalPnl > _peakCumulativePnl && baseline > 0m)
            {
                _peakCumulativePnl = totalPnl;
                _highWaterMarkBaseline = baseline;
                _highWaterMarkObservedAt = DateTimeOffset.UtcNow;
                raised = true;
            }
            else if (_highWaterMarkBaseline is null && baseline > 0m)
            {
                _highWaterMarkBaseline = baseline;
            }

            peak = _peakCumulativePnl;
        }

        if (raised)
        {
            PersistHighWaterMark();
        }

        return peak;
    }

    /// <summary>
    /// Writes the live high-water mark. Reads the state inside the write gate so the file
    /// always ends up holding the latest peak, whichever observation wrote last.
    /// </summary>
    private void PersistHighWaterMark()
    {
        lock (_highWaterMarkWriteGate)
        {
            DrawdownHighWaterMarkSnapshot snapshot;
            lock (_gate)
            {
                snapshot = new DrawdownHighWaterMarkSnapshot(
                    PeakCumulativePnl: _peakCumulativePnl,
                    Baseline: _highWaterMarkBaseline ?? 0m,
                    ObservedAt: _highWaterMarkObservedAt ?? DateTimeOffset.UtcNow);
            }

            try
            {
                var payload = JsonSerializer.Serialize(snapshot, RiskRuleRuntimeSnapshotJsonContext.Default.DrawdownHighWaterMarkSnapshot);
                AtomicFileWriter.Write(HighWaterMarkPath, payload);
                lock (_gate)
                {
                    _highWaterMarkNotDurable = false;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                lock (_gate)
                {
                    _highWaterMarkNotDurable = true;
                }

                _logger.LogError(
                    exception,
                    "Drawdown high-water mark {PeakCumulativePnl} could not be persisted to {HighWaterMarkPath}; enforcing it in memory only.",
                    snapshot.PeakCumulativePnl,
                    HighWaterMarkPath);
            }
        }
    }

    /// <summary>
    /// Operator reset of the drawdown high-water mark, for a book that has genuinely been reset
    /// or recapitalised. The new peak is the current cumulative P&amp;L floored at zero, so a
    /// reset can never hide a loss on starting capital. Persisted before it is published, and
    /// recorded in the execution audit trail when one is available.
    /// </summary>
    private async Task ResetHighWaterMarkAsync(string actor, string reason, CancellationToken ct)
    {
        var portfolio = Resolve<IPortfolioState>()
            ?? throw new InvalidOperationException("Portfolio state is unavailable; the drawdown high-water mark cannot be reset.");
        var totalPnl = portfolio.RealisedPnl + portfolio.UnrealisedPnl;
        var baseline = portfolio.PortfolioValue - totalPnl;
        var now = DateTimeOffset.UtcNow;

        ct.ThrowIfCancellationRequested();
        var newPeak = Math.Max(0m, totalPnl);
        decimal previousPeak;
        var snapshot = new DrawdownHighWaterMarkSnapshot(
            PeakCumulativePnl: newPeak,
            Baseline: baseline,
            ObservedAt: now,
            ResetAt: now,
            ResetBy: actor,
            ResetReason: reason);
        var payload = JsonSerializer.Serialize(snapshot, RiskRuleRuntimeSnapshotJsonContext.Default.DrawdownHighWaterMarkSnapshot);

        // Persist-then-publish under the same gate observations write through, so the reset is
        // durable before enforcement uses it and no in-flight observation can overwrite it.
        lock (_highWaterMarkWriteGate)
        {
            AtomicFileWriter.Write(HighWaterMarkPath, payload, ct);
            lock (_gate)
            {
                previousPeak = _peakCumulativePnl;
                _peakCumulativePnl = newPeak;
                _highWaterMarkBaseline = baseline > 0m ? baseline : null;
                _highWaterMarkObservedAt = now;
                _highWaterMarkNotDurable = false;
            }
        }

        _logger.LogWarning(
            "Drawdown high-water mark reset by {Actor} from {PreviousPeak} to {NewPeak}: {Reason}",
            actor,
            previousPeak,
            newPeak,
            reason);

        var auditTrail = Resolve<ExecutionAuditTrailService>();
        if (auditTrail is not null)
        {
            await auditTrail.RecordAsync(new ExecutionAuditEntry(
                AuditId: Guid.NewGuid().ToString("N"),
                Category: "RiskControl",
                Action: "DrawdownHighWaterMarkReset",
                Outcome: "Applied",
                OccurredAt: now,
                Actor: actor,
                Message: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Drawdown high-water mark reset from {previousPeak:F2} to {newPeak:F2} cumulative P&L."),
                Reason: reason,
                Scope: "DrawdownCircuitBreaker"), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Hydrates the persisted high-water mark. A missing file means no peak has been recorded.
    /// A file that exists but cannot be trusted fails closed, as the threshold snapshot does:
    /// silently starting from zero would let a book deep in drawdown from its peak trade again.
    /// </summary>
    private void LoadHighWaterMark()
    {
        var path = HighWaterMarkPath;
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var snapshot = JsonSerializer.Deserialize(File.ReadAllText(path), RiskRuleRuntimeSnapshotJsonContext.Default.DrawdownHighWaterMarkSnapshot)
                ?? throw new InvalidOperationException("The drawdown high-water mark file contains no state.");
            if (snapshot.PeakCumulativePnl < 0m)
            {
                throw new InvalidOperationException("The drawdown high-water mark file carries a negative peak.");
            }

            lock (_gate)
            {
                _peakCumulativePnl = snapshot.PeakCumulativePnl;
                _highWaterMarkBaseline = snapshot.Baseline > 0m ? snapshot.Baseline : null;
                _highWaterMarkObservedAt = snapshot.ObservedAt;
            }
        }
        catch (Exception exception)
        {
            _logger.LogCritical(
                exception,
                "Drawdown high-water mark at {HighWaterMarkPath} could not be read; refusing to start with an unknown drawdown peak.",
                path);
            throw new InvalidOperationException(
                $"The drawdown high-water mark at '{path}' exists but could not be read. " +
                "Refusing to continue with an unknown drawdown peak; restore or remove the file.",
                exception);
        }
    }
}

/// <summary>
/// Persisted drawdown high-water mark: the peak cumulative P&amp;L the guardrail measures from,
/// the capital baseline it was observed on, and the last operator reset, if any.
/// </summary>
public sealed record DrawdownHighWaterMarkSnapshot(
    decimal PeakCumulativePnl,
    decimal Baseline,
    DateTimeOffset ObservedAt,
    DateTimeOffset? ResetAt = null,
    string? ResetBy = null,
    string? ResetReason = null);
