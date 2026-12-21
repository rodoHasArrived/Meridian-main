using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services;

/// <summary>One choice in a preset editor list: the .NET name the API expects and its label.</summary>
public sealed record CostAndFillPresetOption(string Value, string Label);

/// <summary>
/// Editor fields as typed text. The volume cap is a percentage (0 to 100) here and a 0 to 1 rate on
/// the wire; a blank commission maximum means uncapped.
/// </summary>
public sealed record CostAndFillPresetForm(
    string CommissionKind,
    string CommissionRate,
    string CommissionMinimum,
    string CommissionMaximum,
    string SlippageBasisPoints,
    string MarketImpactCoefficient,
    string VolumeCapPercent,
    string FillTiming,
    string FillConservatism);

/// <summary>Settings parsed from an editor form, or every problem that stops them being saved.</summary>
public sealed record CostAndFillPresetFormResult(CostAndFillSettingsDto? Settings, IReadOnlyList<string> Problems)
{
    public bool IsValid => Settings is not null;
}

/// <summary>
/// Client-neutral labels, parsing and error text for host cost and fill presets
/// (<c>/api/strategies/cost-and-fill-presets</c>). The browser workstation applies the same rules in
/// <c>settings-cost-and-fill-presets.form.ts</c>; keep the two aligned.
/// </summary>
public static class CostAndFillPresetPresentation
{
    public const string StaleVersionText =
        "Someone saved a newer version of this preset first. The list now shows it; review it and apply your change again.";

    public static IReadOnlyList<CostAndFillPresetOption> CommissionKinds { get; } =
    [
        new("PerShare", "Per share"),
        new("Percentage", "Percentage of notional"),
        new("Free", "No commission"),
    ];

    public static IReadOnlyList<CostAndFillPresetOption> FillTimings { get; } =
    [
        new("NextBar", "Next bar (no look-ahead)"),
        new("SameBar", "Same bar (legacy, look-ahead bias)"),
    ];

    public static IReadOnlyList<CostAndFillPresetOption> FillConservatisms { get; } =
    [
        new("Conservative", "Conservative limit and stop fills"),
        new("Optimistic", "Optimistic limit and stop fills"),
    ];

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>"$0.005 per share, $1.00 minimum", "2 bps of notional, $1.00 minimum", or "None".</summary>
    public static string FormatCommission(CostAndFillSettingsDto settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.CommissionKind switch
        {
            "Free" => "None",
            "BrokerSchedule" => settings.CommissionScheduleId is { } scheduleId
                ? $"Broker fee schedule {scheduleId} (version {settings.CommissionScheduleVersion ?? "not recorded"})"
                : "Broker fee schedule (not recorded)",
            "Percentage" => $"{Number(settings.CommissionRate)} bps of notional, {Money(settings.CommissionMinimum)} minimum",
            "PerShare" => $"{Money(settings.CommissionRate)} per share, {Money(settings.CommissionMinimum)} minimum"
                + (settings.CommissionMaximum is { } maximum ? $", {Money(maximum)} maximum" : string.Empty),
            _ => $"{HumanizeEnumName(settings.CommissionKind)} at {Number(settings.CommissionRate)}",
        };
    }

    public static string FormatSlippage(CostAndFillSettingsDto settings) => $"{Number(settings.SlippageBasisPoints)} bps";

    public static string FormatVolumeCap(decimal rate) =>
        rate > 0 ? $"Up to {Number(rate * 100)}% of each bar's volume" : "No volume cap";

    /// <summary>"Next bar, conservative limit and stop fills".</summary>
    public static string FormatFills(CostAndFillSettingsDto settings) =>
        $"{HumanizeEnumName(settings.FillTiming)}, {HumanizeEnumName(settings.FillConservatism).ToLowerInvariant()} limit and stop fills";

