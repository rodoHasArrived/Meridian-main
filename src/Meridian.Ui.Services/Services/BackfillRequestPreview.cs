using System.Globalization;
using Meridian.Contracts.Backfill;
using BackfillRequest = Meridian.Contracts.Api.BackfillRequest;

namespace Meridian.Ui.Services;

/// <summary>
/// The host plans against provider quota and inspects file names. It does not
/// establish session-by-session coverage or reserve a place in the queue.
/// </summary>
public sealed record BackfillRequestPreview(
    string Summary, string Guidance, IReadOnlyList<BackfillRequestPreview.Row> Rows)
{
    public sealed record Row(string Symbol, string EstimatedBars, string FileCount, string FileRange);

    internal sealed record Response(
        string? Provider, DateOnly? From, DateOnly? To, SymbolEstimate[]? Symbols, BackfillQuotaEstimate? Quota);
    internal sealed record SymbolEstimate(string? Symbol, int? EstimatedBars, FileEvidence? ExistingData);
    internal sealed record FileEvidence(int? FileCount, DateOnly? ExistingFrom, DateOnly? ExistingTo);

    internal static BackfillRequestPreview Unavailable(string reason) => new(
        reason, "Review the request and preview again. No download was submitted.", []);

    internal static BackfillRequestPreview Present(BackfillRequest request, Response? response)
    {
        // The preview echoes dates, provider and symbols. An input or host
        // change also invalidates the displayed estimate at the view model.
        var requested = request.Symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (response is not { Symbols: { Length: > 0 } estimates } ||
            !string.Equals(request.Provider, response.Provider, StringComparison.OrdinalIgnoreCase) ||
            response.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != request.From ||
            response.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != request.To ||
            estimates.Length != requested.Count ||
            estimates.Any(e => e is null || string.IsNullOrWhiteSpace(e.Symbol) || !requested.Remove(e.Symbol)))
            return Unavailable("Preview unavailable. The response did not match the selected provider, symbols and dates.");

        var rows = estimates.Select(item => new Row(
            item.Symbol!, Count(item.EstimatedBars), Count(item.ExistingData?.FileCount), Range(item.ExistingData))).ToArray();
        var quota = response.Quota;
        var requests = quota?.ExpectedRequests is >= 0 ? $"{quota.ExpectedRequests:N0} estimated requests" : "Request estimate unavailable";
        var budget = quota?.ExceedsBudget == true ? " Estimated usage exceeds the provider budget." : "";
        var cost = quota?.ModeledCost switch
        {
            { OverageAllowed: false, ExceedsPlanAllowance: true } =>
                "The modeled plan refuses usage beyond its allowance. This request exceeds that allowance.",
            { OverageAllowed: false, MayExceedPlanAllowance: true } =>
                "This request may exceed the modeled allowance. The plan does not allow overage.",
            { IsComplete: true, IncrementalCharge: >= 0m } charge when !string.IsNullOrWhiteSpace(charge.Currency) =>
                $"Modeled additional charge {charge.Currency} {charge.IncrementalCharge.Value.ToString(CultureInfo.InvariantCulture)} under {charge.PlanName}.",
            _ => "Additional charge unavailable."
        };
        var mode = request.ResumeFromCheckpoint ? "Check retained coverage" : "Refresh range";
        return new(
            $"{response.Provider} · {request.Granularity} · {request.From} – {request.To} · {mode}. {requests}.{budget} {cost}",
            "Bar counts estimate the requested range. File dates can span gaps or include other providers. " +
            "Use retained coverage to request missing bars. Preview does not download bars or reserve quota.", rows);
    }

    private static string Count(int? count) => count is >= 0 ? $"{count:N0}" : "Unavailable";

    private static string Range(FileEvidence? files) => files switch
    {
        { FileCount: 0 } => "No matching files",
        { FileCount: > 0, ExistingFrom: { } from, ExistingTo: { } to } when from <= to =>
            FormattableString.Invariant($"{from:yyyy-MM-dd} – {to:yyyy-MM-dd}"),
        _ => "Dates unavailable"
    };
}
