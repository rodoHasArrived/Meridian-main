using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// One configuration revision of a declarative provider instance, retained durably the first time
/// the revision is used so later research and reports can name exactly which definition and
/// instance settings produced an observation, even after the instance is changed or removed.
/// </summary>
/// <param name="InstanceRevision">Content revision of the definition plus instance settings (<c>sha256:</c>).</param>
/// <param name="InstanceId">Provider-instance identity.</param>
/// <param name="ConnectorId">Provider-type identity from the definition.</param>
/// <param name="ConnectorVersion">Author version of the definition.</param>
/// <param name="DefinitionRevision">Content revision of <paramref name="Definition"/>.</param>
/// <param name="Definition">The credential-free canonical definition export in force.</param>
/// <param name="BaseUrl">Base address the instance was confined to (definition or instance override).</param>
/// <param name="Environment">Instance environment label.</param>
/// <param name="SecretReference">Name of the secret the instance used; never the secret itself.</param>
/// <param name="Priority">Fallback priority in force.</param>
/// <param name="AllowPrivateNetwork">Whether the operator allowed private-network targets.</param>
/// <param name="PriceBasis">Declared price basis.</param>
/// <param name="Currency">Declared ISO 4217 currency.</param>
/// <param name="FirstRetainedUtc">When this revision was first retained. Not part of the revision content.</param>
/// <param name="InstanceSettings">
/// Canonical, credential-free instrument-identity and entitlement settings
/// (<see cref="DeclarativeConnectorEvidence.ComputeInstanceSettings"/>), or null when the instance
/// uses the defaults. Part of the revision content.
/// </param>
public sealed record DeclarativeConnectorRevisionRecord(
    string InstanceRevision,
    string InstanceId,
    string ConnectorId,
    string ConnectorVersion,
    string DefinitionRevision,
    string Definition,
    string BaseUrl,
    string Environment,
    string? SecretReference,
    int Priority,
    bool AllowPrivateNetwork,
    HistoricalPriceBasis PriceBasis,
    string Currency,
    DateTimeOffset FirstRetainedUtc,
    string? InstanceSettings = null);

/// <summary>A sample of one rejected row kept on a receipt.</summary>
public sealed record DeclarativeRejectionSample(int RowIndex, DateOnly? SessionDate, string Code, string Detail);

