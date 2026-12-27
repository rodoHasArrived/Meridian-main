using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Strategies.Services;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

/// <summary>An evaluation, or the reason there is none.</summary>
public sealed record StrategyPromotionEvaluationResponse(PromotionEvaluationResult? Evaluation, string? Failure);

/// <summary>
/// A decision, or the reason there is none. <paramref name="Unconfirmed"/> is true when the server may
/// have recorded the approval although no answer arrived, so it must not simply be sent again.
/// </summary>
public sealed record StrategyPromotionDecisionResponse(
    PromotionDecisionResult? Decision, string? Failure, bool Unconfirmed = false);

public interface IStrategyPromotionApiClient
{
    Task<StrategyPromotionEvaluationResponse> EvaluateAsync(string runId, CancellationToken ct = default);

    Task<StrategyPromotionDecisionResponse> ApproveAsync(PromotionApprovalRequest request, CancellationToken ct = default);
}

/// <summary>
/// Desktop transport for the promotion workflow the browser uses. The server checks permissions,
/// names the approver from the signed-in session, and its refusal reasons are passed through as written.
/// </summary>
public sealed class StrategyPromotionApiClient(ApiClientService api) : IStrategyPromotionApiClient
{
    // The endpoint may write run modes as names, which the shared desktop options do not read.
    private static readonly JsonSerializerOptions ReadOptions = new(DesktopJsonOptions.Api)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<StrategyPromotionEvaluationResponse> EvaluateAsync(string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var response = await api.GetWithResponseAsync<JsonObject>(
            UiApiRoutes.WithParam(UiApiRoutes.PromotionEvaluate, "runId", runId), ct).ConfigureAwait(false);
        if (!response.Success)
            return new(null, DescribeFailure(response, "The promotion evaluation could not be read. Try again."));

        var evaluation = Read<PromotionEvaluationResult>(response.Data);
        return evaluation is not null && string.Equals(evaluation.RunId, runId, StringComparison.Ordinal)
            ? new(evaluation, null)
            : new(null, "The evaluation returned does not match this run. Evaluate it again.");
    }

    public async Task<StrategyPromotionDecisionResponse> ApproveAsync(
        PromotionApprovalRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        const string unknown =
            "The server did not confirm the approval. It may have been recorded: check promotion history, then evaluate the run again.";
        var response = await api.PostWithResponseAsync<JsonObject>(UiApiRoutes.PromotionApprove, request, ct)
            .ConfigureAwait(false);
        if (response.Success)
        {
            return Read<PromotionDecisionResult>(response.Data) is { } decision
                ? new(decision, null)
                : new(null, unknown, Unconfirmed: true);
        }

        return response.StatusCode is >= 400 and < 500
            ? new(null, DescribeFailure(response, "The server refused the approval and gave no reason."))
            : new(null, unknown, Unconfirmed: true);
    }

    private static T? Read<T>(JsonObject? body) where T : class
    {
        try
        {
            return body.Deserialize<T>(ReadOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Prefers the server's own reason, whichever of its error shapes carried it.</summary>
    private static string DescribeFailure(ApiResponse<JsonObject> response, string fallback)
    {
        if (response.IsConnectionError)
            return "The Meridian service could not be reached. Check that it is running, then try again.";
        if (ReadReason(response.ErrorMessage) is { } reason)
            return reason;
        return response.StatusCode switch
        {
            401 => "Sign in again to continue with this promotion.",
            403 => "Your account cannot do this. Strategy promotion needs permission to manage strategies.",
            404 => "The server has no record of this run.",
            _ => fallback
        };
    }

    private static string? ReadReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            if (JsonNode.Parse(body) is not JsonObject error)
                return null;
            foreach (var name in new[] { "reason", "detail", "error", "message" })
            {
                if (error[name] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }
        catch (JsonException)
        {
            // An HTML or plain-text error page has no reason worth showing.
        }

        return null;
    }
}
