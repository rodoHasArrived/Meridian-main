using System.Globalization;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>One condition found in an instance's retained receipts.</summary>
/// <param name="Code">
/// Stable signal code: <c>shape-drift</c>, <c>configuration-regression</c>,
/// <c>authentication-failing</c>, <c>throttled</c>, <c>transport-failing</c>,
/// <c>high-refusal-rate</c>, <c>unresolved-instruments</c> or <c>stale</c>.
/// </param>
/// <param name="Severity"><c>warning</c> or <c>critical</c>.</param>
/// <param name="Detail">Explanation safe to show an operator.</param>
/// <param name="ReceiptId">The receipt that shows the condition, when one does.</param>
public sealed record DeclarativeHealthSignal(string Code, string Severity, string Detail, string? ReceiptId = null);

/// <summary>
/// Health of one declarative provider instance, derived only from its retained acquisition
/// receipts. It describes what acquisitions showed; it never contacts the provider, so it spends
/// no vendor quota and cannot be faked by a provider answering a probe differently.
/// </summary>
/// <param name="InstanceId">Instance assessed.</param>
/// <param name="Status">
/// <c>no-evidence</c> (no retained receipt), <c>healthy</c>, <c>degraded</c> (the latest
/// acquisition admitted data but a signal needs attention) or <c>failing</c> (the latest
/// acquisitions admitted nothing because of the instance or its provider).
/// </param>
/// <param name="ReceiptsConsidered">Receipts in the assessment window.</param>
/// <param name="ConsecutiveFailures">Most recent receipts in a row that were refused or failed.</param>
/// <param name="RowsReceived">Rows the provider returned across the window.</param>
/// <param name="RowsAdmitted">Bars admitted across the window.</param>
/// <param name="RowsRefused">Rows refused across the window (row-level refusals only).</param>
/// <param name="RefusalRate">Refused rows over received rows, or null when nothing was received.</param>
/// <param name="LastReceiptUtc">When the newest receipt was retained.</param>
/// <param name="LastAdmittedUtc">When an acquisition last admitted at least one bar.</param>
/// <param name="LastOutcome">Outcome of the newest receipt.</param>
/// <param name="RejectionsByCode">Refusal counts per reason code across the window.</param>
/// <param name="Signals">Conditions needing attention, most severe first.</param>
/// <param name="UnverifiableEntries">Retained entries that failed their integrity check and were not considered.</param>
/// <param name="PartialAcquisitions">
/// Acquisitions in the window that admitted bars but were explicitly partial (some rows refused or
/// some sessions never requested). Reported for diagnostics; it does not change the status.
/// </param>
public sealed record DeclarativeInstanceHealthAssessment(
    string InstanceId,
    string Status,
    int ReceiptsConsidered,
    int ConsecutiveFailures,
    long RowsReceived,
    long RowsAdmitted,
    long RowsRefused,
    decimal? RefusalRate,
    DateTimeOffset? LastReceiptUtc,
    DateTimeOffset? LastAdmittedUtc,
    string? LastOutcome,
    IReadOnlyDictionary<string, int> RejectionsByCode,
    IReadOnlyList<DeclarativeHealthSignal> Signals,
    int UnverifiableEntries = 0,
    int PartialAcquisitions = 0);

/// <summary>Thresholds for <see cref="DeclarativeInstanceHealth.Assess"/>.</summary>
/// <param name="Window">Newest receipts considered.</param>
/// <param name="FailingAfterConsecutiveFailures">Consecutive refused or failed acquisitions that make an instance failing.</param>
/// <param name="RefusalRateWarning">Row refusal rate across the window that raises <c>high-refusal-rate</c>.</param>
/// <param name="StaleAfter">Age of the last admitting acquisition that raises <c>stale</c>; null disables the signal.</param>
public sealed record DeclarativeInstanceHealthOptions(
    int Window = 50,
    int FailingAfterConsecutiveFailures = 3,
    decimal RefusalRateWarning = 0.05m,
    TimeSpan? StaleAfter = null)
{
    /// <summary>Default thresholds.</summary>
    public static DeclarativeInstanceHealthOptions Default { get; } = new();
}

