namespace Meridian.Contracts.Operations;

/// <summary>
/// A service with compatibility-only defaults can require a stronger contract for durable
/// deployment. The composition guard checks each implementation, including factory results.
/// </summary>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class RequiresProductionCapabilityAttribute(Type capability) : Attribute
{
    public Type Capability { get; } = capability;
}
