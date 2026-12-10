using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>Immutable, test-only evidence packet. The digest is not a signature or production authority.
/// No raw request, response, exception, secret, account identifier, or wall-clock timing is serialized.</summary>
internal sealed record CertificationPacket(int SchemaVersion, string Notice, string SourceRevision, CertificationReport Report);

internal static class CertificationReportStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };

    public static string Write(string directory, string sourceRevision, CertificationReport report)
    {
        if (!IsHex(sourceRevision, 40) || !SafeToken(report.Capability) ||
            report.Evidence.Count == 0 || report.Evidence.Select(x => x.Probe).Distinct(StringComparer.Ordinal).Count() != report.Evidence.Count ||
            report.Evidence.Any(x => !SafeToken(x.Probe) || !SafeToken(x.Code) || !Enum.IsDefined(x.Outcome)
                || (x.ScenarioDigest != null && !IsHex(x.ScenarioDigest, 64))
                || (x.ReceiptId != null && !IsHex(x.ReceiptId.StartsWith("sha256:", StringComparison.Ordinal) ? x.ReceiptId[7..] : x.ReceiptId, 64))))
            throw new InvalidDataException("Cannot retain certification with invalid revision, duplicate probes or unapproved evidence fields.");
        var packet = new CertificationPacket(1, "SYNTHETIC DATA — OFFLINE TEST EVIDENCE ONLY", sourceRevision,
            new(report.Capability, report.Evidence.OrderBy(x => x.Probe, StringComparer.Ordinal).ToArray()));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet, Options);
        string digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, digest + ".json");
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path))
            {
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("Certification packet digest collision or tampering.");
            }
            return path;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static CertificationPacket ReadVerified(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(Path.GetFileNameWithoutExtension(path), digest, StringComparison.Ordinal))
            throw new InvalidDataException("Certification packet failed content-digest verification.");
        return JsonSerializer.Deserialize<CertificationPacket>(bytes, Options)
            ?? throw new InvalidDataException("Certification packet was empty.");
    }

    private static bool IsHex(string value, int count) => value.Length == count && value.All(Uri.IsHexDigit);
    private static bool SafeToken(string value) => value.Length is > 0 and <= 120 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