/// <summary>
/// Derives instance health and drift signals from retained acquisition receipts.
/// </summary>
/// <remarks>
/// Drift is attributed, not guessed: structural refusals (malformed response, missing field,
/// unreadable date, non-numeric value) that follow a clean acquisition under the <em>same</em>
/// definition and instance revision mean the provider changed its response (<c>shape-drift</c>).
/// The same refusals after the instance revision changed point at Meridian's own configuration
/// (<c>configuration-regression</c>). Receipts remain observations about acquisition; nothing here
/// changes stored bars, routing priority or any accounting record.
/// </remarks>
public static class DeclarativeInstanceHealth
{
    /// <summary>Refusal codes that mean the response no longer has the declared shape.</summary>
    public static IReadOnlySet<string> StructuralCodes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "malformed-response", "missing-field", "invalid-date", "non-numeric"
    };

    /// <summary>Receipt outcomes in which nothing was admitted because of the instance or its provider.</summary>
    public static bool IsFailure(string outcome) => outcome is "rejected" or "failed";

    /// <summary>Assesses one instance from its receipts (any order).</summary>
    public static DeclarativeInstanceHealthAssessment Assess(
        string instanceId,
        IEnumerable<DeclarativeAcquisitionReceipt> receipts,
        DateTimeOffset now,
        DeclarativeInstanceHealthOptions? options = null,
        int unverifiableEntries = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(receipts);
        options ??= DeclarativeInstanceHealthOptions.Default;
        if (options.Window < 1 || options.FailingAfterConsecutiveFailures < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Window and failure threshold must be positive.");

        var window = receipts
            .Where(r => string.Equals(r.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static r => r.ReceivedAtUtc)
            .ThenBy(static r => r.ReceiptId, StringComparer.Ordinal)
            .TakeLast(options.Window)
            .ToArray();
        var empty = new Dictionary<string, int>(StringComparer.Ordinal);
        if (window.Length == 0)
            return new(instanceId, "no-evidence", 0, 0, 0, 0, 0, null, null, null, null, empty, [], unverifiableEntries);

        var byCode = new SortedDictionary<string, int>(StringComparer.Ordinal);
        long received = 0, admitted = 0, refused = 0;
        foreach (var receipt in window)
        {
            received += receipt.RowsReceived;
            admitted += receipt.RowsAdmitted;
            foreach (var (code, count) in receipt.RejectionsByCode)
            {
                byCode[code] = byCode.TryGetValue(code, out var existing) ? existing + count : count;
                if (IsRowLevel(code))
                    refused += count;
            }
        }

        var consecutive = 0;
        for (var i = window.Length - 1; i >= 0 && IsFailure(window[i].Outcome); i--)
            consecutive++;

        var latest = window[^1];
        var lastAdmitting = window.LastOrDefault(static r => r.RowsAdmitted > 0);
        decimal? refusalRate = received == 0 ? null : Math.Round((decimal)refused / received, 4);
        var signals = new List<DeclarativeHealthSignal>();

        AddDriftSignal(window, signals);
        if (latest.Outcome == "failed")
            signals.Add(TransportSignal(latest));
        if (refusalRate is { } rate && rate > options.RefusalRateWarning)
            signals.Add(new("high-refusal-rate", "warning",
                $"{refused} of {received} rows ({rate.ToString("P1", CultureInfo.InvariantCulture)}) were refused across the last {window.Length} acquisitions."));
        var unresolved = window.Count(static r => r.RejectionsByCode.ContainsKey("unresolved-instrument"));
        if (unresolved > 0)
            signals.Add(new("unresolved-instruments", "warning",
                $"{unresolved} of the last {window.Length} acquisitions asked for sessions this instance has no provider identifier for."));
        if (options.StaleAfter is { } staleAfter && (lastAdmitting is null || now - lastAdmitting.ReceivedAtUtc > staleAfter))
            signals.Add(new("stale", "warning", lastAdmitting is null
                ? "No retained acquisition in the window admitted any bar."
                : $"The last acquisition that admitted bars was at {lastAdmitting.ReceivedAtUtc:O}, more than {staleAfter.TotalHours:0.#} hours ago."));

        var status = consecutive >= options.FailingAfterConsecutiveFailures || (IsFailure(latest.Outcome) && lastAdmitting is null)
            ? "failing"
            : IsFailure(latest.Outcome) || signals.Count > 0 ? "degraded"
            : "healthy";
        if (status == "failing" && consecutive > 0)
            signals.Insert(0, new("consecutive-failures", "critical",
                $"The last {consecutive} acquisition(s) admitted nothing; latest outcome '{latest.Outcome}'.", latest.ReceiptId));

        var ordered = signals
            .OrderBy(static s => s.Severity == "critical" ? 0 : 1)
            .ToArray();
        return new(instanceId, status, window.Length, consecutive, received, admitted, refused, refusalRate,
            latest.ReceivedAtUtc, lastAdmitting?.ReceivedAtUtc, latest.Outcome,
            new Dictionary<string, int>(byCode, StringComparer.Ordinal), ordered, unverifiableEntries,
            window.Count(static r => r.Outcome == "partial"));
    }

    /// <summary>
    /// Finds the newest receipt with structural refusals and attributes it: provider drift when an
    /// earlier clean acquisition used the same revisions, configuration regression when the
    /// instance revision changed since the last clean acquisition.
    /// </summary>
    private static void AddDriftSignal(IReadOnlyList<DeclarativeAcquisitionReceipt> window, List<DeclarativeHealthSignal> signals)
    {
        var newestStructural = -1;
        for (var i = window.Count - 1; i >= 0; i--)
        {
            if (HasStructuralRefusal(window[i]))
            {
                newestStructural = i;
                break;
            }
        }

        if (newestStructural < 0)
            return;

        var drifted = window[newestStructural];
        // A clean acquisition after the drift means the condition has passed.
        for (var i = newestStructural + 1; i < window.Count; i++)
        {
            if (IsClean(window[i]))
                return;
        }

        DeclarativeAcquisitionReceipt? lastClean = null;
        for (var i = newestStructural - 1; i >= 0; i--)
        {
            if (IsClean(window[i]))
            {
                lastClean = window[i];
                break;
            }
        }

        if (lastClean is null)
            return; // Never worked in the window: reported through failures, not as drift.

        var codes = string.Join(", ", drifted.RejectionsByCode.Keys.Where(StructuralCodes.Contains).Order(StringComparer.Ordinal));
        var severity = IsFailure(drifted.Outcome) ? "critical" : "warning";
        if (string.Equals(lastClean.InstanceRevision, drifted.InstanceRevision, StringComparison.Ordinal))
            signals.Add(new("shape-drift", severity,
                $"The provider's response no longer matches definition revision {Short(drifted.DefinitionRevision)} ({codes}); the same revision acquired cleanly at {lastClean.ReceivedAtUtc:O}. Review the provider's change before editing the mappings.",
                drifted.ReceiptId));
        else
            signals.Add(new("configuration-regression", severity,
                $"Refusals ({codes}) started after the instance revision changed from {Short(lastClean.InstanceRevision)} to {Short(drifted.InstanceRevision)}. Compare the two retained revisions.",
                drifted.ReceiptId));
    }

    private static DeclarativeHealthSignal TransportSignal(DeclarativeAcquisitionReceipt latest)
    {
        if (latest.RejectionsByCode.ContainsKey("authentication-failed"))
            return new("authentication-failing", "critical",
                "The provider refused the instance's credential on the latest acquisition. Rotate or re-supply the secret; the value is never shown here.", latest.ReceiptId);
        if (latest.RejectionsByCode.ContainsKey("throttled"))
            return new("throttled", "warning",
                "The provider throttled the latest acquisition. Check the definition's rate limit against the vendor's plan.", latest.ReceiptId);
        return new("transport-failing", "warning",
            "The latest acquisition failed before a response could be admitted (HTTP error or timeout).", latest.ReceiptId);
    }

    private static bool HasStructuralRefusal(DeclarativeAcquisitionReceipt receipt)
        => receipt.RejectionsByCode.Keys.Any(StructuralCodes.Contains);

    private static bool IsClean(DeclarativeAcquisitionReceipt receipt)
        => receipt.RowsAdmitted > 0 && !HasStructuralRefusal(receipt);

    private static bool IsRowLevel(string code)
        => code is not ("unresolved-instrument" or "malformed-response") && !DeclarativeAcquisitionFailureCodes.All.Contains(code);

    private static string Short(string revision)
        => revision.StartsWith("sha256:", StringComparison.Ordinal) && revision.Length > 19 ? revision[..19] : revision;
}

/// <summary>
/// Refusal codes for acquisitions that failed before any response could be admitted. Receipts
/// with these codes have the outcome <c>failed</c>.
/// </summary>
public static class DeclarativeAcquisitionFailureCodes
{
    /// <summary>The provider refused the instance's credential (401/403).</summary>
    public const string AuthenticationFailed = "authentication-failed";

    /// <summary>The provider throttled the request (429 or a retry-after back-off).</summary>
    public const string Throttled = "throttled";

    /// <summary>The request did not complete within the definition's timeout.</summary>
    public const string Timeout = "timeout";

    /// <summary>Any other HTTP or network failure.</summary>
    public const string TransportFailed = "transport-failed";

    /// <summary>Every failure code.</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        AuthenticationFailed, Throttled, Timeout, TransportFailed
    };
}
