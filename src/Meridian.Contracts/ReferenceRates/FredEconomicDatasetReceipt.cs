using System.Text.Json.Serialization;

namespace Meridian.Contracts.ReferenceRates;

/// <summary>Opaque provenance from the actual authorized provider instance and scoped credential generation.</summary>
public sealed record FredEconomicConnectorBinding(string ConnectionId, string RuntimeRevision, string Environment)
{
    [JsonIgnore]
    public bool IsCanonical => IsOpaque(ConnectionId, "connection-") && IsOpaque(RuntimeRevision, "runtime-")
        && Environment is "Live" or "Production" or "Paper" or "Sandbox" or "Demo" or "Test" or "Unknown";

    private static bool IsOpaque(string? value, string prefix) => value is not null
        && value.Length == prefix.Length + 24 && value.StartsWith(prefix, StringComparison.Ordinal)
        && value.Skip(prefix.Length).All(char.IsAsciiHexDigitLower);
}

/// <summary>Immutable acquisition receipt. Schema 1 unbound receipts are inspection-only.</summary>
public sealed record FredEconomicDatasetReceipt(int SchemaVersion, string TenantId, string CompanyId,
    string AcquiredBy, string? ConnectorRevision, string NormalizationPolicy, string AdmissionPolicy,
    FredEconomicDataset Dataset, FredEconomicConnectorBinding? Connector = null)
{
    [JsonIgnore]
    public bool HasBoundConnector => SchemaVersion == 2 && Connector is { IsCanonical: true }
        && string.Equals(ConnectorRevision, Connector.RuntimeRevision, StringComparison.Ordinal);
}

public sealed record RetainedFredEconomicDataset(string ReceiptSha256, FredEconomicDatasetReceipt Receipt);

/// <summary>Reference in a saved strategy definition; never a mutable latest-data cache key.</summary>
public sealed record FredEconomicSeriesBinding(string ReceiptSha256, string NativeUnits, int MaxObservationAgeDays);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(FredEconomicDatasetReceipt))]
public partial class FredEconomicReceiptJsonContext : JsonSerializerContext;
