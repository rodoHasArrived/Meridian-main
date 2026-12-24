using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Events;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Live;
using Meridian.Execution.Sdk;

namespace Meridian.Strategies.Live;

public sealed partial class LiveStrategyExecutionContext
{
    // All guarded by _orderLock. The decision itself is built only when a call places an order,
    // so a market event that places none costs no hashing.
    private readonly Dictionary<Guid, StrategyDecision> _orderDecisions = [];
    private readonly Guid _activationId = Guid.NewGuid();
    private long _decisionSequence;
    private (string Trigger, DateTimeOffset At, string? Symbol, LiveMarketEvent? Event)? _callInHand;
    private StrategyDecision? _decisionInHand;

    /// <summary>The run whose decisions this context records; none are recorded while it is null.</summary>
    internal string? DecisionRunId { get; set; }

    /// <summary>Compares the event's provider with the others; null on a host that does not.</summary>
    internal IStrategyDecisionAgreementSource? DecisionAgreement { get; init; }

    /// <summary>Marks the strategy call about to be made for a market event.</summary>
    internal void BeginMarketEventDecision(LiveMarketEvent evt) => BeginDecision(evt.Payload switch
    {
        Trade => StrategyDecisionTriggers.Trade,
        BboQuotePayload => StrategyDecisionTriggers.Quote,
        HistoricalBar => StrategyDecisionTriggers.Bar,
        _ => StrategyDecisionTriggers.OrderBook
    }, evt.Timestamp, evt.Symbol, evt);

    /// <summary>Marks the strategy call about to be made, so the orders it places share one decision.</summary>
    internal void BeginDecision(string trigger, DateTimeOffset at, string? symbol = null, LiveMarketEvent? evt = null)
    {
        lock (_orderLock)
        {
            _decisionSequence++;
            _callInHand = (trigger, at, symbol, evt);
            _decisionInHand = null;
        }
    }

    /// <summary>Ends the call; an order placed afterwards belongs to no decision.</summary>
    internal void EndDecision()
    {
        lock (_orderLock)
        {
            _callInHand = null;
            _decisionInHand = null;
        }
    }

    /// <summary>Returns, once, the decision that placed <paramref name="orderId"/>, or null.</summary>
    internal StrategyDecision? TakeDecision(Guid orderId)
    {
        lock (_orderLock)
        {
            return _orderDecisions.Remove(orderId, out var decision) ? decision : null;
        }
    }

    private StrategyDecision? CurrentDecision()
    {
        if (_callInHand is not { } call || DecisionRunId is not { } runId)
            return null;
        return _decisionInHand ??= StrategyDecision.Create(runId, _activationId, _decisionSequence, call.Trigger, call.At) with
        {
            TriggerSymbol = call.Symbol,
            Data = call.Event is { } evt
                ? new StrategyDecisionData(
                    NamedSource(evt),
                    // A quote whose provider sent no sequence carries Meridian's own per-process counter.
                    evt.Sequence > 0 && evt.Payload is not BboQuotePayload { IsProviderSequence: false } ? evt.Sequence : null,
                    HashObservation(evt.Payload))
                {
                    Agreement = ReadAgreement(call.Trigger, evt)
                }
                : null
        };
    }

    private static string? NamedSource(LiveMarketEvent evt) =>
        MarketDataSources.IsMissing(evt.Source) ||
            string.Equals(evt.Source, MarketDataSources.Unknown, StringComparison.OrdinalIgnoreCase) ? null : evt.Source;

    private StrategyDecisionAgreement? ReadAgreement(string trigger, LiveMarketEvent evt)
    {
        if (DecisionAgreement is not { } agreement)
            return null;

        // Only trades and quotes are compared between providers, and only when they name their source.
        if (trigger is not (StrategyDecisionTriggers.Trade or StrategyDecisionTriggers.Quote) || NamedSource(evt) is not { } source)
            return new StrategyDecisionAgreement(StrategyDecisionAgreementStatuses.NotCompared);

        try
        {
            return agreement.Read(evt.Symbol, source, evt.Timestamp, evt.Payload);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Evidence about the order must never stop the order; absent reads as "not recorded".
            return null;
        }
    }

    /// <summary>
    /// Leaves out a trade's canonical conditions: storage derives them from the raw ones after the
    /// strategy has seen the trade, so including them would make the stored copy hash differently.
    /// </summary>
    internal static string HashObservation(MarketEventPayload payload) => Sha256Digest.ComputeUtf8(
        JsonSerializer.Serialize(
            payload is Trade { CanonicalConditions: not null } trade ? trade with { CanonicalConditions = null } : payload,
            StrategyDecisionJsonContext.Default.MarketEventPayload));
}

[JsonSerializable(typeof(MarketEventPayload))]
internal sealed partial class StrategyDecisionJsonContext : JsonSerializerContext;
