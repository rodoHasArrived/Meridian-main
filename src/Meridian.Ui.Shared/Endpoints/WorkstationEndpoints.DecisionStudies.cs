using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StudyRequest(Guid FundAccountId, JsonElement Assumptions, bool Refresh = false);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StudyConfirmation(Guid FundAccountId, Guid ReviewId, string EvidenceVersion, bool ConfirmMarketBuy);

public static partial class WorkstationEndpoints
{
    private static void MapDecisionStudies(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationDecisionStudy), PreviewStudyAsync)
            .WithName("PreviewBrokerDecisionStudy").RequirePermission(UserPermission.ViewTrades)
            .RequireWorkstationTenantCompanyScope().RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationDecisionStudyConfirm),
            async (StudyConfirmation request, HttpContext context) =>
            {
                if (!request.ConfirmMarketBuy || request.ReviewId == Guid.Empty || request.FundAccountId == Guid.Empty)
                    return Results.BadRequest(new { error = "Explicitly confirm a current market buy review." });

                if (!EndpointAuthorization.TryResolveActor(context, out var actor)
                    || !await CanStudyAsync(context, request.FundAccountId, true))
                    return EndpointHelpers.Forbidden();

                var sync = context.RequestServices.GetService<LiveBrokeragePortfolioSyncService>();
                var links = context.RequestServices.GetService<BrokeragePortfolioSyncService>();
                if (sync is null || links is null)
                    return WorkstationServiceUnavailable("The execution portfolio is unavailable.");

                var owner = new ReviewOwner(request.FundAccountId, ResolveStrategyRunReadScope(context), actor);
                var link = await links.GetStatusAsync(owner.Account, context.RequestAborted);
                var review = sync.Reviews.Consume(owner, request.ReviewId, request.EvidenceVersion, StudyNow(context));
                if (review is null)
                    return StudyChanged();
                try
                {
                    if (!link.IsLinked || link.ExternalAccountId != review.Snapshot.Account.AccountId
                        || !string.Equals(link.ProviderId, "alpaca", StringComparison.OrdinalIgnoreCase))
                        return StudyChanged();
                    return await ExecutionEndpoints.ConfirmStudyAsync(review, sync, context, jsonOptions);
                }
                finally
                {
                    sync.Reviews.CompleteSubmission(owner.Account);
                }
            })
            .WithName("ConfirmBrokerDecisionStudy").RequirePermission(UserPermission.ExecuteTrades)
            .RequireWorkstationTenantCompanyScope().RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static async Task<bool> CanStudyAsync(HttpContext context, Guid account, bool write) =>
        await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(account, context)
        && (!write || await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(account, context, true));

    internal static DateTimeOffset StudyNow(HttpContext context) =>
        (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    internal static IResult StudyChanged() =>
        Results.Conflict(new { error = "The review expired or the account changed. Check orders before refreshing." });

    private static async Task<IResult> PreviewStudyAsync(StudyRequest request, HttpContext context)
    {
        var id = request.FundAccountId;
        if (id == Guid.Empty || request.Assumptions.ValueKind != JsonValueKind.Object ||
            request.Assumptions.GetRawText().Length > 131072)
            return Results.BadRequest(new { error = "Select an account and provide a bounded assumptions object." });
        if (!EndpointAuthorization.TryResolveActor(context, out var actor)
            || !await CanStudyAsync(context, id, request.Refresh))
            return EndpointHelpers.Forbidden();

        StudyAssumptions input;
        try
        { input = BrokerDecisionStudy.Parse(request.Assumptions); }
        catch (JsonException ex) { return Results.BadRequest(new { error = $"Check study assumptions at {ex.Path}." }); }

        var services = context.RequestServices;
        var connected = input.Economics != null || input.ReceiptId != null;
        var receipts = connected ? services.GetService<EconomicStudyReceipts>() : null;
        var receiptOwner = new ReviewOwner(id, ResolveStrategyRunReadScope(context), actor);
        if (connected)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (receipts == null)
                return WorkstationServiceUnavailable("Economic studies are disabled on this host.");
            if (string.IsNullOrWhiteSpace(receiptOwner.Scope.TenantId) || string.IsNullOrWhiteSpace(receiptOwner.Scope.CompanyId))
                return EndpointHelpers.Forbidden();
        }
        if (input.Withdrawal is { } withdrawal)
        {
            var runs = services.GetService<StrategyRunReadService>();
            if (string.IsNullOrWhiteSpace(withdrawal.RunId) || runs is null ||
                !EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewStrategies, UserPermission.ManageStrategies)
                || !await runs.IsRunAccessibleAsync(withdrawal.RunId, ResolveStrategyRunReadScope(context), context.RequestAborted))
                return EndpointHelpers.Forbidden();
        }
        var links = services.GetService<BrokeragePortfolioSyncService>();
        var sync = services.GetService<LiveBrokeragePortfolioSyncService>();
        if (links is null)
            return WorkstationServiceUnavailable("No linked brokerage service is configured.");

        var ct = context.RequestAborted;
        try
        {
            var link = await links.GetStatusAsync(id, ct);
            if (!link.IsLinked || string.IsNullOrWhiteSpace(link.ProviderId) || string.IsNullOrWhiteSpace(link.ExternalAccountId))
                return Results.Conflict(new { error = "Link the selected fund account to a broker first." });

            var provider = link.ProviderId;
            var external = link.ExternalAccountId;
            if (connected && !await links.MatchesStudyLinkAsync(link, null, ct))
                return Results.Conflict(new { error = "Save an explicit brokerage account link before comparing economics." });
            if (input.ReceiptId is { } receiptId)
            {
                if (request.Refresh || receiptId == Guid.Empty)
                    return Results.BadRequest(new { error = "Open a valid receipt without refreshing the broker." });
                var historical = await receipts!.ReadAsync(receiptOwner, link, receiptId, ct);
                if (historical == null)
                    return Results.NotFound();
                if (!await CanStudyAsync(context, id, false) || !await links.MatchesStudyLinkAsync(link, null, ct))
                    return EndpointHelpers.Forbidden();
                return Results.Ok(new { portfolio = historical, receiptId, historical = true });
            }
            BrokeragePortfolioSnapshotDto snapshot;
            IReadOnlyList<OrderState>? orders = null;
            if (sync?.IsActive == true && links.HasRecoveryLink(link) && sync.CanRecover(link))
            {
                var status = request.Refresh ? await sync.SynchronizeAsync(id, external, ct, provider) : sync.GetStatus(id);
                if (!status.IsReady || status.Snapshot is null || status.Contract?.Supports(provider) != true || status.ExternalAccountId != external)
                    return Results.Conflict(new { error = "Synchronize and reconcile this account before evaluation." });
                snapshot = status.Snapshot;
                orders = sync.StudyOrders(id, snapshot);
                if ((input.Withdrawal is not null || connected) && sync.GetExposureReservingOrders(id).Count != 0)
                    return Results.Conflict(new { error = "Resolve working orders before this study." });
            }
            else
            {
                if (!request.Refresh)
                    return Results.Conflict(new { error = "Refresh the linked provider for a read-only observation." });
                snapshot = await links.ObserveForStudyAsync(id, provider, external, ct);
            }
            var current = await links.GetStatusAsync(id, ct);
            if (!current.IsLinked || current.ProviderId != provider || current.ExternalAccountId != external ||
                (connected && (current.LinkId != link.LinkId || current.Environment != link.Environment)))
                return StudyChanged();

            if (orders is not null && (sync!.GetStatus(id) is not { IsReady: true } ready
                || !ReferenceEquals(ready.Snapshot, snapshot)))
                return StudyChanged();

            StudyPortfolio portfolio;
            try
            {
                portfolio = BrokerDecisionStudy.Build(id, provider, external, snapshot, StudyNow(context),
                    sync?.MaximumAge ?? TimeSpan.FromSeconds(30), input, orders);
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidDataException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (ArithmeticException) { return Results.BadRequest(new { error = "Unsupported numeric range." }); }

            if (connected)
            {
                if (!await CanStudyAsync(context, id, request.Refresh))
                    return EndpointHelpers.Forbidden();
                async Task<bool> StillCurrentAsync() =>
                    await links.MatchesStudyLinkAsync(link, snapshot, ct) && StudyNow(context) < portfolio.Scope.ValidThrough &&
                    (orders == null || (sync!.GetStatus(id) is { IsReady: true } active &&
                        ReferenceEquals(active.Snapshot, snapshot) && sync.GetExposureReservingOrders(id).Count == 0));
                if (!await StillCurrentAsync())
                    return StudyChanged();
                var saved = await receipts!.SaveAsync(receiptOwner, current, portfolio, ct);
                if (!await CanStudyAsync(context, id, request.Refresh) || !await StillCurrentAsync())
                    return StudyChanged();
                return Results.Ok(new { portfolio, receiptId = saved, historical = false });
            }

            CoverReview? review = null;
            if (orders is not null && sync is not null && portfolio.Result?.Short is { } candidate
                && EndpointAuthorization.HasPermission(context, UserPermission.ExecuteTrades)
                && await CanStudyAsync(context, id, true))
            {
                var environment = ExecutionEndpoints.StudyEnvironment(context, sync, id, snapshot, candidate.Id);
                var owner = new ReviewOwner(id, ResolveStrategyRunReadScope(context), actor);
                review = sync.Reviews.Issue(owner, snapshot, portfolio, environment);
            }
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                portfolio,
                review = review is null ? null : new
                {
                    review.Id,
                    review.Environment,
                    review.Expires,
                    review.Position.Symbol,
                    quantity = -review.Position.Quantity,
                    review.EvidenceVersion
                }
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (InvalidDataException) { return StudyChanged(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException
            or TimeoutException or OperationCanceledException or NotSupportedException or JsonException
            or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            return WorkstationServiceUnavailable("Brokerage evidence unavailable. Check the linked provider and reconciliation.");
        }
    }
}
