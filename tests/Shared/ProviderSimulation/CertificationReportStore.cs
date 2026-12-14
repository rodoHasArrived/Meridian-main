using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>Content-addressed offline evidence. ResultDigest identifies stable scope and outcomes;
/// Execution retains real timing separately. Neither digest is a signature or financial authority.</summary>
internal sealed record CertificationPacket(int SchemaVersion, string Notice, string SourceRevision,
    string ResultDigest, CertificationReport Report, CertificationExecution? Execution = null);

internal static class CertificationReportStore
{
    private const int MaximumBytes = 1_048_576;
    private const string Notice = "SYNTHETIC OR REVIEWED REPLAY — OFFLINE TEST EVIDENCE ONLY";
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        MaxDepth = 32,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static string Write(string directory, string sourceRevision, CertificationReport report)
    {
        var normalized = Normalize(report);
        ValidateReport(sourceRevision, normalized);
        ValidateExecution(report.Execution, normalized);
        ValidateArtifacts(directory, normalized);
        var packet = new CertificationPacket(2, Notice, sourceRevision,
            ResultDigest(sourceRevision, normalized), normalized, report.Execution);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet, Options);
        if (bytes.Length > MaximumBytes)
            throw new InvalidDataException("Certification packet exceeds the retention limit.");
        return WriteContent(directory, bytes);
    }

    // The caller must validate the existing receipt/revision seal and its synthetic classification.
    // This helper retains bytes exactly, never fetches a source, and grants no financial authority.
    public static CertificationArtifactReference WriteArtifact(string directory, string kind, byte[] bytes)
    {
        if (kind is not ("acquisition-receipt" or "connector-revision" or "scenario") || bytes.Length is < 1 or > MaximumBytes)
            throw new InvalidDataException("Invalid certification artifact type or size.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicateFields(document.RootElement);
        var path = WriteContent(Path.Combine(directory, "evidence"), bytes);
        var digest = Path.GetFileNameWithoutExtension(path);
        return new(kind, digest, "evidence/" + digest + ".json");
    }

    private static string WriteContent(string directory, byte[] bytes)
    {
        string path = Path.Combine(directory, Digest(bytes) + ".json");
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            try
            { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path))
            {
                if (new FileInfo(path).Length != bytes.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("Certification packet digest collision or tampering.");
            }
            return path;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static CertificationPacket ReadVerified(string path)
    {
        if (new FileInfo(path).Length is < 1 or > MaximumBytes)
            throw new InvalidDataException("Certification packet is empty or exceeds its bounded size.");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > MaximumBytes || !string.Equals(Path.GetFileNameWithoutExtension(path), Digest(bytes), StringComparison.Ordinal))
            throw new InvalidDataException("Certification packet failed content-digest verification.");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            RejectDuplicateFields(document.RootElement);
            var packet = JsonSerializer.Deserialize<CertificationPacket>(bytes, Options)
                ?? throw new InvalidDataException("Certification packet was empty.");
            if (packet.SchemaVersion != 2 || packet.Notice != Notice || !IsHex(packet.ResultDigest, 64))
                throw new InvalidDataException("Unsupported certification packet identity or schema.");
            ValidateReport(packet.SourceRevision, packet.Report);
            ValidateExecution(packet.Execution, packet.Report);
            ValidateArtifacts(Path.GetDirectoryName(Path.GetFullPath(path))!, packet.Report);
            if (!string.Equals(packet.ResultDigest, ResultDigest(packet.SourceRevision, Normalize(packet.Report)), StringComparison.Ordinal)
                || document.RootElement.GetProperty("Report").GetProperty("Outcome").GetString() != packet.Report.Outcome.ToString())
                throw new InvalidDataException("Certification packet has inconsistent results or scope.");
            return packet;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Certification packet has an invalid schema or field value.", ex);
        }
    }

    public static string ScopeDigest(CertificationScope scope)
    {
        ValidateScope(scope);
        return Digest(JsonSerializer.SerializeToUtf8Bytes(NormalizeScope(scope), Options));
    }

    public static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string ScenarioGroupDigest(IReadOnlyList<CertificationScenarioReference> references)
    {
        if (references.Count is < 2 or > 8 || references.Any(x => x is null || !ValidScenario(x))
            || references.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != references.Count)
            throw new InvalidDataException("A scenario group requires distinct bounded scenario identities.");
        return Digest(JsonSerializer.SerializeToUtf8Bytes(references.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray()));
    }

    private static string ResultDigest(string sourceRevision, CertificationReport report) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(new { SourceRevision = sourceRevision, Report = report }, Options));

    private static CertificationReport Normalize(CertificationReport report)
    {
        if (report is null || report.Evidence is null || report.Evidence.Any(x => x is null || x.Artifacts?.Any(a => a is null) == true))
            throw new InvalidDataException("Certification report is missing its evidence.");
        return report with
        {
            Evidence = report.Evidence.OrderBy(x => x.Probe, StringComparer.Ordinal)
                .Select(x => x with
                {
                    Artifacts = x.Artifacts?.OrderBy(a => a.Kind, StringComparer.Ordinal)
                    .ThenBy(a => a.Digest, StringComparer.Ordinal).ToArray(),
                    Scenarios = x.Scenarios?.OrderBy(a => a?.Id, StringComparer.Ordinal).ToArray()
                }).ToArray(),
            Requirements = (report.Requirements ?? report.Evidence.Select(x => new CertificationRequirement(x.Probe)).ToArray())
                .OrderBy(x => x?.Probe, StringComparer.Ordinal).ToArray(),
            Scope = report.Scope is null ? null : NormalizeScope(report.Scope)
        };
    }

    private static CertificationScope NormalizeScope(CertificationScope scope) => scope with
    {
        DependencyVersions = scope.DependencyVersions?.OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal)
    };

    private static void ValidateReport(string revision, CertificationReport report)
    {
        if (!IsHex(revision, 40) || report is null || !SafeToken(report.Capability)
            || !Enum.IsDefined(report.Purpose)
            || report.Evidence is null || report.Evidence.Count is < 1 or > 256
            || report.Requirements is null || report.Requirements.Count != report.Evidence.Count
            || report.Evidence.Any(x => x is null) || report.Requirements.Any(x => x is null)
            || report.Evidence.Select(x => x.Probe).Distinct(StringComparer.Ordinal).Count() != report.Evidence.Count
            || report.Requirements.Select(x => x.Probe).Distinct(StringComparer.Ordinal).Count() != report.Requirements.Count
            || report.Requirements.Any(x => !SafeToken(x.Probe) || !report.Evidence.Any(e => e.Probe == x.Probe)))
            throw new InvalidDataException("Invalid certification revision, evidence roster or requirements.");
        ValidateScope(report.Scope);
        if (!string.Equals(report.Scope!.AdapterVersion, revision, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Certification must identify the exact adapter checkout revision.");
        foreach (var item in report.Evidence)
        {
            if (!SafeToken(item.Probe) || !SafeToken(item.Code) || !Enum.IsDefined(item.Outcome)
                || (item.Outcome == CertificationOutcome.Passed && item.ScenarioDigest is null)
                || (item.ScenarioDigest is not null && !IsHex(item.ScenarioDigest, 64))
                || (item.ReceiptId is not null && !IsContentRevision(item.ReceiptId))
                || (item.ExpectedDigest is null) != (item.ActualDigest is null)
                || (item.ExpectedDigest is not null && (!IsHex(item.ExpectedDigest, 64) || !IsHex(item.ActualDigest, 64)))
                || (item.ConnectorRevision is not null && !IsContentRevision(item.ConnectorRevision))
                || (item.Artifacts is not null && (item.Artifacts.Count is < 1 or > 8 || item.Artifacts.Any(x => x is null)
                    || item.Artifacts.Select(x => x.Kind).Distinct(StringComparer.Ordinal).Count() != item.Artifacts.Count)))
                throw new InvalidDataException("Certification evidence contains an invalid or unapproved field.");
            if ((item.ReceiptId is not null) != (item.Artifacts?.Any(x => x.Kind == "acquisition-receipt") == true)
                || (item.ConnectorRevision is not null) != (item.Artifacts?.Any(x => x.Kind == "connector-revision") == true))
                throw new InvalidDataException("Receipt and connector identities must resolve to retained evidence artifacts.");
            if (item.Scenario is { } scenario && (!ValidScenario(scenario)
                || !string.Equals(scenario.Digest, item.ScenarioDigest, StringComparison.Ordinal)))
                throw new InvalidDataException("Scenario reference does not match the retained evidence.");
            if (item.Scenarios is not null && (item.Scenario is not null
                || ScenarioGroupDigest(item.Scenarios) != item.ScenarioDigest))
                throw new InvalidDataException("Composite scenario evidence does not match its retained inputs.");
            var requirement = report.Requirements.Single(x => x.Probe == item.Probe);
            if ((!requirement.Applicable && item.Outcome != CertificationOutcome.NotApplicable)
                || (requirement.Applicable && item.Outcome == CertificationOutcome.NotApplicable))
                throw new InvalidDataException("Evidence cannot change requirement applicability.");
        }
    }

    private static bool ValidScenario(CertificationScenarioReference scenario) => SafeToken(scenario.Id) && scenario.Version > 0
        && IsHex(scenario.Digest, 64) && scenario.ClockUtc != default && scenario.ClockUtc.Offset == TimeSpan.Zero;

    private static void ValidateArtifacts(string directory, CertificationReport report)
    {
        foreach (var artifact in report.Evidence.SelectMany(x => x.Artifacts ?? []))
        {
            if (artifact.Kind is not ("acquisition-receipt" or "connector-revision" or "scenario")
                || !IsHex(artifact.Digest, 64) || artifact.Digest != artifact.Digest.ToLowerInvariant()
                || artifact.RelativePath != "evidence/" + artifact.Digest + ".json")
                throw new InvalidDataException("Invalid retained certification artifact reference.");
            var path = Path.Combine(directory, "evidence", artifact.Digest + ".json");
            if (!File.Exists(path) || new FileInfo(path).Length is < 1 or > MaximumBytes
                || Digest(File.ReadAllBytes(path)) != artifact.Digest)
                throw new InvalidDataException("Referenced certification artifact is absent, oversized or changed.");
        }
    }

    private static void ValidateScope(CertificationScope? scope)
    {
        if (scope is null || !SafeToken(scope.ProviderImplementation) || !IsHex(scope.AdapterVersion, 40)
            || (scope.ConnectorRevision is not null && !IsContentRevision(scope.ConnectorRevision))
            || !SafeToken(scope.SourceSchema) || !SafeToken(scope.Feed) || !SafeToken(scope.FrameworkVersion)
            || !SafeToken(scope.CatalogVersion) || !SafeToken(scope.Environment)
            || scope.SimulationClock == default || scope.SimulationClock.Offset != TimeSpan.Zero
            || scope.EvidenceKind is not (CertificationEvidenceKind.Synthetic or CertificationEvidenceKind.ReviewedReplay)
            || scope.DependencyVersions is null || scope.DependencyVersions.Count is < 1 or > 32
            || scope.DependencyVersions.Any(x => !SafeToken(x.Key) || !SafeToken(x.Value))
            || (scope.ValidThroughUtc is { } until && (until == default || until.Offset != TimeSpan.Zero)))
            throw new InvalidDataException("Certification scope is incomplete or unsupported by offline testing.");
    }

    private static void ValidateExecution(CertificationExecution? execution, CertificationReport report)
    {
        if (execution is null)
            return;
        if (execution.StartedAtUtc == default || execution.StartedAtUtc.Offset != TimeSpan.Zero
            || execution.CompletedAtUtc < execution.StartedAtUtc || execution.CompletedAtUtc.Offset != TimeSpan.Zero
            || !double.IsFinite(execution.ElapsedMilliseconds) || execution.ElapsedMilliseconds < 0
            || execution.Probes is null || execution.Probes.Count > report.Evidence.Count
            || execution.Probes.Any(x => x is null || !report.Evidence.Any(e => e.Probe == x.Probe)
                || !double.IsFinite(x.ElapsedMilliseconds) || x.ElapsedMilliseconds < 0)
            || execution.Probes.Select(x => x.Probe).Distinct(StringComparer.Ordinal).Count() != execution.Probes.Count)
            throw new InvalidDataException("Invalid certification execution diagnostics.");
    }

    private static void RejectDuplicateFields(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Duplicate certification field.");
                RejectDuplicateFields(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                RejectDuplicateFields(item);
    }

    internal static bool IsHex(string? value, int count) => value is not null && value.Length == count && value.All(Uri.IsHexDigit);
    private static bool IsContentRevision(string value) => IsHex(value.StartsWith("sha256:", StringComparison.Ordinal) ? value[7..] : value, 64);
    internal static bool SafeToken(string? value) => value is not null && value.Length is > 0 and <= 120
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