/// <summary>
/// Durable, content-addressed evidence of one acquisition from a declarative provider instance:
/// who was asked, under which configuration revision, what came back, what was admitted and what
/// was refused. Receipts are observations about acquisition, never accounting records.
/// </summary>
/// <param name="SchemaVersion">Receipt schema version.</param>
/// <param name="ReceiptId">Content digest of the receipt (<c>sha256:</c>) with this field empty.</param>
/// <param name="InstanceId">Provider instance asked.</param>
/// <param name="ConnectorId">Provider type.</param>
/// <param name="ConnectorVersion">Definition author version.</param>
/// <param name="DefinitionRevision">Definition content revision in force.</param>
/// <param name="InstanceRevision">Instance configuration revision in force.</param>
/// <param name="Environment">Instance environment label.</param>
/// <param name="RequestedSymbol">Canonical symbol requested by Meridian.</param>
/// <param name="ProviderSymbol">Symbol as presented to the provider.</param>
/// <param name="From">Requested first session, when bounded.</param>
/// <param name="To">Requested last session, when bounded.</param>
/// <param name="Outcome">
/// <c>complete</c>, <c>partial</c> (some rows refused or some sessions unresolved), <c>empty</c>,
/// <c>rejected</c>, <c>unresolved</c> (no provider identifier for any requested session) or
/// <c>failed</c> (the request failed before a response could be admitted; see
/// <see cref="DeclarativeAcquisitionFailureCodes"/>).
/// </param>
/// <param name="Pages">Response pages requested.</param>
/// <param name="RowsReceived">Rows the provider returned across pages.</param>
/// <param name="RowsAdmitted">Bars admitted.</param>
/// <param name="DuplicateRowsCollapsed">Identical duplicate rows collapsed into one bar.</param>
/// <param name="RowsRejected">Rows refused (or 1 for a response refused as a whole).</param>
/// <param name="RejectionsByCode">Rejected row count per stable reason code.</param>
/// <param name="RejectionSamples">Up to <see cref="DeclarativeConnectorEvidence.MaxRejectionSamples"/> rejected rows.</param>
/// <param name="FirstSessionDate">First admitted session.</param>
/// <param name="LastSessionDate">Last admitted session.</param>
/// <param name="PriceBasis">Declared basis of the admitted bars.</param>
/// <param name="Currency">Declared currency of the admitted bars.</param>
/// <param name="AdmittedBarsDigest">Digest of the admitted bars in canonical form; see <see cref="DeclarativeConnectorEvidence.ComputeBarsDigest"/>.</param>
/// <param name="ResponseDigest">Digest of the raw response pages, when any page was read. The bodies themselves are not retained.</param>
/// <param name="ReceivedAtUtc">When the acquisition completed.</param>
public sealed record DeclarativeAcquisitionReceipt(
    int SchemaVersion,
    string ReceiptId,
    string InstanceId,
    string ConnectorId,
    string ConnectorVersion,
    string DefinitionRevision,
    string InstanceRevision,
    string Environment,
    string RequestedSymbol,
    string ProviderSymbol,
    DateOnly? From,
    DateOnly? To,
    string Outcome,
    int Pages,
    int RowsReceived,
    int RowsAdmitted,
    int DuplicateRowsCollapsed,
    int RowsRejected,
    IReadOnlyDictionary<string, int> RejectionsByCode,
    IReadOnlyList<DeclarativeRejectionSample> RejectionSamples,
    DateOnly? FirstSessionDate,
    DateOnly? LastSessionDate,
    HistoricalPriceBasis PriceBasis,
    string Currency,
    string AdmittedBarsDigest,
    string? ResponseDigest,
    DateTimeOffset ReceivedAtUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<HistoricalAggregatePage>? AggregatePages { get; init; }
}

/// <summary>A page of retained receipts.</summary>
/// <param name="Receipts">Receipts, oldest first.</param>
/// <param name="UnverifiableEntries">Retained entries that could not be read or whose content digest no longer matches. They are reported, never returned as evidence.</param>
public sealed record DeclarativeAcquisitionReceiptPage(
    IReadOnlyList<DeclarativeAcquisitionReceipt> Receipts,
    int UnverifiableEntries);

/// <summary>Whether bars still match the receipt that admitted them.</summary>
public enum DeclarativeReproducibilityStatus
{
    /// <summary>The bars are exactly the admitted observations.</summary>
    Reproduced,
    /// <summary>The bars differ from what the receipt admitted.</summary>
    Diverged
}

/// <summary>
/// Two acquisitions of the same request from one instance that admitted different observations.
/// </summary>
/// <param name="InstanceId">Instance asked.</param>
/// <param name="Symbol">Requested symbol.</param>
/// <param name="From">Requested first session.</param>
/// <param name="To">Requested last session.</param>
/// <param name="PreviousReceiptId">Earlier receipt.</param>
/// <param name="CurrentReceiptId">Later receipt.</param>
/// <param name="Cause">
/// <c>configuration-changed</c> when the instance revision differs between the two receipts (the
/// change may be Meridian's own), otherwise <c>provider-revised</c> (the provider changed its data).
/// </param>
public sealed record DeclarativeObservationRevision(
    string InstanceId,
    string Symbol,
    DateOnly? From,
    DateOnly? To,
    string PreviousReceiptId,
    string CurrentReceiptId,
    string Cause);

/// <summary>
/// Durable store for declarative-connector configuration revisions and acquisition receipts.
/// Evidence is append-only: removing or disabling an instance never deletes it.
/// </summary>
public interface IDeclarativeConnectorEvidenceStore
{
    /// <summary>
    /// Retains a revision. Retaining the same revision again is a no-op; a record whose content
    /// does not match its revision digest is refused.
    /// </summary>
    Task RetainRevisionAsync(DeclarativeConnectorRevisionRecord record, CancellationToken ct = default);

    /// <summary>Appends a receipt after verifying its content digest.</summary>
    Task AppendReceiptAsync(DeclarativeAcquisitionReceipt receipt, CancellationToken ct = default);

