using System.Collections.Frozen;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>Routes a calculated period after source selection and before valid-time stitching and receipt capture.</summary>
public sealed class InstrumentProjectionRegistry
{
    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.OrdinalIgnoreCase);

    public InstrumentProjectionRegistry(IEnumerable<IInstrumentProjectionModule> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        foreach (var module in modules)
        {
            var key = module.AssetClass;
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            var supported = module.SupportedSources.ToFrozenSet();
            if (key.Trim() != key || supported.Count == 0 ||
                supported.Any(kind => kind is not (StructuredCashFlowSourceKind.CalculatedBullet or StructuredCashFlowSourceKind.CalculatedSinker)))
            {
                throw new ArgumentException($"Invalid calculated source declaration for '{key}'.", nameof(modules));
            }

            if (!_registrations.TryAdd(key, new Registration(module, supported)))
            {
                throw new ArgumentException($"Duplicate instrument calculator for '{key}'.", nameof(modules));
            }
        }
    }

    internal static InstrumentProjectionRegistry Default { get; } = new([new BondInstrumentModule()]);

    // Retained contexts pin a specific model version. A compiled calculator is not
    // automatically a replay model, even if it supports the same source kind.
    internal SecurityCashFlowBlockerDto? CaptureBlocker(string assetClass, StructuredCashFlowSourceKind source)
    {
        if (!_registrations.TryGetValue(assetClass, out var registration))
            return null;
        if (!registration.Sources.Contains(source))
            return Unsupported(assetClass, source);
        return registration.Module is BondInstrumentModule ? null
            : new("InstrumentReplayUnavailable", $"No retained calculation model is registered for {assetClass}.");
    }

    private static SecurityCashFlowBlockerDto Unsupported(string assetClass, StructuredCashFlowSourceKind source)
        => new("UnsupportedInstrumentTreatment", $"{assetClass} does not support {source} through this calculator.");

    internal StructuredCashFlowProjectionDto Project(InstrumentProjectionInput input)
    {
        var security = input.Security;
        if (!_registrations.TryGetValue(security.AssetClass, out var registration))
        {
            // Keep the established behavior for asset classes outside the pilot.
            return SecurityMasterCashFlowService.ProjectCurrentSchedule(input);
        }

        StructuredCashFlowProjectionDto Blocked(string code, string reason)
            => new(security.SecurityId, input.SourceKind, input.Scenario, input.AsOf, [], input.Staleness,
                input.SourceLastUpdatedUtc, BlockedReason: reason)
            { Blocker = new(code, reason) };

        if (!registration.Sources.Contains(input.SourceKind))
        {
            var blocker = Unsupported(security.AssetClass, input.SourceKind);
            return Blocked(blocker.Code, blocker.Reason);
        }

        var result = registration.Module.Project(input);
        if (result.SecurityId != security.SecurityId || result.SourceKind != input.SourceKind ||
            result.Scenario != input.Scenario || result.AsOf != input.AsOf ||
            result.Staleness != input.Staleness || result.SourceLastUpdatedUtc != input.SourceLastUpdatedUtc)
        {
            return Blocked("InstrumentEvidenceMismatch", "The calculation does not match the requested security, period or source evidence.");
        }

        if (result.BlockedReason is null && (result.TermsUsed is null || result.Schedule is null))
        {
            return Blocked("InstrumentTermsMissing", "The calculator must supply the terms and schedule for this period.");
        }

        if (result.BlockedReason is null && input.FactorObservations is { Count: > 0 } factors
            && (result.FactorSchedule is null || !result.TermsUsed!.FactorSchedule.SequenceEqual(result.FactorSchedule)
                || factors.Except(result.FactorSchedule).Any()))
        {
            return Blocked("InstrumentEvidenceMismatch", "The calculator did not retain the selected factors in its terms and schedule.");
        }

        return result;
    }

    private sealed record Registration(IInstrumentProjectionModule Module, FrozenSet<StructuredCashFlowSourceKind> Sources);
}
