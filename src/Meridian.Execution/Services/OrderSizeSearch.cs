using System.Globalization;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>
/// Looks for a smaller size of a blocked single-leg ticket that passes every pre-trade check, by
/// re-running the observation-only preview. It reserves, parks, dispatches and records nothing, and
/// what it returns grants no authority: the ticket must be previewed again at the new size.
/// <para>
/// Rules need not be monotonic in size, so a returned size is always one that was itself checked in
/// full, last, and passed. It is called the largest only when every size above it was checked too.
/// </para>
/// </summary>
public static class OrderSizeSearch
{
    /// <summary>The most previews one search runs, including the first and the final confirmation.</summary>
    public const int MaxEvaluations = 18;

    /// <summary>
    /// The refusals a smaller order can answer. Anything else (a stale quote, a halt, a rule that could
    /// not measure the order) is not about size, and a rule added later is not assumed to be.
    /// </summary>
    internal static readonly IReadOnlySet<string> SizeCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ORDER_NOTIONAL_EXCEEDED",
        "ORDER_NOTIONAL_ESCALATED",
        "FAT_FINGER_QUANTITY_EXCEEDED",
        "POSITION_LIMIT_EXCEEDED",
        "POSITION_LIMIT_ESCALATED",
        "GROSS_EXPOSURE_EXCEEDED",
        "SYMBOL_CONCENTRATION_EXCEEDED",
        "BROKER_BUYING_POWER_EXCEEDED"
    };

    // The configured broker ceiling reports a breach and "could not be measured" under one code, and
    // the admission check repeats it beside the open-order ceiling. Only the breach is about size.
    private const string BrokerNotionalBreach = "Order notional exceeds";
    private static readonly HashSet<string> BrokerLimitCodes = new(["BROKERAGE_NOTIONAL_LIMIT", "BROKERAGE_ADMISSION_LIMIT"], StringComparer.Ordinal);

    // Always present: fees are not known before the broker charges them, at any size.
    private const string FeesUnknownCode = "FEES_UNKNOWN";

    // A broker's permission for the account. A simulated account has no broker to grant one, so there it
    // is not an unknown rule; behind a broker connection it is, and no size is offered.
    private const string PermissionUnknownCode = "ACCOUNT_PERMISSION_UNKNOWN";

    // Remarks from a rule that ran and passed the order, such as "approaching the cap". They do not stop
    // the size passing; they are repeated with it.
    private static readonly HashSet<string> PassedWithRemarkCodes = new(["RISK_OBSERVED", "RISK_WARNING", "DRAWDOWN_REDUCTION_ADMITTED"], StringComparer.Ordinal);

    // A rule set to advise only, refusing without a code of its own. The order can still be sent, but it
    // did not pass that rule.
    private const string AdvisoryRefusalCode = "RISK_REJECTED";

    private enum Verdict { Passes, TooLarge, NotAboutSize }

    /// <param name="Text">The remarks on a size that passes, or why the check is not about size.</param>
    /// <param name="Submittable">True when only advisory rules refused a size, so it can still be sent.</param>
    private readonly record struct Judgement(Verdict Verdict, string? Text = null, bool Submittable = false);

    /// <param name="simulated">
    /// True only when orders are filled by the local simulator, which has no broker account behind it.
    /// </param>
    public static async Task<OrderSizeSuggestion> FindAsync(
        IOrderPreviewService preview, OrderRequest request, bool simulated, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(request);
        var evaluations = 0;

        OrderSizeSuggestion Result(string status, string detail, decimal? quantity = null, bool largest = false) =>
            new(status, Exact(request.Quantity), quantity is { } size ? Exact(size) : null, largest, evaluations, detail);
        OrderSizeSuggestion NotOffered(string detail) => Result("NotOffered", detail);

        if (request.Legs is { Count: > 0 } || request.OptionContract is not null)
            return NotOffered("Sizes are suggested for single-leg share orders only.");
        if (request.Quantity <= 0m || BrokerNotionalMetadata.TryRead(request.Metadata, request.Quantity) is not null)
            return NotOffered("Sizes are suggested only for orders entered as a number of shares.");

        async Task<Judgement> EvaluateAsync(decimal quantity)
        {
            ct.ThrowIfCancellationRequested();
            evaluations++;
            return Judge(await preview.PreviewAsync(request with { Quantity = quantity }, ct).ConfigureAwait(false), simulated);
        }

        var first = await EvaluateAsync(request.Quantity).ConfigureAwait(false);
        if (first.Verdict == Verdict.Passes)
            return NotOffered("The size you entered passes every check now. Run the checks again.");
        if (first.Verdict == Verdict.NotAboutSize)
            return NotOffered($"A smaller size would not settle this: {first.Text}");

        // Work in the precision the operator typed: whole shares unless they entered a fraction.
        var step = Step(request.Quantity);
        var failing = decimal.Floor(request.Quantity / step);
        var passing = 0m;
        var refused = 1; // The requested size itself.
        var advisoryOnly = first.Submittable;
        while (failing - passing > 1m && evaluations < MaxEvaluations - 1)
        {
            var middle = passing + decimal.Floor((failing - passing) / 2m);
            var checkedSize = await EvaluateAsync(middle * step).ConfigureAwait(false);
            if (checkedSize.Verdict == Verdict.NotAboutSize)
                return NotOffered($"The checks could not be completed at a smaller size: {checkedSize.Text}");
            if (checkedSize.Verdict == Verdict.Passes)
            {
                passing = middle;
            }
            else
            {
                failing = middle;
                refused++;
                advisoryOnly |= checkedSize.Submittable;
            }
        }

        var advisory = advisoryOnly
            ? " Some sizes checked are over an advisory limit only: they can be sent, with a warning." : string.Empty;
        if (passing == 0m)
        {
            return Result("NoneFound",
                $"None of the {evaluations} sizes checked passed every rule. A size that was not checked could still pass.{advisory}");
        }

        // Prices and positions move while sizes are checked, so the answer is the last thing checked.
        var candidate = passing * step;
        var confirmed = await EvaluateAsync(candidate).ConfigureAwait(false);
        if (confirmed.Verdict != Verdict.Passes)
            return NotOffered("Prices or positions changed while sizes were being checked. Try again.");

        // Each refused size was a different one above the candidate, so equal counts mean none was skipped.
        var largest = refused == decimal.Floor(request.Quantity / step) - passing;
        var remark = confirmed.Text is { } text ? $" It passes with a warning: {text}" : string.Empty;
        return Result("Found", (largest
            ? $"The largest size that passes every rule right now, in steps of {Exact(step)}, up to the one you entered."
            : "A size that passes every rule right now. A larger one may also pass.") + remark + advisory, candidate, largest);
    }

    private static Judgement Judge(OrderPreviewResult result, bool simulated)
    {
        var submittable = result is { CanSubmit: true, RequiresApproval: false };
        var tooLarge = false;
        List<string>? remarks = null;
        foreach (var check in result.Checks)
        {
            if (check.Status == "passed" || check is { Status: "warning", Code: FeesUnknownCode })
                continue;
            if (simulated && check is { Status: "warning", Code: PermissionUnknownCode })
                continue;
            if (check.Status == "warning" && PassedWithRemarkCodes.Contains(check.Code))
            {
                (remarks ??= []).Add(check.Message);
                continue;
            }

            var aboutSize = SizeCodes.Contains(check.Code)
                || BrokerLimitCodes.Contains(check.Code) && check.Message.StartsWith(BrokerNotionalBreach, StringComparison.Ordinal);
            // Any other warning means something could not be established.
            if (!aboutSize && check is not { Status: "warning", Code: AdvisoryRefusalCode })
                return new(Verdict.NotAboutSize, check.Message);
            tooLarge = true;
        }

        if (tooLarge)
            return new(Verdict.TooLarge, Submittable: submittable);
        // Nothing objected, so every part of the evaluation must also have run and measured shares.
        return submittable && result.Impact?.Unit == "shares"
            && result.Checks.Any(static check => check is { Code: "RISK_CHECKED", Status: "passed" })
                ? new(Verdict.Passes, remarks is null ? null : string.Join(" ", remarks.Distinct(StringComparer.Ordinal)))
                : new(Verdict.NotAboutSize, "the checks did not establish this order in shares.");
    }

    private static decimal Step(decimal quantity)
    {
        var step = 1m;
        while (decimal.Remainder(quantity, step) != 0m)
            step /= 10m;
        return step;
    }

    private static string Exact(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);
}
