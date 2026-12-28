using Meridian.Execution.Logging;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;

namespace Meridian.Execution;

/// <summary>
/// Default <see cref="ISecurityMasterGate"/> implementation that uses <see cref="ISecurityResolver"/>
/// to look up the symbol in the Security Master.
/// </summary>
public sealed class SecurityMasterGate : ISecurityMasterGate
{
    private readonly ISecurityResolver _resolver;
    private readonly ILogger<SecurityMasterGate> _logger;

    public SecurityMasterGate(ISecurityResolver resolver, ILogger<SecurityMasterGate> logger)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // A host may share the original gate between a broker and a native paper session.
    // Bind the paper identifier convention without changing the broker's ticker contract.
    private bool CheckOccFirst { get; init; }

    internal SecurityMasterGate ForPaperOrders() => new(_resolver, _logger) { CheckOccFirst = true };

    internal static bool IsOccSymbol(string symbol) =>
        SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, symbol, out _);

    // One effective instant for both kinds. An inactive or disputed contract must never be
    // replaced by a matching ticker, even if the ticker itself has just one active owner.
    internal static async Task<SecurityCanonicalResolution> ResolveActiveSymbolAsync(
        ISecurityResolver resolver, string symbol, bool checkOccFirst, CancellationToken ct)
    {
        var at = DateTimeOffset.UtcNow;
        if (checkOccFirst && IsOccSymbol(symbol))
        {
            var contract = await ResolveAsync(SecurityIdentifierKind.OccOptionSymbol).ConfigureAwait(false);
            if (contract.Status != SecurityResolutionStatus.NotFound)
                return contract;
        }

        return await ResolveAsync(SecurityIdentifierKind.Ticker).ConfigureAwait(false);

        Task<SecurityCanonicalResolution> ResolveAsync(SecurityIdentifierKind kind) =>
            resolver.ResolveCanonicalAsync(new ResolveSecurityRequest(kind, symbol, null, at, ActiveOnly: true), ct);
    }

    /// <inheritdoc />
    public async Task<SecurityMasterGateResult> CheckAsync(string symbol, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return new SecurityMasterGateResult(false, "Symbol must not be empty.");
        }

        var resolution = await ResolveActiveSymbolAsync(_resolver, symbol, CheckOccFirst, ct).ConfigureAwait(false);

        switch (resolution.Status)
        {
            case SecurityResolutionStatus.Resolved:
                return new SecurityMasterGateResult(true)
                {
                    SecurityId = resolution.SecurityId is { } id && id != Guid.Empty ? id : null
                };

            case SecurityResolutionStatus.Ambiguous:
                var candidates = string.Join(", ", resolution.CandidateSecurityIds);
                _logger.LogWarning(
                    "Security Master gate: symbol '{Symbol}' is claimed by several active securities ({Candidates})",
                    LogSanitizer.Sanitize(symbol),
                    candidates);
                return new SecurityMasterGateResult(
                    false,
                    $"Symbol '{symbol}' is ambiguous: it is claimed by more than one active security ({candidates}). Resolve the duplicate in the Security Master before trading it.");

            case SecurityResolutionStatus.Inactive:
                _logger.LogWarning("Security Master gate: symbol '{Symbol}' resolves only to inactive securities", LogSanitizer.Sanitize(symbol));
                return new SecurityMasterGateResult(
                    false,
                    $"Symbol '{symbol}' is registered in the Security Master but no longer active.");

            default:
                _logger.LogWarning("Security Master gate: symbol '{Symbol}' not found", LogSanitizer.Sanitize(symbol));
                return new SecurityMasterGateResult(
                    false,
                    $"Symbol '{symbol}' is not registered as an active security in the Security Master.");
        }
    }
}
