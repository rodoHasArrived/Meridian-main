using Meridian.Execution.Sdk;

namespace Meridian.Execution.PaperMatching;

/// <summary>Runs a caller-supplied replay twice. Supply the same inputs and fresh strategy state on each call.</summary>
public static class PaperReplayLab
{
    public static PaperReplayComparison Compare(string scenario, decimal mark, PaperReplayRules rules,
        Action<PaperReplaySession> replay)
    {
        ArgumentNullException.ThrowIfNull(replay);
        PaperReplayResult Run(PaperReplayRules profile)
        {
            var session = new PaperReplaySession(profile);
            replay(session);
            return session.Snapshot(mark);
        }

        return new(scenario, mark, Run(rules with
        {
            Idealized = true,
            DisplayedFraction = 1,
            Latency = TimeSpan.Zero,
            CommissionPerShare = 0,
            SlippageBps = 0
        }), Run(rules with { Idealized = false }));
    }

    public static PaperReplayComparison Synthetic(string scenario, int latencyMs, int participationPercent)
    {
        var rules = new PaperReplayRules("DEMO", TimeSpan.FromMilliseconds(latencyMs),
            participationPercent / 100m, CommissionPerShare: 0.01m);
        var start = new DateTimeOffset(2025, 1, 6, 15, 0, 0, TimeSpan.Zero);
        return Compare(scenario, scenario == "spread" ? 100 : 105, rules, session =>
        {
            void Quote(int ms, decimal mid, long size) =>
                session.Observe(new BboQuotePayload(start.AddMilliseconds(ms), "DEMO",
                    mid - 1, size, mid + 1, size, mid, 2, ms));
            var buy = new OrderRequest
            {
                ClientOrderId = "entry",
                Symbol = "DEMO",
                Side = OrderSide.Buy,
                Type = OrderType.Market,
                Quantity = 100,
                TimeInForce = scenario == "spread" ? TimeInForce.ImmediateOrCancel : TimeInForce.Day
            };
            session.Submit(start, buy);
            switch (scenario)
            {
                case "spread":
                    Quote(1000, 100, 1000);
                    session.Submit(start.AddMilliseconds(1100), buy with { ClientOrderId = "exit", Side = OrderSide.Sell });
                    Quote(2100, 100, 1000);
                    break;
                case "depth":
                    Quote(100, 100, 40);
                    Quote(1000, 102, 20);
                    break;
                case "outage":
                    session.SetVenue(start.AddMilliseconds(50), PaperVenueState.BrokerOffline);
                    Quote(100, 100, 1000);
                    session.Submit(start.AddMilliseconds(200), buy with { ClientOrderId = "add" });
                    session.SetVenue(start.AddMilliseconds(500), PaperVenueState.Open);
                    Quote(1000, 106, 1000);
                    break;
                default:
                    throw new ArgumentException("Unknown scenario.", nameof(scenario));
            }
            session.SetVenue(start.AddHours(6), PaperVenueState.Closed);
        });
    }
}
