using System.Text.Json.Serialization;

namespace Meridian.Contracts.Domain.Models;

/// <summary>Whether the numeric volume fields describe a trade quantity.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VolumeAvailability>))]
public enum VolumeAvailability : byte
{
    /// <summary>Use the numeric value, including zero. Preserves the interpretation of unmarked legacy bars.</summary>
    Available = 0,
    /// <summary>Trade volume applies but the source did not establish it.</summary>
    Unavailable = 1,
    /// <summary>The measurement does not represent trades, for example quote activity.</summary>
    NotApplicable = 2
}
