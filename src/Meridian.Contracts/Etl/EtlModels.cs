using System.Text.Json.Serialization;

namespace Meridian.Contracts.Etl;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlFlowDirection : byte
{
    Import = 0,
    Export = 1,
    RoundTrip = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlSourceKind : byte
{
    Local = 0,
    Sftp = 1
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlDestinationKind : byte
{
    StorageCatalog = 0,
    Local = 1,
    Sftp = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlTransferMode : byte
{
    BatchExchange = 0,
    ScheduledDelivery = 1
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlSourcePostProcessingAction : byte
{
    LeaveInPlace = 0,
    Delete = 1,
    MoveToArchive = 2,
    MoveToError = 3,
    WriteDoneMarker = 4
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlPreviewDisposition : byte
{
    Ready = 0,
    Warning = 1,
    Error = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlPackageFormat : byte
{
    Zip = 0,
    TarGz = 1
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EtlRecordDisposition : byte
{
    Accepted = 0,
    Rejected = 1,
    SkippedDuplicate = 2,
    SkippedOutOfRange = 3
}

/// <summary>
/// Defines an ETL flow's source, destination, partner schema, and processing scope.
/// </summary>
public sealed class EtlJobDefinition
{
    [JsonPropertyName("jobId")]
    public required string JobId { get; init; }

    [JsonPropertyName("flowDirection")]
    public required EtlFlowDirection FlowDirection { get; init; }

    [JsonPropertyName("partnerSchemaId")]
    public required string PartnerSchemaId { get; init; }

    [JsonPropertyName("logicalSourceName")]
    public required string LogicalSourceName { get; init; }

    [JsonPropertyName("source")]
    public required EtlSourceDefinition Source { get; init; }

    [JsonPropertyName("destination")]
    public required EtlDestinationDefinition Destination { get; init; }

    [JsonPropertyName("symbols")]
    public string[] Symbols { get; init; } = [];

    [JsonPropertyName("eventTypes")]
    public string[] EventTypes { get; init; } = [];

    [JsonPropertyName("fromDateUtc")]
    public DateTime? FromDateUtc { get; init; }

    [JsonPropertyName("toDateUtc")]
    public DateTime? ToDateUtc { get; init; }

    /// <summary>
    /// IANA or Windows time-zone id for partner timestamps that carry no UTC offset. Without it,
    /// such timestamps are rejected rather than assumed to be UTC.
    /// </summary>
    [JsonPropertyName("sourceTimeZoneId")]
    public string? SourceTimeZoneId { get; init; }

    [JsonPropertyName("publishPortablePackage")]
    public bool PublishPortablePackage { get; init; }

    [JsonPropertyName("publishNormalizedExtract")]
    public bool PublishNormalizedExtract { get; init; }

    [JsonPropertyName("continueOnRecordError")]
    public bool ContinueOnRecordError { get; init; }

    [JsonPropertyName("validateChecksums")]
    public bool ValidateChecksums { get; init; } = true;

    [JsonPropertyName("failRoundTripOnExportError")]
    public bool FailRoundTripOnExportError { get; init; } = true;

    [JsonPropertyName("checkpointEveryRecords")]
    public int CheckpointEveryRecords { get; init; } = 5_000;

    [JsonPropertyName("rejectSampleLimit")]
    public int RejectSampleLimit { get; init; } = 1_000;

    [JsonPropertyName("createdBy")]
    public string? CreatedBy { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Configures an ETL input location, file selection, credentials, and post-processing policy.
/// </summary>
public sealed class EtlSourceDefinition
{
    [JsonPropertyName("kind")]
    public required EtlSourceKind Kind { get; init; }

    [JsonPropertyName("location")]
    public required string Location { get; init; }

    [JsonPropertyName("filePattern")]
    public string? FilePattern { get; init; }

    [JsonPropertyName("username")]
    public string? Username { get; init; }

    [JsonPropertyName("secretRef")]
    public string? SecretRef { get; init; }

    [JsonPropertyName("deleteAfterSuccess")]
    public bool DeleteAfterSuccess { get; init; }

    [JsonPropertyName("postProcessingAction")]
    public EtlSourcePostProcessingAction PostProcessingAction { get; init; } = EtlSourcePostProcessingAction.LeaveInPlace;

    [JsonPropertyName("archiveLocation")]
    public string? ArchiveLocation { get; init; }

    [JsonPropertyName("errorLocation")]
    public string? ErrorLocation { get; init; }

    [JsonPropertyName("hostKeySha256Fingerprint")]
    public string? HostKeySha256Fingerprint { get; init; }
}

/// <summary>
/// Configures an ETL output location, transfer mode, package format, and credentials.
/// </summary>
public sealed class EtlDestinationDefinition
{
    [JsonPropertyName("kind")]
    public required EtlDestinationKind Kind { get; init; }

    [JsonPropertyName("location")]
    public string? Location { get; init; }

    [JsonPropertyName("username")]
    public string? Username { get; init; }

    [JsonPropertyName("secretRef")]
    public string? SecretRef { get; init; }

    [JsonPropertyName("transferMode")]
    public EtlTransferMode TransferMode { get; init; } = EtlTransferMode.BatchExchange;

    [JsonPropertyName("packageFormat")]
    public EtlPackageFormat? PackageFormat { get; init; }

    [JsonPropertyName("overwriteIfExists")]
    public bool OverwriteIfExists { get; init; }

    [JsonPropertyName("deliveryWindowStartUtc")]
    public DateTime? DeliveryWindowStartUtc { get; init; }

    [JsonPropertyName("deliveryWindowEndUtc")]
    public DateTime? DeliveryWindowEndUtc { get; init; }

    [JsonPropertyName("deliverySlaMinutes")]
    public int? DeliverySlaMinutes { get; init; }

    [JsonPropertyName("requiresRemoteAck")]
    public bool RequiresRemoteAck { get; init; }

    [JsonPropertyName("hostKeySha256Fingerprint")]
    public string? HostKeySha256Fingerprint { get; init; }
}

/// <summary>
/// Records the file and record position needed to resume an ETL job.
/// </summary>
public sealed class EtlCheckpointToken
{
    [JsonPropertyName("currentFileName")]
    public string? CurrentFileName { get; init; }

    [JsonPropertyName("currentFileChecksum")]
    public string? CurrentFileChecksum { get; init; }

    [JsonPropertyName("currentRecordIndex")]
    public long? CurrentRecordIndex { get; init; }

    [JsonPropertyName("lastSymbol")]
    public string? LastSymbol { get; init; }

    [JsonPropertyName("lastTimestampUtc")]
    public DateTime? LastTimestampUtc { get; init; }

    [JsonPropertyName("lastRecordHash")]
    public string? LastRecordHash { get; init; }

    [JsonPropertyName("capturedAtUtc")]
    public DateTime CapturedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Identifies a staged ETL file by relative path, SHA-256 checksum, and size.
/// </summary>
public sealed class EtlFileManifest
{
    [JsonPropertyName("fileName")]
    public required string FileName { get; init; }

    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }

    [JsonPropertyName("checksumSha256")]
    public required string ChecksumSha256 { get; init; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; init; }

    [JsonPropertyName("stagedAtUtc")]
    public DateTime StagedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Carries a parsed partner record together with its source file, checksum, and record index.
/// </summary>
public sealed class PartnerRecordEnvelope
{
    [JsonPropertyName("partnerSchemaId")]
    public required string PartnerSchemaId { get; init; }

    [JsonPropertyName("sourceFileName")]
    public required string SourceFileName { get; init; }

    [JsonPropertyName("sourceFileChecksum")]
    public required string SourceFileChecksum { get; init; }

    [JsonPropertyName("recordIndex")]
    public required long RecordIndex { get; init; }

    [JsonPropertyName("fields")]
    public required IReadOnlyDictionary<string, string?> Fields { get; init; }

    [JsonPropertyName("rawLine")]
    public string? RawLine { get; init; }
}

/// <summary>
/// Captures a rejected ETL record with its source position and rejection reason.
/// </summary>
public sealed class EtlRejectRecord
{
    [JsonPropertyName("sourceFileName")]
    public required string SourceFileName { get; init; }

    [JsonPropertyName("recordIndex")]
    public long RecordIndex { get; init; }

    [JsonPropertyName("rejectCode")]
    public required string RejectCode { get; init; }

    [JsonPropertyName("rejectMessage")]
    public required string RejectMessage { get; init; }

    [JsonPropertyName("rawLine")]
    public string? RawLine { get; init; }

    [JsonPropertyName("capturedAtUtc")]
    public DateTime CapturedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>A file discovered on a remote ETL source (e.g. an SFTP server).</summary>
public sealed class EtlRemoteFile
{
    /// <summary>Optional in-process transport budget enforced while receiving a scheduled file.</summary>
    [JsonIgnore]
    public long? ByteLimit { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; init; }

    [JsonPropertyName("lastModifiedUtc")]
    public DateTimeOffset? LastModifiedUtc { get; init; }
}

/// <summary>A file that has been downloaded from a remote source and staged locally.</summary>
public sealed class EtlStagedFile
{
    [JsonPropertyName("originalPath")]
    public required string OriginalPath { get; init; }

    [JsonPropertyName("stagedPath")]
    public required string StagedPath { get; init; }

    [JsonPropertyName("fileName")]
    public required string FileName { get; init; }

    [JsonPropertyName("checksumSha256")]
    public required string ChecksumSha256 { get; init; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; init; }
}

/// <summary>
/// Records a timestamped message for a stage of ETL processing.
/// </summary>
public sealed class EtlAuditEvent
{
    [JsonPropertyName("stage")]
    public required string Stage { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("capturedAtUtc")]
    public DateTime CapturedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>Column mapping schema for a CSV partner file.</summary>
public sealed class CsvSchemaDefinition
{
    public required string SchemaId { get; init; }
    public bool HasHeaderRow { get; init; } = true;
    public char Delimiter { get; init; } = ',';
    public required IReadOnlyDictionary<string, string> Columns { get; init; }
}

/// <summary>Reads source files (local or remote) for an ETL job.</summary>
public interface IEtlSourceReader
{
    EtlSourceKind Kind { get; }
    Task<IReadOnlyList<EtlRemoteFile>> ListFilesAsync(EtlSourceDefinition source, CancellationToken ct = default);
    Task<EtlStagedFile> StageFileAsync(string jobId, EtlSourceDefinition source, EtlRemoteFile file, CancellationToken ct = default);
    Task PostProcessFileAsync(EtlSourceDefinition source, EtlRemoteFile file, bool succeeded, CancellationToken ct = default);
}

/// <summary>Parses a staged partner file into record envelopes.</summary>
public interface IPartnerFileParser
{
    string SchemaId { get; }
    bool CanParse(EtlStagedFile file);
    IAsyncEnumerable<PartnerRecordEnvelope> ParseAsync(
        EtlStagedFile file,
        EtlCheckpointToken? checkpoint,
        string? schemaId = null,
        CancellationToken ct = default);
}

/// <summary>
/// Describes a field or row issue found while previewing an ETL file.
/// </summary>
public sealed class EtlFilePreviewIssue
{
    [JsonPropertyName("severity")]
    public required string Severity { get; init; }

    [JsonPropertyName("field")]
    public required string Field { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("rowNumber")]
    public int? RowNumber { get; init; }
}

/// <summary>
/// Carries a file's preview disposition, sampled rows, validation issues, and content identity.
/// </summary>
public sealed class EtlFilePreview
{
    [JsonPropertyName("sourceFile")]
    public required EtlRemoteFile SourceFile { get; init; }

    [JsonPropertyName("schemaId")]
    public required string SchemaId { get; init; }

    [JsonPropertyName("disposition")]
    public EtlPreviewDisposition Disposition { get; init; }

    [JsonPropertyName("recordCount")]
    public int RecordCount { get; init; }

    [JsonPropertyName("sampleRows")]
    public IReadOnlyList<IReadOnlyDictionary<string, string?>> SampleRows { get; init; } = [];

    [JsonPropertyName("issues")]
    public IReadOnlyList<EtlFilePreviewIssue> Issues { get; init; } = [];

    [JsonPropertyName("fileHashSha256")]
    public string? FileHashSha256 { get; init; }

    [JsonPropertyName("idempotencyKey")]
    public string? IdempotencyKey { get; init; }
}

/// <summary>
/// Aggregates previewed ETL files and errors for a source and partner schema.
/// </summary>
public sealed class EtlPreviewResult
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("sourceKind")]
    public EtlSourceKind SourceKind { get; init; }

    [JsonPropertyName("schemaId")]
    public required string SchemaId { get; init; }

    [JsonPropertyName("files")]
    public IReadOnlyList<EtlFilePreview> Files { get; init; } = [];

    [JsonPropertyName("errors")]
    public IReadOnlyList<string> Errors { get; init; } = [];
}

/// <summary>Resolves CSV column schemas by partner schema ID.</summary>
public interface IPartnerSchemaRegistry
{
    CsvSchemaDefinition GetCsvSchema(string schemaId);
    bool IsSupported(string schemaId);
}
