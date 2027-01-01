using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.UI;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Archival;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// File-based open-lot exchange: revisioned mapping profiles, read-only retained stages, tie-out to a
/// holdings snapshot, comparison with another system's lots, and canonical export. Everything retained is
/// evidence; no lot of record, holding or journal is created or changed.
/// </summary>
public sealed class LotExchangeService(ConfigStore configuration, HoldingsMigrationService holdings, ISecurityResolver? securities = null)
{
    public async Task<LotExchangeProfileRecord> SaveProfileAsync(
        string tenantId, string companyId, LotExchangeProfile profile, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var errors = LotExchangeProfiles.Validate(profile);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors));
        var path = ProfilePath(tenantId, companyId, profile.ProfileId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await HoldingsMigrationService.AcquireLeaseAsync(path + ".lock", ct);
        var history = File.Exists(path) ? await ReadProfileHistoryAsync(path, ct) : [];
        var hash = LotExchangeProfiles.Hash(profile);
        if (history.LastOrDefault() is { } latest && latest.ProfileHash == hash)
            return latest;
        var record = new LotExchangeProfileRecord(profile, history.Count + 1, hash, actor, DateTimeOffset.UtcNow);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(history.Append(record).ToArray(),
            LotExchangeJsonContext.Default.LotExchangeProfileRecordArray), ct);
        return record;
    }

    /// <summary>The latest revision, or a named historical revision for evidence review.</summary>
    public async Task<LotExchangeProfileRecord?> GetProfileAsync(
        string tenantId, string companyId, string profileId, int? revision = null, CancellationToken ct = default)
    {
        if (profileId == LotExchangeSchema.CanonicalProfileId)
            return revision is null or 1 ? LotExchangeProfiles.CanonicalRecord : null;
        if (!HoldingsMigrationProfiles.IsValidProfileId(profileId))
            throw new ArgumentException("Profile id must be 1-64 lowercase letters, digits or hyphens.");
        var path = ProfilePath(tenantId, companyId, profileId);
        if (!File.Exists(path))
            return null;
        var history = await ReadProfileHistoryAsync(path, ct);
        return revision is null ? history.LastOrDefault() : history.SingleOrDefault(r => r.Revision == revision);
    }

    /// <summary>The latest revision of every saved profile, after the built-in canonical profile.</summary>
    public async Task<LotProfileList> ListProfilesAsync(string tenantId, string companyId, CancellationToken ct = default)
    {
        var profiles = new List<LotExchangeProfileRecord> { LotExchangeProfiles.CanonicalRecord };
        var unreadable = 0;
        var directory = Path.Combine(Root(tenantId, companyId), "profiles");
        foreach (var path in Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            try
            {
                if ((await ReadProfileHistoryAsync(path, ct)).LastOrDefault() is { } latest)
                    profiles.Add(latest);
                else
                    unreadable++;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                unreadable++;
            }
        }
        return new LotProfileList(profiles, unreadable);
    }

    /// <summary>
    /// Interprets and retains one file. Restaging identical bytes through the same profile revision returns
    /// the retained stage unchanged.
    /// </summary>
    public async Task<LotExchangeStage> StageAsync(
        string tenantId, string companyId, string actor, string profileId, string fileName, Stream content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var profile = await GetProfileAsync(tenantId, companyId, profileId, null, ct)
            ?? throw new ArgumentException($"Mapping profile '{profileId}' does not exist.");
        var bytes = await HoldingsMigrationService.ReadBoundedAsync(content, HoldingsSnapshotStager.MaxSourceBytes, ct);
        var stage = LotExchangeStager.Stage(bytes, fileName, profile, tenantId, companyId, actor, DateTimeOffset.UtcNow);
        var path = StagePath(tenantId, companyId, stage.StageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await HoldingsMigrationService.AcquireLeaseAsync(path + ".lock", ct);
        if (File.Exists(path))
            return await ReadStageAsync(path, tenantId, companyId, stage.StageId, ct);
        stage = Seal(stage);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(stage, LotExchangeJsonContext.Default.LotExchangeStage), ct);
        return stage;
    }

    public async Task<LotExchangeStage?> GetStageAsync(string tenantId, string companyId, string stageId, CancellationToken ct = default)
    {
        var path = StagePath(tenantId, companyId, stageId);
        if (!File.Exists(path))
            return null;
        return await ReadStageAsync(path, tenantId, companyId, stageId, ct);
    }

    /// <summary>Headers of the most recently staged files in this scope, so a stage can be found again without its id.</summary>
    public async Task<LotStageList> ListStagesAsync(string tenantId, string companyId, int? limit = null, CancellationToken ct = default)
    {
        var (stages, truncated, unreadable) = await ExchangeStageListing.ReadAsync(Path.Combine(Root(tenantId, companyId), "stages"),
            tenantId, companyId, limit, LotExchangeJsonContext.Default.LotStageSummary, ct);
        return new LotStageList(stages, truncated, unreadable);
    }

    /// <summary>Compares the open lots with the position each one belongs to in a holdings snapshot of the same date. Read-only.</summary>
    public async Task<LotTieOutReport> TieOutAsync(
        string tenantId, string companyId, string stageId, string holdingsStageId, ExchangeIdentityBasis identityBasis, CancellationToken ct = default)
    {
        var lots = await RequireStageAsync(tenantId, companyId, stageId, "lot", ct);
        var snapshot = await holdings.GetStageAsync(tenantId, companyId, holdingsStageId, ct)
            ?? throw new ArgumentException("The holdings stage does not exist.");
        var identities = await ExchangeIdentityResolver.ResolveAsync(securities, identityBasis, Observations(lots)
            .Concat(snapshot.ControlTotals.Instruments.Select(i => ((string?)i.InstrumentIdType, (string?)i.InstrumentId, snapshot.AsOfDate ?? default))), ct);
        return LotReconciler.TieOut(lots, snapshot, identities);
    }

    /// <summary>Compares the open lots two systems state for the same date, lot by lot or acquisition date by acquisition date. Read-only.</summary>
    public async Task<LotComparisonReport> CompareAsync(
        string tenantId, string companyId, string sourceStageId, string destinationStageId, LotMatchBasis matchBasis,
        ExchangeIdentityBasis identityBasis, CancellationToken ct = default)
    {
        if (sourceStageId == destinationStageId)
            throw new ArgumentException("Choose two different lot files; a file always agrees with itself.");
        var source = await RequireStageAsync(tenantId, companyId, sourceStageId, "source lot", ct);
        var destination = await RequireStageAsync(tenantId, companyId, destinationStageId, "destination lot", ct);
        var identities = await ExchangeIdentityResolver.ResolveAsync(securities, identityBasis, Observations(source).Concat(Observations(destination)), ct);
        return LotReconciler.Compare(source, destination, matchBasis, identities);
    }

    private async Task<LotExchangeStage> RequireStageAsync(string tenantId, string companyId, string stageId, string name, CancellationToken ct)
        => await GetStageAsync(tenantId, companyId, stageId, ct) ?? throw new ArgumentException($"The {name} stage does not exist.");

    private static IEnumerable<(string? Type, string? Id, DateOnly Date)> Observations(LotExchangeStage stage)
        => stage.AcceptedLots.Select(l => (l.InstrumentIdType, l.InstrumentId, stage.AsOfDate ?? default));

    private static LotExchangeStage Seal(LotExchangeStage stage)
    {
        var unsealed = stage with { EvidenceHash = null };
        return unsealed with { EvidenceHash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(unsealed, LotExchangeJsonContext.Default.LotExchangeStage)) };
    }

    private static async Task<LotExchangeStage> ReadStageAsync(string path, string tenantId, string companyId, string stageId, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var stage = await JsonSerializer.DeserializeAsync(stream, LotExchangeJsonContext.Default.LotExchangeStage, ct)
            ?? throw new InvalidDataException("The retained stage is unreadable.");
        if (stage.EvidenceHash is null || !Sha256Digest.FixedEquals(Seal(stage).EvidenceHash, stage.EvidenceHash))
            throw new InvalidDataException("The retained stage failed its content-hash check.");
        if (stage.TenantId != tenantId || stage.CompanyId != companyId || stage.StageId != stageId)
            throw new InvalidDataException("The retained lot file does not match the requested file or company. Ask an administrator to check the retained files before trying again.");
        return stage;
    }

    private static async Task<IReadOnlyList<LotExchangeProfileRecord>> ReadProfileHistoryAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var history = await JsonSerializer.DeserializeAsync(stream, LotExchangeJsonContext.Default.LotExchangeProfileRecordArray, ct)
            ?? throw new InvalidDataException("The retained profile history is unreadable.");
        for (var i = 0; i < history.Length; i++)
        {
            if (history[i].Revision != i + 1 || history[i].ProfileHash != LotExchangeProfiles.Hash(history[i].Profile))
                throw new InvalidDataException("The retained profile history failed its revision or content-hash check.");
        }
        return history;
    }

    private string Root(string tenantId, string companyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        return Path.Combine(configuration.GetDataRoot(), "open-lot-exchange", Sha256Digest.ComputeUtf8(tenantId + "\n" + companyId));
    }

    private string ProfilePath(string tenantId, string companyId, string profileId)
        => Path.Combine(Root(tenantId, companyId), "profiles", profileId + ".json");

    private string StagePath(string tenantId, string companyId, string stageId)
    {
        if (stageId.Length != 32 || !stageId.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("A stage id is 32 lowercase hexadecimal characters.");
        return Path.Combine(Root(tenantId, companyId), "stages", stageId + ".json");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(LotExchangeProfile))]
[JsonSerializable(typeof(LotExchangeProfileRecord))]
[JsonSerializable(typeof(LotExchangeProfileRecord[]))]
[JsonSerializable(typeof(LotProfileList))]
[JsonSerializable(typeof(LotExchangeStage))]
[JsonSerializable(typeof(LotStageSummary))]
[JsonSerializable(typeof(LotStageList))]
[JsonSerializable(typeof(LotTieOutReport))]
[JsonSerializable(typeof(LotComparisonReport))]
public partial class LotExchangeJsonContext : JsonSerializerContext;
