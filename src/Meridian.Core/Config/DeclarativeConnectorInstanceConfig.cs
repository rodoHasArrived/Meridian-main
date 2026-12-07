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
public sealed record DeclarativeConnectorInstanceConfig(
    string InstanceId,
    string? DefinitionPath = null,
    bool Enabled = true,
    int Priority = 60,
    string? SecretReference = null,
    string Environment = "production",
    bool AllowPrivateNetwork = false,
    string? BaseUrlOverride = null);
