using Meridian.Contracts.Accounting.Lots;

namespace Meridian.Ledger;

/// <summary>
/// How one relief engine honours one <see cref="OpenLotReliefMethod"/>, the canonical lot-relief
/// vocabulary. Each engine-local lot enum maps to that vocabulary and declares its support with
/// this value, so a method an engine cannot honour is visible instead of silently substituted.
/// </summary>
/// <remarks>Not serialized: this is a declaration about code, not persisted state.</remarks>
public enum LotReliefMethodSupport
{
    /// <summary>The engine relieves lots exactly as the method describes.</summary>
    Supported,

    /// <summary>
    /// The engine accepts the method but relieves first-in-first-out when it lacks the input the
    /// method needs, for example a specific-identification close that names no open lot. A caller
    /// relying on the method must disclose the fallback.
    /// </summary>
    FifoFallback,

    /// <summary>The engine's vocabulary cannot express the method.</summary>
    Unsupported,
}