    /// <summary>"2026-12-02 09:00 UTC by controller: Broker slippage study".</summary>
    public static string FormatChange(CostAndFillPresetVersionDto version) =>
        $"{version.ChangedAtUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm", Invariant)} UTC by {version.ChangedBy}: {version.Reason}";

    /// <summary>"Default US equities (version 2, host default)".</summary>
    public static string OptionLabel(CostAndFillPresetDto preset) =>
        $"{preset.Name} (version {preset.Current.Version}{(preset.IsDefault ? ", host default" : string.Empty)})";

    /// <summary>Splits a .NET enum name such as "NextBar" into "Next bar".</summary>
    public static string HumanizeEnumName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "Not recorded";
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var character in value.Trim())
        {
            if (char.IsUpper(character) && current.Length > 0 && !char.IsUpper(current[^1]))
            {
                words.Add(current.ToString());
                current.Clear();
            }
            current.Append(character);
        }
        if (current.Length > 0)
            words.Add(current.ToString());
        return string.Join(' ', words.Select((word, index) => index == 0 ? word : word.ToLowerInvariant()));
    }

    public static CostAndFillPresetForm ToForm(CostAndFillSettingsDto settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new CostAndFillPresetForm(
            settings.CommissionKind,
            Number(settings.CommissionRate),
            Number(settings.CommissionMinimum),
            settings.CommissionMaximum is { } maximum ? Number(maximum) : string.Empty,
            Number(settings.SlippageBasisPoints),
            Number(settings.MarketImpactCoefficient),
            Number(settings.MaxParticipationRate * 100),
            settings.FillTiming,
            settings.FillConservatism);
    }

    /// <summary>
    /// Converts editor fields to settings, applying the bounds the server enforces so the operator sees
    /// every problem before saving. The server remains the authority.
    /// </summary>
    public static CostAndFillPresetFormResult Parse(CostAndFillPresetForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var problems = new List<string>();
        var rate = ParseNumber(form.CommissionRate, "Commission rate", problems);
        var minimum = ParseNumber(form.CommissionMinimum, "Commission minimum", problems);
        decimal? maximum = string.IsNullOrWhiteSpace(form.CommissionMaximum)
            ? null
            : ParseNumber(form.CommissionMaximum, "Commission maximum", problems);
        var slippage = ParseNumber(form.SlippageBasisPoints, "Slippage", problems);
        var impact = ParseNumber(form.MarketImpactCoefficient, "Market impact coefficient", problems);
        var volumeCap = ParseNumber(form.VolumeCapPercent, "Volume cap", problems);

        if (!CommissionKinds.Any(option => option.Value == form.CommissionKind))
            problems.Add("Choose a known commission type.");
        if (!FillTimings.Any(option => option.Value == form.FillTiming))
            problems.Add("Choose a known fill timing.");
        if (!FillConservatisms.Any(option => option.Value == form.FillConservatism))
            problems.Add("Choose a known limit and stop fill rule.");
        if (rate < 0)
            problems.Add("Commission rate cannot be negative.");
        if (minimum < 0)
            problems.Add("Commission minimum cannot be negative.");
        if (maximum is { } cap && cap < minimum)
            problems.Add("Commission maximum cannot be below the minimum.");
        if (slippage < 0)
            problems.Add("Slippage cannot be negative.");
        if (slippage > 10_000)
            problems.Add("Slippage cannot exceed 10,000 bps.");
        if (impact < 0)
            problems.Add("Market impact coefficient cannot be negative.");
        if (volumeCap is < 0 or > 100)
            problems.Add("Volume cap must be between 0 (no cap) and 100%.");

        if (problems.Count > 0)
            return new CostAndFillPresetFormResult(null, problems);
        return new CostAndFillPresetFormResult(
            new CostAndFillSettingsDto(form.CommissionKind, rate, minimum, maximum, slippage, impact, volumeCap / 100m,
                form.FillTiming, form.FillConservatism),
            problems);
    }

    /// <summary>
    /// The refusal code (<c>stale_version</c>, <c>duplicate_name</c>, ...) and reason from an error
    /// response body of the form <c>{"code": "...", "error": "..."}</c>.
    /// </summary>
    public static (string? Code, string? Error) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (null, null);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (null, body.Trim());
            var root = document.RootElement;
            var code = root.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString()
                : null;
            var error = root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.String
                ? errorElement.GetString()
                : null;
            return (code, error);
        }
        catch (JsonException)
        {
            return (null, body.Trim());
        }
    }

    /// <summary>Operator text for a failed preset request.</summary>
    public static string DescribeFailure(int statusCode, string? body, string fallback)
    {
        var (code, error) = ReadError(body);
        if (code == "stale_version")
            return StaleVersionText;
        if (!string.IsNullOrWhiteSpace(error))
            return error;
        return statusCode switch
        {
            401 => "Sign in to manage cost and fill presets.",
            403 => "Changing cost and fill presets requires the ModifyConfig permission.",
            503 => "Cost and fill presets are not available on this host.",
            _ => fallback,
        };
    }

    private static decimal ParseNumber(string raw, string label, List<string> problems)
    {
        if (decimal.TryParse(raw?.Trim(), NumberStyles.Number, Invariant, out var value))
            return value;
        problems.Add($"{label} must be a number.");
        return 0m;
    }

    private static string Number(decimal value) => value.ToString("0.############", Invariant);

    /// <summary>US dollars with two to four decimals, as the browser formats them: $0.005, $1.00.</summary>
    private static string Money(decimal value) =>
        (value < 0 ? "-$" : "$") + Math.Abs(value).ToString("#,##0.00##", Invariant);
}
