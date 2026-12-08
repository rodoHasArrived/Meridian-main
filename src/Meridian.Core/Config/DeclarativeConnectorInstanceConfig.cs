namespace Meridian.Core.Config;

/// <summary>
/// One independently identified provider instance backed by a declarative connector definition.
/// Several instances may use the same definition with different credentials, environments,
/// priorities or base addresses.
/// </summary>
/// <param name="InstanceId">
/// Stable provider-instance identity (lower-case letters, digits, hyphens). It is the provider
/// name used by backfill routing and the <c>Source</c> recorded on every admitted bar, so keep it
/// unchanged across restarts. It may not reuse a built-in provider ID.
/// </param>
/// <param name="DefinitionPath">Path to the definition JSON. A relative path resolves against the working directory.</param>
/// <param name="Enabled">Disabled instances are excluded from new requests; bars they already wrote are untouched.</param>
/// <param name="Priority">Backfill fallback order (lower is tried first).</param>
/// <param name="SecretReference">Overrides the definition's secret reference, so instances can use different credentials.</param>
/// <param name="Environment">Label recorded in provenance, for example production, sandbox or paper.</param>
/// <param name="AllowPrivateNetwork">
/// Operator permission to reach loopback, private or link-local addresses (for local test
/// servers). It cannot be granted by a shareable definition.
/// </param>
/// <param name="BaseUrlOverride">Replaces the definition's base URL for this instance, for example a sandbox host.</param>
/// <param name="InstrumentMap">
/// Effective-dated canonical-to-provider identifier windows for this instance. A canonical symbol
/// with any window is authoritative: sessions outside its windows are reported unresolved, never
/// requested under the canonical symbol.
/// </param>
/// <param name="UnmappedInstruments">
/// <c>passThrough</c> (default) presents a canonical symbol with no window unchanged;
/// <c>refuse</c> answers such requests with an explicit unresolved outcome.
/// </param>
/// <param name="PermittedUses">
/// Uses the operator's licence covers: <c>research</c>, <c>backtest</c>, <c>display</c>,
/// <c>redistribution</c>, <c>valuation</c>. When omitted, internal use only (research, backtest,
/// display) is assumed by source resolution.
/// </param>
/// <param name="InstrumentSource">
/// <c>configuration</c> (default) uses only <paramref name="InstrumentMap"/>. <c>securityMaster</c>
/// also loads provider-symbol identifiers recorded in Security Master for this instance or its
/// connector at acquisition time; a conflict with configured windows is refused, not reconciled.
/// </param>
public sealed record DeclarativeConnectorInstanceConfig(
    string InstanceId,
    string? DefinitionPath = null,
    bool Enabled = true,
    int Priority = 60,
    string? SecretReference = null,
    string Environment = "production",
    bool AllowPrivateNetwork = false,
    string? BaseUrlOverride = null,
    DeclarativeInstrumentMappingConfig[]? InstrumentMap = null,
    string? UnmappedInstruments = null,
    string[]? PermittedUses = null,
    string? InstrumentSource = null);

/// <summary>One effective-dated identifier window of a declarative provider instance.</summary>
/// <param name="CanonicalSymbol">Meridian symbol requested by consumers.</param>
/// <param name="ProviderSymbol">Identifier the provider uses for it in this window.</param>
/// <param name="EffectiveFrom">First session (<c>yyyy-MM-dd</c>), or null for unbounded.</param>
/// <param name="EffectiveTo">Last session (<c>yyyy-MM-dd</c>), or null for unbounded.</param>
public sealed record DeclarativeInstrumentMappingConfig(
    string CanonicalSymbol,
    string ProviderSymbol,
    string? EffectiveFrom = null,
    string? EffectiveTo = null);
