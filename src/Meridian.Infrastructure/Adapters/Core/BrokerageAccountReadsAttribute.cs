using Meridian.ProviderSdk;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Optional observations delivered by this concrete brokerage reader. The account catalog
/// checks the corresponding sync contract. A declaration supplies no credentials or order authority.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class BrokerageAccountReadsAttribute(params ProviderCapabilityKind[] capabilities) : Attribute
{
    public IReadOnlyList<ProviderCapabilityKind> Capabilities { get; } = Array.AsReadOnly(capabilities);
}
