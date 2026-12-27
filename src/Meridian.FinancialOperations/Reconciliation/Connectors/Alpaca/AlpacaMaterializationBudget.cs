using System.Text.Json.Serialization.Metadata;

namespace Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;

/// <summary>
/// Counts the objects one snapshot parse actually builds and stops the deserializer at the first one
/// over the limit. Objects under properties the snapshot does not declare are skipped by the
/// deserializer, so they are never charged.
/// </summary>
/// <remarks>
/// The deserializer options are built once and shared, so the running parse's budget is held per
/// thread. Deserializing from a span is synchronous, so no other parse can run on the thread while a
/// budget is active.
/// </remarks>
internal sealed class AlpacaMaterializationBudget(int limit)
{
    [ThreadStatic]
    private static AlpacaMaterializationBudget? s_active;

    private int _objects;

    /// <summary>Charges every object type the snapshot can build to the active parse's budget.</summary>
    public static void Attach(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
            return;

        var next = typeInfo.OnDeserializing;
        typeInfo.OnDeserializing = instance =>
        {
            s_active?.Charge();
            next?.Invoke(instance);
        };
    }

    /// <summary>Runs one synchronous deserialization under this budget.</summary>
    public T? Deserialize<T>(ReadOnlySpan<byte> content, JsonTypeInfo<T> typeInfo)
    {
        var previous = s_active;
        s_active = this;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(content, typeInfo);
        }
        finally
        {
            s_active = previous;
        }
    }

    private void Charge()
    {
        if (++_objects > limit)
            throw new ExceededException();
    }

    /// <summary>The parse built more objects than its budget allows.</summary>
    internal sealed class ExceededException() : Exception("The snapshot exceeds its object budget.");
}
