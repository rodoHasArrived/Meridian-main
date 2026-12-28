using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Live;

/// <summary>The run's own journal, and the book a restarted run continues from it.</summary>
internal sealed partial class LiveStrategyRunSession
{
    /// <summary>
    /// Opens the run's double-entry journal, continuing the retained one when the run has been
    /// active before. A run that owns a paper session uses that session's durable journal instead.
    /// </summary>
    private async Task OpenRunJournalAsync(CancellationToken ct)
    {
        var recovering = _recovering || _run.TerminalStatus == StrategyRunStatus.Paused;
        // The latest event alone forgets an earlier activation once a restart has been deferred.
        _resumesRun = recovering || _run.LastActivationId is not null;
        if (_paperOrders is not null)
            return;

        _journal = await LiveRunJournal.OpenAsync(
            _ledgerJournals, _run.RunId, _run.StrategyId,
            _run.FundAccountId?.ToString("D") ?? BacktestDefaults.DefaultBrokerageAccountId,
            recovering, _budget, ct).ConfigureAwait(false);
        _context.AttachRunLedger(_journal.Ledger);
        // A run last active before activations were named still has its journal to show for it.
        _resumesRun |= _journal.Ledger.JournalEntryCount > 0;
        if (_resumesRun && _book is not null && _context.RunBook is null)
            await ContinueRunBookAsync(_journal, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Values a restarted run with what it already holds, when its journal and observations prove
    /// what that is. Only the run's figures change: its strategy keeps the shared portfolio view, and
    /// no order check reads this book. Otherwise the figures start at this activation, and the
    /// observations say why.
    /// </summary>
    private async Task ContinueRunBookAsync(LiveRunJournal journal, CancellationToken ct)
    {
        LiveRunContinuation? continuation = null;
        try
        {
            (continuation, _runBookGap) = _observations is null
                ? (null, "this host retains no observations of its earlier activations.")
                : LiveRunContinuation.Read(
                    journal,
                    await _observations.LoadAsync(_run.RunId, ct).ConfigureAwait(false),
                    _run.LastActivationId,
                    stoppedInOrder: _run.LastLifecycleEvent is not (StrategyRunLifecycleEventType.Activated or
                        StrategyRunLifecycleEventType.Recovered or StrategyRunLifecycleEventType.Resumed),
                    BacktestDefaults.DefaultBrokerageAccountId,
                    _context.Gateway.BrokerName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Run {RunId} could not read what it held before this activation.", _run.RunId);
            _runBookGap = "its earlier activations could not be read.";
        }

        if (continuation is null)
        {
            _logger.LogWarning(
                "Run {RunId} was active before and its own book is not continued: {Reason} Its result starts at this activation.",
                _run.RunId, _runBookGap);
            return;
        }

        _book = continuation.Book;
        _metrics = LiveRunMetricsTracker.Continue(continuation, _activatedAt);
        _continuesRunBook = journal.MetricsCoverWholeRun = true;
    }

    /// <summary>
    /// Makes journaled fills durable. Not cancellable: the broker's fill has already happened. A
    /// failure fails the run, and the entries stay queued so finalization retries them.
    /// </summary>
    private Task FlushRunJournalAsync() => _journal?.FlushAsync() ?? Task.CompletedTask;
}
