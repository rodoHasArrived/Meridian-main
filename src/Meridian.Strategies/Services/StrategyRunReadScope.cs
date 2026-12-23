namespace Meridian.Strategies.Services;

/// <summary>
/// Trusted tenant and company boundary for strategy-run visibility, from the workstation endpoint
/// down to the run repository.
/// </summary>
/// <remarks>
/// A non-null instance means the caller is operating in a scoped workstation context even when
/// one of the identifiers is missing. Missing identifiers fail closed for retained scoped runs,
/// while legacy runs that declared neither identifier remain visible for compatibility. A
/// <see langword="null"/> scope is the unscoped compatibility read, which sees legacy runs only.
/// </remarks>
public sealed record StrategyRunReadScope(string? TenantId, string? CompanyId);
