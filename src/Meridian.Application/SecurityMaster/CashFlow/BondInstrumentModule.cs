using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>Uses the established schedule kernel, including its convention, factor and rate-unit checks.</summary>
internal sealed class BondInstrumentModule : IInstrumentProjectionModule
{
    public string AssetClass => SecurityAssetClassNames.Bond;

    public IReadOnlyCollection<StructuredCashFlowSourceKind> SupportedSources { get; } =
        Array.AsReadOnly(new[] { StructuredCashFlowSourceKind.CalculatedBullet, StructuredCashFlowSourceKind.CalculatedSinker });

    public StructuredCashFlowProjectionDto Project(InstrumentProjectionInput input)
        => SecurityMasterCashFlowService.ProjectCurrentSchedule(input);
}
