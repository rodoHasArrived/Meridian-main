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
}
