using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class ExecutionEndpoints
{
    private static bool TryReadTicket(JsonElement ticket, [NotNullWhen(true)] out OrderRequest? request)
    {
        try
        {
            request = ticket.Deserialize(ExecutionTicketJsonContext.Default.OrderRequest);
            // The routing metadata map uses case-insensitive keys after admission.
            return request is not null && (request.Metadata is not { } metadata ||
                metadata.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == metadata.Count);
        }
        catch (JsonException)
        {
            request = null;
            return false;
        }
    }

    private static IResult InvalidTicketBinding(JsonSerializerOptions options) =>
        TicketRefusal(null, "Invalid order fields. Check the order type, account, quantity and prices.", options);

    private static IResult TicketRefusal(OrderRequest? request, string reason, JsonSerializerOptions options) =>
        Results.Json(new OrderResult
        {
            Success = false,
            OrderId = request?.ClientOrderId ?? "blocked",
            ErrorMessage = reason
        }, options, statusCode: StatusCodes.Status400BadRequest);

    private static ExecutionOrderTermsDto? GetTicketTerms(HttpContext context)
    {
        var view = context.RequestServices.GetService<IOrderGateway>();
        var routed = context.RequestServices.GetService<IExecutionGateway>();
        // The generic read-only OMS adapter lists every SDK enum as a fallback. Only the
        // paper engine and a declared brokerage gateway supply actual terms through that view.
        if (view is null || (view is OmsGovernedExecutionOrderGateway && routed is not (PaperTradingGateway or IBrokerageGateway)))
            return null;
        return ExecutionOrderTermsDto.From(view, routed);
    }

    // Both preview and submission validate the operator's exact ticket. This is deliberately
    // narrower than the SDK, where some instruments permit negative prices or paper price hints.
    private static IResult? RejectInvalidTicket(OrderRequest request, HttpContext context, JsonSerializerOptions options)
    {
        IResult Refuse(string reason) => TicketRefusal(request, reason, options);

        if (!ValidatedOrder.TryCreate(request, out _, out var errors))
            return Refuse(errors[0].Message);
        if (request.Quantity <= 0m)
            return Refuse("Order quantity must be positive.");
        // A decision price is evidence a strategy run records about itself. Taken from a ticket it
        // would let the submitter choose the baseline their own execution cost is measured against.
        if (request.DecisionReference is not null)
            return Refuse("A decision price is recorded by a strategy run and cannot be supplied on a ticket.");
        if (request.StrategyDecision is not null)
            return Refuse("A strategy decision is recorded by a strategy run and cannot be supplied on a ticket.");
        if (request.SizingExplanation is not null)
            return Refuse("A sizing explanation is recorded by a strategy run and cannot be supplied on a ticket.");
        if (request.Type is OrderType.Market or OrderType.Limit or OrderType.StopMarket or OrderType.StopLimit)
        {
            if (request.TrailPrice.HasValue || request.TrailPercent.HasValue)
                return Refuse("This order type does not accept trailing terms.");
            if (request.LimitPrice.HasValue && request.Type is not (OrderType.Limit or OrderType.StopLimit))
                return Refuse("This order type does not accept a limit price.");
            if (request.StopPrice.HasValue && request.Type is not (OrderType.StopMarket or OrderType.StopLimit))
                return Refuse("This order type does not accept a stop trigger.");
            if (request.LimitPrice is <= 0m || request.StopPrice is <= 0m)
                return Refuse("Limit prices and stop triggers must be positive.");
        }

        if (request.IntentId.HasValue && (request.Type != OrderType.Market || request.TimeInForce != TimeInForce.Day ||
            request.Quantity != decimal.Truncate(request.Quantity) || request.SessionIntent is not (null or OrderSessionIntent.RegularOnly)))
            return Refuse("Scoped paper intents support regular-session Market/Day tickets in whole shares.");

        var terms = GetTicketTerms(context);
        if (terms is null)
        {
            // Older hosts admitted Market and Limit tickets through the OMS without a terms
            // view. Missing evidence cannot enable additional order types.
            return request.Type is OrderType.Market or OrderType.Limit
                ? null : Refuse("Gateway support for this order type could not be established.");
        }
        if (!terms.OrderTypes.Contains(request.Type.ToString()) || !terms.TimeInForce.Contains(request.TimeInForce.ToString()))
            return Refuse("The selected gateway does not support the order type or time in force.");
        if (request.SessionIntent == OrderSessionIntent.ExtendedHours && terms.SupportsExtendedHours is false)
            return Refuse("The selected gateway does not support extended hours.");
        return null;
    }
}
