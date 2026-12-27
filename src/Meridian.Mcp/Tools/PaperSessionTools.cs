namespace Meridian.Mcp.Tools;

/// <summary>
/// Read-only paper-session investigation: which paper trading sessions the operator can see, and
/// what the session's fills cost (transaction cost analysis over the retained fill tape). Every tool
/// is a GET through the operator's own workstation session, the same reads the Trading workspace's
/// paper-session panel makes, so the API's permissions and per-session scope decide what is visible.
/// No tool creates, closes, restores, replays, trades or posts financing.
/// </summary>
[McpServerToolType]
public sealed class PaperSessionTools(LedgerApiClient api)
{
    internal const string SessionsRoute = "api/execution/sessions";
    internal const string SessionTcaRoute = "api/execution/sessions/{sessionId}/tca";

    [McpServerTool(Name = "list_paper_sessions")]
    [Description("List the paper trading sessions visible to the operator: each session's identifier, strategy, initial cash, creation and close time and whether it is active. Use it to find the session identifier get_paper_session_tca takes. Paper sessions are simulated execution, not brokerage evidence. Requires ViewTrades. Reading it changes nothing.")]
    public Task<string> ListPaperSessionsAsync(CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Paper sessions", SessionsRoute, null, null, ct);

    [McpServerTool(Name = "get_paper_session_tca")]
    [Description("Read the transaction cost analysis of one paper session's retained fill tape: total commissions and buy, sell and total notional; the commission rate in basis points; commissionCoverage, which counts the fills that reported a commission amount (including zero) and the rate over those fills only; the same figures by symbol with volume-weighted average buy and sell prices; fills whose commission rate is more than three times the session median (outliers); and execution quality (orders with a limit price, notional-weighted limit-price improvement in basis points where positive means better than the limit, median seconds from order creation to fill, and how many fills each statistic used). costSummary.commissionRateBps divides by all fills' notional, so when commissionCoverage.reportedFills is below totalFills prefer commissionCoverage.reportedRateBps and say how many fills lacked a commission. Notional is quantity times price times contract multiplier, or clean principal for percentage-of-par quotes, in the session's own currency. generatedAtUtc is when the report was computed, not when trading happened. A zero-valued report means no usable fills. This is commission and limit-price analysis only: there is no arrival-price, VWAP-benchmark or market-impact measure. Requires ViewTrades. Reading it changes nothing.")]
    public Task<string> GetPaperSessionTcaAsync(
        [Description("Paper session identifier from list_paper_sessions")] string sessionId,
        CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Paper session transaction cost analysis", SessionTcaRoute,
            new Dictionary<string, string> { ["sessionId"] = RequireSessionId(sessionId) }, null, ct);

    private static string RequireSessionId(string sessionId)
    {
        LedgerApiClient.ValidateSegment(sessionId, nameof(sessionId));
        if (sessionId.Any(char.IsControl))
            throw new ArgumentException("A session identifier must not contain control characters.", nameof(sessionId));
        return sessionId.Trim();
    }
}
