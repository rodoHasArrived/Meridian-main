using System.Text.Json.Serialization;

namespace Meridian.Contracts.ReferenceRates;

/// <summary>Immutable acquisition receipt. A missing connector revision is explicit, not inferred from retrieval time.</summary>
public sealed record FredEconomicDatasetReceipt(int SchemaVersion, string TenantId, string CompanyId,
    string AcquiredBy, string? ConnectorRevision, string NormalizationPolicy, string AdmissionPolicy,
    FredEconomicDataset Dataset);

public sealed record RetainedFredEconomicDataset(string ReceiptSha256, FredEconomicDatasetReceipt Receipt);

/// <summary>Reference in a saved strategy definition; never a mutable latest-data cache key.</summary>
public sealed record FredEconomicSeriesBinding(string ReceiptSha256, string NativeUnits, int MaxObservationAgeDays);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(FredEconomicDatasetReceipt))]
public partial class FredEconomicReceiptJsonContext : JsonSerializerContext;
