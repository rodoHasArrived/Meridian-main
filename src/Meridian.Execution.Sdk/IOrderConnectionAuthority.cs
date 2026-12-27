namespace Meridian.Execution.Sdk;

/// <summary>Why an operator's connection settings do not allow a new order.</summary>
public sealed record OrderConnectionRefusal(string ReasonCode, string Reason);

/// <summary>
/// Says whether the operator's connection settings still allow new orders through a broker gateway.
/// It covers new orders and amendments that could add exposure. Cancels, cancel-all, the kill switch
/// and recovery must never consult it: turning a connection off must not trap working orders.
/// </summary>
public interface IOrderConnectionAuthority
{
    /// <summary>
    /// Null when a new order may be sent. Reads current settings on every call, because a connection
    /// can be turned off between admission and dispatch. Must refuse rather than throw when a live
    /// gateway's settings cannot be read.
    /// </summary>
    OrderConnectionRefusal? EvaluateNewOrder(IBrokerageGateway gateway);
}
