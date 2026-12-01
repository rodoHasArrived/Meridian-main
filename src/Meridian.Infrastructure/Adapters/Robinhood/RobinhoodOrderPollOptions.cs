namespace Meridian.Infrastructure.Adapters.Robinhood;

/// <summary>
/// Controls how <see cref="RobinhoodBrokerageGateway"/> observes working orders. Robinhood has no
/// order stream, so the interval is the worst-case delay between an execution and its report.
/// </summary>
public sealed record RobinhoodOrderPollOptions
{
    /// <summary>Configuration key for <see cref="Enabled"/>.</summary>
    public const string EnabledKey = "ROBINHOOD_ORDER_POLL_ENABLED";

    /// <summary>Configuration key for <see cref="Interval"/>, in seconds.</summary>
    public const string IntervalSecondsKey = "ROBINHOOD_ORDER_POLL_INTERVAL_SECONDS";

    /// <summary>Configuration key for <see cref="MaxOrdersPerCycle"/>.</summary>
    public const string MaxOrdersPerCycleKey = "ROBINHOOD_ORDER_POLL_MAX_ORDERS_PER_CYCLE";

    /// <summary>Configuration key for <see cref="StaleAfter"/>, in seconds.</summary>
    public const string StaleAfterSecondsKey = "ROBINHOOD_ORDER_POLL_STALE_AFTER_SECONDS";

    /// <summary>
    /// When false no background poll runs, later fills are not observed, and the gateway does
    /// not refuse orders for lack of observation.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Delay between poll cycles while the broker is answering normally.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Most orders read in one cycle; the least recently read go first.</summary>
    public int MaxOrdersPerCycle { get; init; } = 50;

    /// <summary>
    /// How long the gateway may go without a completed poll cycle before it refuses new orders
    /// and replacements. Cancellations are never refused.
    /// </summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest delay between cycles after repeated throttling or failures.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Options with the background poll turned off.</summary>
    public static RobinhoodOrderPollOptions Disabled { get; } = new() { Enabled = false };

    /// <summary>Reads the options from named configuration values, keeping defaults for absent ones.</summary>
    public static RobinhoodOrderPollOptions FromConfiguration(Func<string, string?> getValue)
    {
        ArgumentNullException.ThrowIfNull(getValue);
        var options = new RobinhoodOrderPollOptions();
        if (getValue(EnabledKey) is { Length: > 0 } enabled)
            options = options with
            {
                Enabled = bool.TryParse(enabled, out var parsed)
                    ? parsed
                    : throw new InvalidOperationException($"{EnabledKey} must be true or false.")
            };
        if (getValue(IntervalSecondsKey) is { Length: > 0 } interval)
            options = options with
            {
                Interval = double.TryParse(interval, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                    && seconds > 0 && seconds <= 3600
                    ? TimeSpan.FromSeconds(seconds)
                    : throw new InvalidOperationException($"{IntervalSecondsKey} must be a number of seconds between 0 and 3600.")
            };
        if (getValue(MaxOrdersPerCycleKey) is { Length: > 0 } ceiling)
            options = options with
            {
                MaxOrdersPerCycle = int.TryParse(ceiling, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var count) && count > 0
                    ? count
                    : throw new InvalidOperationException($"{MaxOrdersPerCycleKey} must be a positive whole number.")
            };
        if (getValue(StaleAfterSecondsKey) is { Length: > 0 } stale)
            options = options with
            {
                StaleAfter = double.TryParse(stale, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var staleSeconds)
                    && staleSeconds > 0 && staleSeconds <= 86400
                    ? TimeSpan.FromSeconds(staleSeconds)
                    : throw new InvalidOperationException($"{StaleAfterSecondsKey} must be a number of seconds between 0 and 86400.")
            };
        // A window shorter than the interval would refuse every order between two healthy cycles.
        if (options.StaleAfter < options.Interval)
            throw new InvalidOperationException($"{StaleAfterSecondsKey} cannot be shorter than {IntervalSecondsKey}.");
        return options.Validate();
    }

    internal RobinhoodOrderPollOptions Validate()
    {
        if (Interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Interval), "The poll interval must be positive.");
        if (MaxOrdersPerCycle <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxOrdersPerCycle), "The per-cycle order ceiling must be positive.");
        if (StaleAfter < Interval)
            throw new ArgumentOutOfRangeException(nameof(StaleAfter), "The staleness window cannot be shorter than the interval.");
        if (MaxBackoff < Interval)
            throw new ArgumentOutOfRangeException(nameof(MaxBackoff), "The maximum backoff cannot be shorter than the interval.");
        return this;
    }
}

/// <summary>
/// Outcome of one poll cycle. <see cref="Interrupted"/> names why the cycle ended early
/// (throttling, an authorization failure or a transport failure); null means it completed.
/// </summary>
internal sealed record RobinhoodOrderPollCycle(int OrdersRead, int ReportsPublished, string? Interrupted);
