using System.Text.Json;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Storage.FixedIncome;

/// <summary>
/// Write-once priced bond screens, one file each, partitioned by tenant and company. A study is
/// verified against its owner and content hash whenever it is read.
/// </summary>
/// <remarks>
/// Concurrency posture: each study is one atomic write to a new identity and is never rewritten, so
/// there is no read-modify-write to serialise. The retention limit is a guard, not an exact quota.
/// </remarks>
public sealed class FileBondOpportunityStudyStore(string dataRoot) : IBondOpportunityStudyStore
{
    /// <summary>Most studies one tenant and company may retain.</summary>
    public const int MaximumStudies = 500;

    private readonly string _root = Path.Combine(Path.GetFullPath(dataRoot), "bonds", "opportunity-studies");

    public async Task RetainAsync(string tenantId, string companyId, BondOpportunityStudy study, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(study);
        var directory = Partition(tenantId, companyId);
        if (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.json").Take(MaximumStudies).Count() == MaximumStudies)
            throw new InvalidOperationException($"This company already retains {MaximumStudies} bond studies.");
        var path = Path.Combine(directory, study.StudyId.ToString("N") + ".json");
        if (study.StudyId == Guid.Empty || File.Exists(path))
            throw new InvalidOperationException("A retained bond study cannot be replaced.");
        var payload = JsonSerializer.Serialize(study, BondOpportunityJsonContext.Default.BondOpportunityStudy);
        Directory.CreateDirectory(directory);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(
            new Envelope(1, tenantId, companyId, Sha256Digest.ComputeUtf8(payload), payload)), ct).ConfigureAwait(false);
    }

    public async Task<BondOpportunityStudy?> GetAsync(string tenantId, string companyId, Guid studyId, CancellationToken ct = default)
    {
        var path = Path.Combine(Partition(tenantId, companyId), studyId.ToString("N") + ".json");
        return File.Exists(path) ? await ReadAsync(path, tenantId, companyId, ct).ConfigureAwait(false) : null;
    }

    public async Task<BondOpportunityStudyList> ListAsync(string tenantId, string companyId, CancellationToken ct = default)
    {
        var directory = Partition(tenantId, companyId);
        if (!Directory.Exists(directory))
            return new([], 0);
        var studies = new List<BondOpportunityStudySummary>();
        var unreadable = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var study = await ReadAsync(path, tenantId, companyId, ct).ConfigureAwait(false);
                studies.Add(new(study.StudyId, study.Name, study.SavedAtUtc, study.SavedBy, study.Result.Request.Terms.AsOf,
                    study.Result.Rows.Count, study.Result.Rows.Count(row => row.Shortlisted)));
            }
            catch (InvalidDataException)
            {
                // One damaged file must not hide the others; it is reported, not skipped silently.
                unreadable++;
            }
        }
        return new([.. studies.OrderByDescending(row => row.SavedAtUtc).ThenBy(row => row.StudyId)], unreadable);
    }

    private string Partition(string tenantId, string companyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        return Path.Combine(_root, Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new[] { tenantId, companyId })));
    }

    private static async Task<BondOpportunityStudy> ReadAsync(string path, string tenantId, string companyId, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var envelope = await JsonSerializer.DeserializeAsync<Envelope>(file, cancellationToken: ct).ConfigureAwait(false);
            if (envelope is not { SchemaVersion: 1, Payload: not null } || envelope.TenantId != tenantId || envelope.CompanyId != companyId
                || !Sha256Digest.FixedEquals(envelope.ContentSha256, Sha256Digest.ComputeUtf8(envelope.Payload)))
                throw new InvalidDataException("A retained bond study failed its owner or content check.");
            var study = JsonSerializer.Deserialize(envelope.Payload, BondOpportunityJsonContext.Default.BondOpportunityStudy);
            return study is not null && study.StudyId.ToString("N") == Path.GetFileNameWithoutExtension(path)
                ? study : throw new InvalidDataException("A retained bond study does not match its identity.");
        }
        catch (JsonException ex) { throw new InvalidDataException("A retained bond study is corrupt.", ex); }
    }

    private sealed record Envelope(int SchemaVersion, string TenantId, string CompanyId, string ContentSha256, string Payload);
}