    /// <summary>Retained revisions, oldest first, optionally for one instance.</summary>
    Task<IReadOnlyList<DeclarativeConnectorRevisionRecord>> GetRevisionsAsync(string? instanceId = null, CancellationToken ct = default);

    /// <summary>The newest receipts for an instance, oldest first, optionally for one requested symbol.</summary>
    Task<DeclarativeAcquisitionReceiptPage> GetReceiptsAsync(string instanceId, string? symbol = null, int limit = 100, CancellationToken ct = default);

    /// <summary>Instance IDs that have retained evidence.</summary>
    Task<IReadOnlyList<string>> GetInstanceIdsAsync(CancellationToken ct = default);
}

/// <summary>Digests, integrity checks and analysis over declarative-connector evidence.</summary>
public static class DeclarativeConnectorEvidence
{
    /// <summary>Current receipt schema version.</summary>
    public const int ReceiptSchemaVersion = 1;

    /// <summary>Rejected rows kept on a receipt; the per-code counts are always complete.</summary>
    public const int MaxRejectionSamples = 20;

    /// <summary>
    /// Content revision of a provider instance: the definition revision plus every instance setting
    /// that changes what is requested or how it is attributed.
    /// </summary>
    public static string ComputeInstanceRevision(
        string definitionRevision,
        string instanceId,
        string baseUrl,
        string environment,
        string? secretReference,
        int priority,
        bool allowPrivateNetwork,
        string? instanceSettings = null)
    {
        var content = string.Join('\n',
            definitionRevision, instanceId, baseUrl, environment, secretReference ?? string.Empty,
            priority.ToString(CultureInfo.InvariantCulture), allowPrivateNetwork ? "private" : "public");
        // Appended only when present, so instances using the defaults keep their earlier revisions.
        if (instanceSettings is not null)
            content += "\nsettings\n" + instanceSettings;
        return "sha256:" + Sha256Digest.ComputeUtf8(content);
    }

