using Meridian.Identity.Auth;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Collectors;
using Meridian.Instruments.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Extension methods for registering equity options API endpoints.
/// Provides access to option chains, quotes, greeks, trades, and open interest.
/// </summary>
public static class OptionsEndpoints
{
    /// <summary>
    /// Maps all options / derivatives API endpoints.
    /// </summary>
    public static void MapOptionsEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Options");

        // GET /api/options/expirations/{underlyingSymbol} — available expirations
        group.MapGet(UiApiRoutes.OptionsExpirations, async (string underlyingSymbol, HttpContext ctx, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(underlyingSymbol))
                return ValidationError("underlyingSymbol", "Underlying symbol is required.", jsonOptions);

            var service = ctx.RequestServices.GetService<OptionsChainService>();
            if (service is null)
                return ServiceUnavailableError("OptionsChainService", jsonOptions);

            var acquisition = await service.GetExpirationsWithOutcomeAsync(underlyingSymbol, ct);
            if (acquisition.Outcome is OptionsChainAcquisitionOutcome.Incomplete or OptionsChainAcquisitionOutcome.Unavailable)
                return AcquisitionFailure(acquisition.Outcome, jsonOptions, "expiration listing");
            var expirations = acquisition.Values;

            return Results.Json(new OptionsExpirationsResponse(
                UnderlyingSymbol: underlyingSymbol,
                Expirations: expirations,
                Count: expirations.Count,
                Timestamp: DateTimeOffset.UtcNow), jsonOptions);
        })
        .WithName("GetOptionsExpirations").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(400)
        .Produces(503);

        // GET /api/options/strikes/{underlyingSymbol}/{expiration} — available strikes
        group.MapGet(UiApiRoutes.OptionsStrikes, async (string underlyingSymbol, string expiration, HttpContext ctx, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(underlyingSymbol))
                return ValidationError("underlyingSymbol", "Underlying symbol is required.", jsonOptions);

            var service = ctx.RequestServices.GetService<OptionsChainService>();
            if (service is null)
                return ServiceUnavailableError("OptionsChainService", jsonOptions);

            if (!DateOnly.TryParse(expiration, out var expirationDate))
                return ValidationError("expiration", "Invalid expiration date format. Use yyyy-MM-dd.", jsonOptions);

            var acquisition = await service.GetStrikesWithOutcomeAsync(underlyingSymbol, expirationDate, ct);
            if (acquisition.Outcome is OptionsChainAcquisitionOutcome.Incomplete or OptionsChainAcquisitionOutcome.Unavailable)
                return AcquisitionFailure(acquisition.Outcome, jsonOptions, "strike listing");
            var strikes = acquisition.Values;

            return Results.Json(new OptionsStrikesResponse(
                UnderlyingSymbol: underlyingSymbol,
                Expiration: expirationDate,
                Strikes: strikes,
                Count: strikes.Count,
                Timestamp: DateTimeOffset.UtcNow), jsonOptions);
        })
        .WithName("GetOptionsStrikes").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(400)
        .Produces(503);

        // GET /api/options/chains/{underlyingSymbol} — option chain snapshot
        group.MapGet(UiApiRoutes.OptionsChains, async (string underlyingSymbol, string? expiration, int? strikeRange, HttpContext ctx, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(underlyingSymbol))
                return ValidationError("underlyingSymbol", "Underlying symbol is required.", jsonOptions);

            var service = ctx.RequestServices.GetService<OptionsChainService>();
            if (service is null)
                return ServiceUnavailableError("OptionsChainService", jsonOptions);

            if (strikeRange.HasValue && !IsValidStrikeRange(strikeRange.Value))
            {
                return ValidationError(
                    "strikeRange",
                    $"Strike range must be between 0 and {MaxStrikeRange}.",
                    jsonOptions);
            }

            // If expiration is specified, fetch that specific chain
            if (!string.IsNullOrWhiteSpace(expiration))
            {
                if (!DateOnly.TryParse(expiration, out var expirationDate))
                    return ValidationError("expiration", "Invalid expiration date format. Use yyyy-MM-dd.", jsonOptions);

                // Try cache first, then fetch from provider
                var chain = service.GetCachedChain(underlyingSymbol, expirationDate, strikeRange);
                var acquisition = chain is null
                    ? await service.FetchChainSnapshotWithOutcomeAsync(underlyingSymbol, expirationDate, strikeRange, ct)
                    : new OptionsChainAcquisitionResult(chain, OptionsChainAcquisitionOutcome.Complete);
                chain = acquisition.Chain;

                if (chain is null)
                {
                    if (acquisition.Outcome != OptionsChainAcquisitionOutcome.Empty)
                        return AcquisitionFailure(acquisition.Outcome, jsonOptions);
                    return CompletedEmptyChain(underlyingSymbol, expirationDate, strikeRange, jsonOptions);
                }

                return Results.Json(MapChainToResponse(chain), jsonOptions);
            }

            // Otherwise return all cached chains for this underlying
            var chains = service.GetCachedChainsForUnderlying(underlyingSymbol);
            if (chains.Count == 0)
            {
                return Results.Json(
                    ErrorResponse.NotFound("OptionChain", underlyingSymbol),
                    jsonOptions,
                    statusCode: StatusCodes.Status404NotFound);
            }

            var responses = chains.Select(MapChainToResponse).ToList();
            return Results.Json(responses, jsonOptions);
        })
        .WithName("GetOptionsChains").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(400)
        .Produces(404)
        .Produces(503);

        // GET /api/options/quotes/{underlyingSymbol} — all option quotes for an underlying
        group.MapGet(UiApiRoutes.OptionsQuotesByUnderlying, (string underlyingSymbol, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(underlyingSymbol))
                return ValidationError("underlyingSymbol", "Underlying symbol is required.", jsonOptions);

            var collector = ctx.RequestServices.GetService<OptionDataCollector>();
            if (collector is null)
                return ServiceUnavailableError("OptionDataCollector", jsonOptions);

            var quotes = collector.GetQuotesForUnderlying(underlyingSymbol);
            var dtos = quotes.Select(MapQuoteToDto).ToList();

            return Results.Json(dtos, jsonOptions);
        })
        .WithName("GetOptionQuotesByUnderlying").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(400)
        .Produces(503);

        // GET /api/options/summary — option data summary
        group.MapGet(UiApiRoutes.OptionsSummary, (HttpContext ctx) =>
        {
            var service = ctx.RequestServices.GetService<OptionsChainService>();
            if (service is null)
                return ServiceUnavailableError("OptionsChainService", jsonOptions);

            var summary = service.GetSummary();
            var providerStatus = service.GetProviderStatus();

            return Results.Json(new OptionsSummaryResponse(
                TrackedContracts: summary.TrackedContracts,
                TrackedChains: summary.TrackedChains,
                TrackedUnderlyings: summary.TrackedUnderlyings,
                ContractsWithGreeks: summary.ContractsWithGreeks,
                ContractsWithOpenInterest: summary.ContractsWithOpenInterest,
                ProviderAvailable: service.IsProviderAvailable,
                Timestamp: DateTimeOffset.UtcNow,
                ProviderId: providerStatus.ProviderId,
                ProviderDisplayName: providerStatus.ProviderDisplayName,
                ProviderMode: providerStatus.Mode,
                IsFallbackProvider: providerStatus.IsFallback,
                ProviderStatusMessage: providerStatus.Message), jsonOptions);
        })
        .WithName("GetOptionsSummary").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(503);

        // GET /api/options/underlyings — tracked underlyings
        group.MapGet(UiApiRoutes.OptionsTrackedUnderlyings, (HttpContext ctx) =>
        {
            var collector = ctx.RequestServices.GetService<OptionDataCollector>();
            if (collector is null)
                return ServiceUnavailableError("OptionDataCollector", jsonOptions);

            var underlyings = collector.GetTrackedUnderlyings();

            return Results.Json(new OptionsTrackedUnderlyingsResponse(
                Underlyings: underlyings,
                Count: underlyings.Count,
                Timestamp: DateTimeOffset.UtcNow), jsonOptions);
        })
        .WithName("GetTrackedUnderlyings").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(503);

        // POST /api/options/refresh — trigger a chain data refresh
        group.MapPost(UiApiRoutes.OptionsRefresh, async (OptionsRefreshRequest? request, HttpContext ctx, CancellationToken ct) =>
        {
            var service = ctx.RequestServices.GetService<OptionsChainService>();
            if (service is null)
                return ServiceUnavailableError("OptionsChainService", jsonOptions);

            if (!service.IsProviderAvailable)
            {
                return Results.Json(
                    ErrorResponse.ServiceUnavailable("OptionsChainProvider", "No options chain provider configured"),
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (request?.UnderlyingSymbol is not null && request?.Expiration is not null)
            {
                if (string.IsNullOrWhiteSpace(request.UnderlyingSymbol))
                    return ValidationError("underlyingSymbol", "Underlying symbol cannot be empty.", jsonOptions);

                if (!DateOnly.TryParse(request.Expiration, out var expDate))
                    return ValidationError("expiration", "Invalid expiration date format. Use yyyy-MM-dd.", jsonOptions);

                if (request.StrikeRange.HasValue && !IsValidStrikeRange(request.StrikeRange.Value))
                {
                    return ValidationError(
                        "strikeRange",
                        $"Strike range must be between 0 and {MaxStrikeRange}.",
                        jsonOptions);
                }

                var acquisition = await service.FetchChainSnapshotWithOutcomeAsync(
                    request.UnderlyingSymbol, expDate, request.StrikeRange, ct);
                var chain = acquisition.Chain;

                // Same contract as GET /api/options/chains: preserve 404 compatibility for
                // an empty provider answer while retaining its completed acquisition outcome.
                if (chain is null)
                {
                    if (acquisition.Outcome != OptionsChainAcquisitionOutcome.Empty)
                        return AcquisitionFailure(acquisition.Outcome, jsonOptions);
                    return CompletedEmptyChain(request.UnderlyingSymbol, expDate, request.StrikeRange, jsonOptions);
                }

                return Results.Json(MapChainToResponse(chain), jsonOptions);
            }

            return Results.Json(
                ErrorResponse.Validation("Specify underlyingSymbol and expiration to refresh a specific chain"),
                jsonOptions,
                statusCode: StatusCodes.Status400BadRequest);
        })
        .WithName("RefreshOptionsData").RequirePermission(UserPermission.ViewMarketData)
        .Produces<OptionsChainResponse>(200)
        .Produces(400)
        .Produces(404)
        .Produces(503);
    }

    private static IResult ServiceUnavailableError(string serviceName, JsonSerializerOptions jsonOptions)
    {
        return Results.Json(
            ErrorResponse.ServiceUnavailable(serviceName),
            jsonOptions,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static IResult AcquisitionFailure(OptionsChainAcquisitionOutcome outcome, JsonSerializerOptions jsonOptions,
        string population = "chain")
    {
        var incomplete = outcome == OptionsChainAcquisitionOutcome.Incomplete;
        return Results.Json(new ErrorResponse
        {
            Type = "https://meridian.io/errors/options-acquisition",
            Title = incomplete ? "Options acquisition incomplete" : "Options data unavailable",
            Status = StatusCodes.Status503ServiceUnavailable,
            ErrorCode = 5001,
            Detail = incomplete
                ? $"The options provider could not establish complete {population} coverage. No partial {population} was accepted."
                : $"The configured options providers could not supply a usable {population}. This does not establish an empty option population.",
            Extensions = new Dictionary<string, object?> { ["outcome"] = outcome.ToString() }
        }, jsonOptions, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static IResult CompletedEmptyChain(string underlyingSymbol, DateOnly expiration, int? strikeRange,
        JsonSerializerOptions jsonOptions)
    {
        return Results.Json(new ErrorResponse
        {
            Type = "https://meridian.io/errors/options-acquisition",
            Title = "No option contracts returned",
            Status = StatusCodes.Status404NotFound,
            ErrorCode = 1004,
            Detail = "The provider acquisition completed without returning contracts for the requested chain. "
                + "This describes the provider's returned population.",
            Extensions = new Dictionary<string, object?>
            {
                ["outcome"] = OptionsChainAcquisitionOutcome.Empty.ToString(),
                ["underlyingSymbol"] = underlyingSymbol,
                ["expiration"] = expiration,
                ["strikeRange"] = strikeRange
            }
        }, jsonOptions, statusCode: StatusCodes.Status404NotFound);
    }

    private static IResult ValidationError(string field, string message, JsonSerializerOptions jsonOptions)
    {
        return Results.Json(
            ErrorResponse.Validation(message, new[] { new FieldError(field, message) }),
            jsonOptions,
            statusCode: StatusCodes.Status400BadRequest);
    }

    private const int MaxStrikeRange = OptionsChainService.MaxStrikeRange;

    private static bool IsValidStrikeRange(int strikeRange)
    {
        return strikeRange >= 0 && strikeRange <= MaxStrikeRange;
    }

    private static OptionsChainResponse MapChainToResponse(OptionChainSnapshot chain)
    {
        return new OptionsChainResponse(
            UnderlyingSymbol: chain.UnderlyingSymbol,
            UnderlyingPrice: chain.UnderlyingPrice,
            Expiration: chain.Expiration,
            DaysToExpiration: chain.DaysToExpiration,
            InstrumentType: chain.InstrumentType.ToString(),
            AtTheMoneyStrike: chain.AtTheMoneyStrike,
            PutCallVolumeRatio: chain.PutCallVolumeRatio,
            PutCallOpenInterestRatio: chain.PutCallOpenInterestRatio,
            Calls: chain.Calls.Select(MapQuoteToDto).ToList(),
            Puts: chain.Puts.Select(MapQuoteToDto).ToList(),
            TotalContracts: chain.TotalContracts,
            Timestamp: chain.Timestamp)
        {
            Observation = chain.Observation
        };
    }

    private static OptionQuoteDto MapQuoteToDto(OptionQuote q)
    {
        return new OptionQuoteDto(
            Symbol: q.Symbol,
            UnderlyingSymbol: q.Contract.UnderlyingSymbol,
            Strike: q.Contract.Strike,
            Right: q.Contract.Right.ToString(),
            Expiration: q.Contract.Expiration,
            Style: q.Contract.Style.ToString(),
            BidPrice: q.BidPrice,
            BidSize: q.BidSize,
            AskPrice: q.AskPrice,
            AskSize: q.AskSize,
            LastPrice: q.LastPrice,
            MidPrice: q.MidPrice,
            Spread: q.Spread,
            UnderlyingPrice: q.UnderlyingPrice,
            ImpliedVolatility: q.ImpliedVolatility,
            Delta: q.Delta,
            Gamma: q.Gamma,
            Theta: q.Theta,
            Vega: q.Vega,
            OpenInterest: q.OpenInterest,
            Volume: q.Volume,
            IsInTheMoney: q.IsInTheMoney,
            Moneyness: q.Moneyness,
            NotionalValue: q.NotionalValue,
            SequenceNumber: q.SequenceNumber,
            Source: q.Source,
            Timestamp: q.Timestamp)
        {
            Observation = q.Observation,
            Rho = q.Rho,
            Multiplier = q.Contract.Multiplier,
            Currency = q.Contract.Currency,
            InstrumentType = q.Contract.InstrumentType.ToString()
        };
    }
}
