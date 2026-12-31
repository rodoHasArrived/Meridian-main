#if IBAPI
using System.Collections.Concurrent;
using IBApi;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

public sealed partial class EnhancedIBConnectionManager
{
    internal sealed record ScheduleResponse(string Start, string End, string TimeZone, HistoricalSession[] Sessions);
    internal sealed record HistoryResponse(int RequestId, List<Bar> Bars, ScheduleResponse? Schedule = null);

    private sealed class PendingHistory(bool schedule)
        : TaskCompletionSource<HistoryResponse>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal bool Schedule { get; } = schedule;
        internal List<Bar> Bars { get; } = [];
    }

    private int _nextHistoricalReqId = 40_000;
    private readonly ConcurrentDictionary<int, PendingHistory> _historicalDataRequests = new();

    // -----------------------
    // Historical data requests
    // -----------------------

    /// <summary>
    /// Request historical bars for a symbol.
    /// Requires active Level 1 streaming subscription for US equities.
    /// </summary>
    /// <param name="cfg">Symbol configuration.</param>
    /// <param name="endDateTime">End date/time (empty string = now).</param>
    /// <param name="durationStr">Duration (e.g., "1 D", "1 W", "1 M").</param>
    /// <param name="barSizeSetting">Bar size (e.g., "1 min", "1 hour", "1 day").</param>
    /// <param name="whatToShow">Data type (TRADES, MIDPOINT, BID, ASK, etc.).</param>
    /// <param name="useRTH">True = Regular Trading Hours only.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of historical bars.</returns>
    public async Task<List<IBApi.Bar>> RequestHistoricalDataAsync(
        SymbolConfig cfg,
        string endDateTime,
        string durationStr,
        string barSizeSetting,
        string whatToShow,
        bool useRTH = true,
        CancellationToken ct = default)
    {
        if (string.Equals(whatToShow.Trim(), IBWhatToShow.Schedule, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Use typed historical schedule acquisition for SCHEDULE.");
        var response = await RequestHistoryAsync(cfg, endDateTime, durationStr, barSizeSetting, whatToShow,
            useRTH, 0, null, ct).ConfigureAwait(false);
        return response.Bars;
    }

    internal async Task<HistoryResponse> RequestHistoryAsync(SymbolConfig cfg, string endDateTime,
        string durationStr, string barSizeSetting, string whatToShow, bool useRTH, int headroomPercent,
        HistoricalBackfillRequestScope? observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ct.ThrowIfCancellationRequested();
        var connection = _cts;
        if (connection is null || !IsConnected)
            throw new InvalidOperationException("Not connected to IB Gateway/TWS");

        CancellationToken connectionToken;
        try
        {
            connectionToken = connection.Token;
        }
        catch (ObjectDisposedException ex)
        {
            throw new OperationCanceledException("IBKR disconnected during historical admission.", ex);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, connectionToken);
        var contract = ContractFactory.Create(cfg);
        var request = HistoricalRequestKey(contract, endDateTime, durationStr, barSizeSetting, whatToShow, useRTH);
        return await HistoricalAdmission.RunAsync(request, headroomPercent,
            observation is null ? null : delay => observation.Throttled("ibkr", "quota-admission", delay),
            () => SendHistoryAsync(contract, endDateTime, durationStr, barSizeSetting, whatToShow,
                useRTH, observation, lifetime.Token), lifetime.Token).ConfigureAwait(false);
    }

    // Key the resolved wire contract, including preferreds and derivative terms.
    internal static string HistoricalContractIdentity(Contract contract) =>
        contract.ConId > 0
            ? FormattableString.Invariant($"id:{contract.ConId}")
            : FormattableString.Invariant($"{contract.SecType}|{contract.Currency}|{contract.Symbol}|{contract.LocalSymbol}|{contract.PrimaryExch}|{contract.TradingClass}|{contract.LastTradeDateOrContractMonth}|{contract.Strike:R}|{contract.Right}|{contract.Multiplier}");

    private static IBHistoricalRequest HistoricalRequestKey(Contract contract, string end, string duration,
        string size, string measurement, bool regularHours)
    {
        var identity = HistoricalContractIdentity(contract);
        var normalizedSize = size.Trim().ToLowerInvariant();
        return new IBHistoricalRequest(identity.ToUpperInvariant(), contract.Exchange.Trim().ToUpperInvariant(),
            measurement.Trim().ToUpperInvariant(), normalizedSize == "1 sec" ? IBBarSizes.Secs1 : normalizedSize, end.Trim(),
            duration.Trim().ToUpperInvariant(), regularHours);
    }

    private async Task<HistoryResponse> SendHistoryAsync(Contract contract, string endDateTime,
        string durationStr, string barSizeSetting, string whatToShow, bool useRTH,
        HistoricalBackfillRequestScope? observation, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextHistoricalReqId);

        var tcs = new PendingHistory(whatToShow == IBWhatToShow.Schedule);
        _historicalDataRequests[id] = tcs;

        try
        {
            ct.ThrowIfCancellationRequested();
            observation?.RequestStarted("ibkr");
            ct.ThrowIfCancellationRequested();
            _clientSocket.reqHistoricalData(
                id,
                contract,
                endDateTime,
                durationStr,
                barSizeSetting,
                whatToShow,
                useRTH ? 1 : 0,
                // formatDate 2 = epoch seconds for intraday bars (daily bars stay "yyyyMMdd").
                // Format 1 returns intraday times in the TWS login time zone, which the parser
                // cannot know and used to read as UTC.
                tcs.Schedule ? 1 : 2,
                false, // keepUpToDate
                null); // chartOptions

            // Register after dispatch so cancellation cannot reach the socket
            // before its request. Register invokes immediately if already cancelled.
            await using var registration = ct.Register(() =>
            {
                if (_historicalDataRequests.TryRemove(id, out var t))
                {
                    t.TrySetCanceled(ct);
                    _clientSocket.cancelHistoricalData(id);
                }
            });

            var response = await tcs.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return response;
        }
        catch
        {
            _historicalDataRequests.TryRemove(id, out _);
            throw;
        }
    }

    public void historicalData(int reqId, Bar bar)
    {
        RecordMessageReceived();
        if (!_historicalDataRequests.TryGetValue(reqId, out var pending))
            return;
        if (pending.Schedule)
        {
            if (_historicalDataRequests.TryRemove(reqId, out var wrong))
                wrong.TrySetException(new InvalidDataException("Received bars for a schedule request."));
            return;
        }
        pending.Bars.Add(bar);
    }

    public void histoicalData(int reqId, Bar bar) => historicalData(reqId, bar);

    public void historicalDataEnd(int reqId, string start, string end)
    {
        RecordMessageReceived();
        if (!_historicalDataRequests.TryRemove(reqId, out var pending))
            return;
        if (pending.Schedule)
            pending.TrySetException(new InvalidDataException("Expected a historical schedule callback."));
        else
            pending.TrySetResult(new HistoryResponse(reqId, pending.Bars));
    }

    public void historicalSchedule(int reqId, string startDateTime, string endDateTime, string timeZone,
        HistoricalSession[] sessions)
    {
        RecordMessageReceived();
        if (!_historicalDataRequests.TryRemove(reqId, out var pending))
            return;
        if (!pending.Schedule || sessions is null)
            pending.TrySetException(new InvalidDataException("Invalid or unexpected historical schedule callback."));
        else
            pending.TrySetResult(new HistoryResponse(reqId, [], new(startDateTime, endDateTime, timeZone, sessions)));
    }
}
#endif
