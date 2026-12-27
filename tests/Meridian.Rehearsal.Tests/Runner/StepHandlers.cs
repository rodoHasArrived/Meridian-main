using System.Text;
using System.Text.Json;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests.Runner;

/// <summary>Sends one request as the step's actor, keeps the raw exchange and captures named values.</summary>
public sealed class HttpStepHandler : IRehearsalStepHandler
{
    public string Kind => RehearsalStepKinds.Http;

    public async Task<RehearsalStepResult> ExecuteAsync(RehearsalStep step, RehearsalContext context, CancellationToken ct)
    {
        var request = step.Request!;
        var route = context.Resolve(request.Route);
        string? body = null;
        if (request.BodyFile is { } bodyFile)
            body = context.Resolve(await File.ReadAllTextAsync(Path.Combine(context.Scenario.SourceDirectory, bodyFile), ct).ConfigureAwait(false));
        else if (request.Body is { } inline)
            body = context.Resolve(inline.GetRawText());

        using var message = new HttpRequestMessage(new HttpMethod(request.Method.ToUpperInvariant()), route);
        if (body is not null)
            message.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await context.ClientFor(step.Actor!).SendAsync(message, ct).ConfigureAwait(false);
        var responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;

        RehearsalStepResult Result(RehearsalOutcome outcome, string? failure = null)
            => new(step.Id, Kind, outcome, step.Actor, message.Method.Method, route, status, body, responseBody, failure);

        var statusOk = step.ExpectStatus is { } expected ? status == expected : response.IsSuccessStatusCode;
        if (!statusOk)
        {
            var wanted = step.ExpectStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "2xx";
            return Result(RehearsalOutcome.Failed, $"{message.Method} {route} returned {status}, expected {wanted}. Body: {Truncate(responseBody)}");
        }

        if (step.Capture is { Count: > 0 })
        {
            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(responseBody);
                root = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                return Result(RehearsalOutcome.Failed, $"response is not JSON, so nothing can be captured: {ex.Message}");
            }

            foreach (var (name, path) in step.Capture)
            {
                if (!JsonPath.TrySelect(root, context.Resolve(path), out var value) || value.ValueKind == JsonValueKind.Null)
                    return Result(RehearsalOutcome.Failed, $"capture '{name}' found nothing at '{path}'. Body: {Truncate(responseBody)}");
                context.Capture(name, JsonPath.Text(value));
            }
        }

        return Result(RehearsalOutcome.Passed);
    }

    private static string Truncate(string text) => text.Length <= 2000 ? text : text[..2000] + "…";
}

/// <summary>Moves the scenario clock forward to an absolute instant.</summary>
public sealed class AdvanceClockStepHandler : IRehearsalStepHandler
{
    public string Kind => RehearsalStepKinds.AdvanceClock;

    public Task<RehearsalStepResult> ExecuteAsync(RehearsalStep step, RehearsalContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var to = step.To!.Value;
        var now = context.Clock.GetUtcNow();
        if (to < now)
            return Task.FromResult(new RehearsalStepResult(step.Id, Kind, RehearsalOutcome.Failed, Failure: $"clock is at {now:O}; cannot move back to {to:O}"));
        context.Clock.SetUtcNow(to);
        return Task.FromResult(new RehearsalStepResult(step.Id, Kind, RehearsalOutcome.Passed));
    }
}
