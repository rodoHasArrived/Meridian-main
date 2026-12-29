using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Tests.Shared.Execution;

/// <summary>
/// Builds the single-fill <see cref="ExecutionReport"/> a scenario test records against a paper
/// session when it has no order of its own: a completely filled order whose side comes from the
/// sign of the quantity.
/// </summary>
internal static class PaperFillReports
{
    /// <summary>
    /// A trade fill for <paramref name="signedQuantity"/> (positive buys, negative sells). The
    /// order id is derived from the report's own content, so recording the same fill twice is one
    /// paper-session fill rather than two.
    /// </summary>
    public static ExecutionReport Trade(
        string symbol,
        decimal signedQuantity,
        decimal fillPrice,
        DateTimeOffset filledAt)
    {
        var report = new ExecutionReport
        {
            OrderId = "paper-fill",
            ReportType = ExecutionReportType.Fill,
            Symbol = symbol,
            Side = signedQuantity >= 0m ? OrderSide.Buy : OrderSide.Sell,
            OrderStatus = OrderStatus.Filled,
            OrderQuantity = Math.Abs(signedQuantity),
            FilledQuantity = Math.Abs(signedQuantity),
            FillPrice = fillPrice,
            Timestamp = filledAt
        };

        return report with { OrderId = $"paper-{PaperSessionFillRecord.ComputeCanonicalFillId(report):N}" };
    }
}