    /// <summary>
    /// Canonical text of an instance's instrument-identity and entitlement settings, or null when
    /// both are the defaults (pass-through identity, undeclared entitlements).
    /// </summary>
    public static string? ComputeInstanceSettings(DeclarativeInstrumentMap? instrumentMap, IEnumerable<string>? permittedUses)
    {
        var uses = permittedUses?
            .Select(static u => u.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var hasMap = instrumentMap is { IsDefault: false };
        if (!hasMap && uses is null)
            return null;
        return "uses=" + (uses is null ? "*" : string.Join(',', uses)) + "\n" +
               (instrumentMap ?? DeclarativeInstrumentMap.PassThrough).ToCanonicalText();
    }

    /// <summary>
    /// Digest of bars in a canonical form that survives storage round trips: ordered by session,
    /// prices without trailing zeros, invariant culture, and the declared basis. Source is excluded
    /// so the digest describes the observations themselves.
    /// </summary>
    public static string ComputeBarsDigest(IEnumerable<HistoricalBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var builder = new StringBuilder();
        foreach (var bar in bars.OrderBy(static b => b.SessionDate).ThenBy(static b => b.Symbol, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(bar.Symbol.ToUpperInvariant()).Append('|')
                .Append(bar.SessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                .Append(Canonical(bar.Open)).Append('|')
                .Append(Canonical(bar.High)).Append('|')
                .Append(Canonical(bar.Low)).Append('|')
                .Append(Canonical(bar.Close)).Append('|')
                .Append(bar.Volume.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.PriceBasis.ToString())
                .Append(bar.AggregateWindow?.MeasurementIdentitySuffix()).Append('\n');
        }

        return "sha256:" + Sha256Digest.ComputeUtf8(builder.ToString());
    }

    /// <summary>Digest of a sequence of raw response pages, in order.</summary>
    public static string ComputeResponseDigest(IEnumerable<string> pageDigests)
        => "sha256:" + Sha256Digest.ComputeUtf8(string.Join('\n', pageDigests));

    /// <summary>Content digest of a receipt, computed with <c>ReceiptId</c> empty.</summary>
    public static string ComputeReceiptId(DeclarativeAcquisitionReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var canonical = JsonSerializer.Serialize(receipt with { ReceiptId = string.Empty },
            DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeAcquisitionReceipt);
        return "sha256:" + Sha256Digest.ComputeUtf8(canonical);
    }

    /// <summary>Returns the receipt with its content digest set.</summary>
    public static DeclarativeAcquisitionReceipt Seal(DeclarativeAcquisitionReceipt receipt)
        => receipt with { ReceiptId = ComputeReceiptId(receipt) };

    /// <summary>Whether the receipt's content still matches its digest.</summary>
    public static bool IsIntact(DeclarativeAcquisitionReceipt receipt)
        => receipt is not null && Sha256Digest.FixedEquals(Strip(receipt.ReceiptId), Strip(ComputeReceiptId(receipt)));

    /// <summary>
    /// Whether the revision record is internally consistent: the definition matches its revision,
    /// and the instance revision matches the definition plus the recorded instance settings.
    /// </summary>
    public static bool IsIntact(DeclarativeConnectorRevisionRecord record)
    {
        if (record is null)
            return false;
        var definition = "sha256:" + Sha256Digest.ComputeUtf8(record.Definition);
        var instance = ComputeInstanceRevision(record.DefinitionRevision, record.InstanceId, record.BaseUrl, record.Environment,
            record.SecretReference, record.Priority, record.AllowPrivateNetwork, record.InstanceSettings);
        return Sha256Digest.FixedEquals(Strip(definition), Strip(record.DefinitionRevision)) &&
               Sha256Digest.FixedEquals(Strip(instance), Strip(record.InstanceRevision));
    }

    /// <summary>
    /// Checks whether <paramref name="bars"/> — for example bars read back from storage for a
    /// research replay — are exactly the observations a receipt admitted.
    /// </summary>
    public static DeclarativeReproducibilityStatus Verify(DeclarativeAcquisitionReceipt receipt, IEnumerable<HistoricalBar> bars)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return Sha256Digest.FixedEquals(Strip(ComputeBarsDigest(bars)), Strip(receipt.AdmittedBarsDigest))
            ? DeclarativeReproducibilityStatus.Reproduced
            : DeclarativeReproducibilityStatus.Diverged;
    }

    /// <summary>
    /// Finds acquisitions of the same request (instance, symbol, range) that admitted different
    /// observations than the acquisition before them. Rejected acquisitions are not compared, so a
    /// provider outage is never reported as a data revision. Earlier observations are not replaced:
    /// both receipts remain retained.
    /// </summary>
    public static IReadOnlyList<DeclarativeObservationRevision> FindObservationRevisions(IEnumerable<DeclarativeAcquisitionReceipt> receipts)
    {
        ArgumentNullException.ThrowIfNull(receipts);
        var revisions = new List<DeclarativeObservationRevision>();
        foreach (var group in receipts
                     .Where(static r => r.RowsAdmitted > 0)
                     .GroupBy(static r => (r.InstanceId, Symbol: r.RequestedSymbol.ToUpperInvariant(), r.From, r.To)))
        {
            DeclarativeAcquisitionReceipt? previous = null;
            foreach (var current in group.OrderBy(static r => r.ReceivedAtUtc))
            {
                if (previous is not null && !Sha256Digest.FixedEquals(Strip(previous.AdmittedBarsDigest), Strip(current.AdmittedBarsDigest)))
                {
                    var cause = string.Equals(previous.InstanceRevision, current.InstanceRevision, StringComparison.Ordinal)
                        ? "provider-revised"
                        : "configuration-changed";
                    revisions.Add(new(group.Key.InstanceId, current.RequestedSymbol, group.Key.From, group.Key.To,
                        previous.ReceiptId, current.ReceiptId, cause));
                }

                previous = current;
            }
        }

        return revisions;
    }

    private static string Canonical(decimal value)
        => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static string? Strip(string? digest)
        => digest is not null && digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : digest;
}

/// <summary>Source-generated serialization for retained declarative-connector evidence.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(DeclarativeConnectorRevisionRecord))]
[JsonSerializable(typeof(DeclarativeAcquisitionReceipt))]
public sealed partial class DeclarativeConnectorEvidenceJsonContext : JsonSerializerContext;
