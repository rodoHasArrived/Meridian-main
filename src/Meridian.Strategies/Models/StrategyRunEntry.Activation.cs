using System.Text.Json.Serialization;

namespace Meridian.Strategies.Models;

public sealed partial record StrategyRunEntry
{
    /// <summary>
    /// The last engine activation retained for this run, or null when none was. It outlives later
    /// lifecycle events such as a deferred restart, so the next activation can tell that the run
    /// was active before and name what came before it. Not part of the run's inputs or their hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastActivationId { get; init; }

    /// <summary>
    /// The fall at which this run was last paused for passing its loss tolerance, or null when it
    /// never was. Whoever resumes the run accepts that fall, so only a larger one pauses it again.
    /// Not part of the run's inputs or their hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? LossTolerancePausedAtFall { get; init; }
}
