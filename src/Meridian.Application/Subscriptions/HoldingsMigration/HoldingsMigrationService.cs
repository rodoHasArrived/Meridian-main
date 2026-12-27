using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Subscriptions.Models;
using Meridian.Storage.Archival;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// File-based holdings migration: revisioned mapping profiles, read-only retained stages,
/// hash-bound acceptance into the governed account-import run, control-total reconciliation and
/// canonical export. Acceptance is the only step with effects, and those effects are the existing
/// run's (subscriptions and, when requested, a queued opening-balance draft that still requires
/// human approval before posting).
/// </summary>
public sealed class HoldingsMigrationService(
    ConfigStore configuration, PortfolioImportRunService runs, ISecurityResolver? securities = null)
{
    public async Task<HoldingsMigrationProfileRecord> SaveProfileAsync(
        string tenantId, string companyId, HoldingsMigrationProfile profile, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var errors = HoldingsMigrationProfiles.Validate(profile);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors));
        var path = ProfilePath(tenantId, companyId, profile.ProfileId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await AcquireLeaseAsync(path + ".lock", ct);
        var history = File.Exists(path) ? await ReadProfileHistoryAsync(path, ct) : [];
        var hash = HoldingsMigrationProfiles.Hash(profile);
        if (history.LastOrDefault() is { } latest && latest.ProfileHash == hash)
            return latest;
        var record = new HoldingsMigrationProfileRecord(profile, history.Count + 1, hash, actor, DateTimeOffset.UtcNow);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(history.Append(record).ToArray(),
            HoldingsMigrationJsonContext.Default.HoldingsMigrationProfileRecordArray), ct);
        return record;
    }

    /// <summary>The latest revision, or a named historical revision for evidence review.</summary>
    public async Task<HoldingsMigrationProfileRecord?> GetProfileAsync(
        string tenantId, string companyId, string profileId, int? revision = null, CancellationToken ct = default)
    {
        if (profileId == HoldingsSnapshotSchema.CanonicalProfileId)
            return revision is null or 1 ? HoldingsMigrationProfiles.CanonicalRecord : null;
        if (!HoldingsMigrationProfiles.IsValidProfileId(profileId))
            throw new ArgumentException("Profile id must be 1-64 lowercase letters, digits or hyphens.");
        var path = ProfilePath(tenantId, companyId, profileId);
        if (!File.Exists(path))
            return null;
        var history = await ReadProfileHistoryAsync(path, ct);
        return revision is null ? history.LastOrDefault() : history.SingleOrDefault(r => r.Revision == revision);
    }

    /// <summary>
    /// Interprets and retains one file. Restaging identical bytes through the same profile revision
    /// returns the retained stage unchanged.
    /// </summary>
    public async Task<HoldingsMigrationStage> StageAsync(
        string tenantId, string companyId, string actor, string profileId, string fileName, Stream content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var profile = await GetProfileAsync(tenantId, companyId, profileId, null, ct)
            ?? throw new ArgumentException($"Mapping profile '{profileId}' does not exist.");
        var bytes = await ReadBoundedAsync(content, HoldingsSnapshotStager.MaxSourceBytes, ct);
        var stage = HoldingsSnapshotStager.Stage(bytes, fileName, profile, tenantId, companyId, actor, DateTimeOffset.UtcNow);
        var path = StagePath(tenantId, companyId, stage.StageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await AcquireLeaseAsync(path + ".lock", ct);
        if (File.Exists(path))
            return await ReadStageAsync(path, ct);
        stage = Seal(stage);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(stage, HoldingsMigrationJsonContext.Default.HoldingsMigrationStage), ct);
        return stage;
    }

    public async Task<HoldingsMigrationStage?> GetStageAsync(string tenantId, string companyId, string stageId, CancellationToken ct = default)
    {
        var path = StagePath(tenantId, companyId, stageId);
        if (!File.Exists(path))
            return null;
        var stage = await ReadStageAsync(path, ct);
        if (stage.TenantId != tenantId || stage.CompanyId != companyId || stage.StageId != stageId)
            throw new InvalidDataException("The retained stage belongs to another scope.");
        return stage;
    }

    /// <summary>Headers of the most recently staged files in this scope, so a stage can be found again without its id.</summary>
    public async Task<HoldingsStageList> ListStagesAsync(string tenantId, string companyId, int? limit = null, CancellationToken ct = default)
    {
        var (stages, truncated, unreadable) = await ExchangeStageListing.ReadAsync(Path.Combine(Root(tenantId, companyId), "stages"),
            tenantId, companyId, limit, HoldingsMigrationJsonContext.Default.HoldingsStageSummary, ct);
        return new HoldingsStageList(stages, truncated, unreadable);
    }

    /// <summary>
    /// Accepts exactly the previewed population into a governed account-import run. The caller's
    /// stage hash and the profile's current revision must both still match the preview.
    /// </summary>
    public async Task<PortfolioImportRun> AcceptAsync(
        HoldingsMigrationStage stage, HoldingsMigrationAcceptRequest request, PortfolioImportAccountingScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        if (!Sha256Digest.FixedEquals(stage.StageHash, request.ExpectedStageHash))
            throw new InvalidOperationException("The previewed stage does not match this acceptance; review the current stage and accept its hash.");
        var current = await GetProfileAsync(stage.TenantId, stage.CompanyId, stage.ProfileId, null, ct)
            ?? throw new InvalidOperationException("The stage's mapping profile no longer exists; restage the file.");
        if (current.Revision != stage.ProfileRevision || current.ProfileHash != stage.ProfileHash)
            throw new InvalidOperationException(
                $"Mapping profile {stage.ProfileId} changed from revision {stage.ProfileRevision} to {current.Revision} after this preview; restage the file and review it again.");
        if (stage.Status != HoldingsStageStatus.Ready)
            throw new InvalidOperationException("The stage has blocking diagnostics; correct the file and restage. Partial holdings populations are not accepted.");
        if (stage.AccountId is null || stage.AsOfDate is null)
            throw new InvalidOperationException("The stage has no single account and as-of date.");
        if (scope.EffectiveDate != stage.AsOfDate)
            throw new ArgumentException("The import must be effective on the holdings file's as-of date.");
        var snapshot = ToSnapshot(stage);
        var runRequest = new PortfolioImportRunRequest(request.RunId, PortfolioImportRunService.FileBroker,
            new PortfolioImportOptions(SubscribeTrades: request.SubscribeTrades, SubscribeDepth: request.SubscribeDepth,
                CreateWatchlist: request.CreateWatchlist, SkipExisting: true, BrokerAccountId: stage.AccountId),
            scope, request.PrepareOpeningBalances)
        {
            FileSource = new PortfolioImportFileSource(stage.StageId, stage.StageHash, stage.ProfileId, stage.ProfileRevision,
                stage.ProfileHash, stage.SourceSystem, stage.SourceContentHash, snapshot)
        };
        return await runs.RunAsync(runRequest, ct);
    }

    /// <summary>The account-import snapshot a ready stage represents. Requires ticker identities and one cash currency.</summary>
    public static PortfolioSummary ToSnapshot(HoldingsMigrationStage stage)
    {
        var accepted = stage.Rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted).ToArray();
        var positions = accepted.Where(r => r.RecordType == HoldingsRecordType.Position).ToArray();
        var cash = accepted.Where(r => r.RecordType == HoldingsRecordType.Cash).ToArray();
        if (positions.FirstOrDefault(p => p.InstrumentIdType != "TICKER") is { } other)
            throw new InvalidOperationException(
                $"Position {HoldingsSnapshotStager.InstrumentKey(other)} is not ticker-identified; account imports resolve instruments by ticker.");
        if (cash.Length > 1)
            throw new InvalidOperationException("An account import carries one cash balance; multi-currency cash needs FX evidence that this import does not infer.");
        var currency = cash.SingleOrDefault()?.Currency
            ?? positions.Select(p => p.Currency).Distinct(StringComparer.Ordinal).SingleOrDefault()
            ?? throw new InvalidOperationException("The account currency is ambiguous without a cash balance.");
        return new PortfolioSummary(
            PortfolioImportRunService.FileBroker, stage.AccountId!, null, cash.SingleOrDefault()?.Amount, null,
            positions.OrderBy(p => p.InstrumentId, StringComparer.Ordinal).Select(p => new PortfolioPosition(
                p.InstrumentId!, p.Quantity!.Value, p.MarketValue, p.CostBasisPerUnit, null, p.AssetClass, null,
                p.Currency!, p.Quantity < 0m ? "short" : "long")).ToArray(),
            new DateTimeOffset(stage.AsOfDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            currency);
    }

    public async Task<HoldingsReconciliationReport> ReconcileAsync(
        string tenantId, string companyId, string sourceStageId, string? destinationStageId, Guid? destinationRunId, CancellationToken ct = default,
        ExchangeIdentityBasis identityBasis = ExchangeIdentityBasis.SourceIdentifiers)
    {
        if ((destinationStageId is null) == (destinationRunId is null))
            throw new ArgumentException("Name exactly one destination: another stage or an account-import run.");
        var source = await GetStageAsync(tenantId, companyId, sourceStageId, ct)
            ?? throw new ArgumentException("The source stage does not exist.");
        HoldingsReconciliationSide destination;
        if (destinationStageId is not null)
        {
            var other = await GetStageAsync(tenantId, companyId, destinationStageId, ct)
                ?? throw new ArgumentException("The destination stage does not exist.");
            destination = HoldingsReconciler.FromStage(other);
        }
        else
        {
            var run = await runs.GetAsync(tenantId, companyId, destinationRunId!.Value, ct)
                ?? throw new ArgumentException("The destination import run does not exist.");
            var snapshot = run.Snapshot ?? throw new InvalidOperationException("The destination run has not retained a snapshot.");
            destination = HoldingsReconciler.FromSnapshot($"run:{run.Request.RunId:D} ({snapshot.Broker})", snapshot);
        }
        var origin = HoldingsReconciler.FromStage(source);
        if (identityBasis != ExchangeIdentityBasis.SourceIdentifiers && (origin.AsOfDate is null || destination.AsOfDate is null))
            throw new ArgumentException("Matching through the Security Master needs an as-of date on both sides.");
        var identities = await ExchangeIdentityResolver.ResolveAsync(securities, identityBasis,
            new[] { origin, destination }.SelectMany(side => side.Totals.Instruments.Select(i =>
                ((string?)i.InstrumentIdType, (string?)i.InstrumentId, side.AsOfDate ?? default))), ct);
        return HoldingsReconciler.Reconcile(origin, destination, identities);
    }

    public async Task<HoldingsExportResult?> ExportRunAsync(string tenantId, string companyId, Guid runId, CancellationToken ct = default)
    {
        var run = await runs.GetAsync(tenantId, companyId, runId, ct);
        return run?.Snapshot is null ? null : HoldingsSnapshotCsvWriter.FromSnapshot(run.Snapshot);
    }

    private static HoldingsMigrationStage Seal(HoldingsMigrationStage stage)
    {
        var unsealed = stage with { EvidenceHash = null };
        return unsealed with
        {
            EvidenceHash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(unsealed, HoldingsMigrationJsonContext.Default.HoldingsMigrationStage))
        };
    }

    private static async Task<HoldingsMigrationStage> ReadStageAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var stage = await JsonSerializer.DeserializeAsync(stream, HoldingsMigrationJsonContext.Default.HoldingsMigrationStage, ct)
            ?? throw new InvalidDataException("The retained stage is unreadable.");
        if (stage.EvidenceHash is null || !Sha256Digest.FixedEquals(Seal(stage).EvidenceHash, stage.EvidenceHash))
            throw new InvalidDataException("The retained stage failed its content-hash check.");
        return stage;
    }

    private static async Task<IReadOnlyList<HoldingsMigrationProfileRecord>> ReadProfileHistoryAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var history = await JsonSerializer.DeserializeAsync(stream, HoldingsMigrationJsonContext.Default.HoldingsMigrationProfileRecordArray, ct)
            ?? throw new InvalidDataException("The retained profile history is unreadable.");
        for (var i = 0; i < history.Length; i++)
        {
            if (history[i].Revision != i + 1 || history[i].ProfileHash != HoldingsMigrationProfiles.Hash(history[i].Profile))
                throw new InvalidDataException("The retained profile history failed its revision or content-hash check.");
        }
        return history;
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream content, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit)
                throw new ArgumentException($"Exchange files are limited to {limit} bytes.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private string Root(string tenantId, string companyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        return Path.Combine(configuration.GetDataRoot(), "holdings-migrations", Sha256Digest.ComputeUtf8(tenantId + "\n" + companyId));
    }

    private string ProfilePath(string tenantId, string companyId, string profileId)
        => Path.Combine(Root(tenantId, companyId), "profiles", profileId + ".json");

    private string StagePath(string tenantId, string companyId, string stageId)
    {
        if (stageId.Length != 32 || !stageId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ArgumentException("A stage id is 32 lowercase hexadecimal characters.");
        return Path.Combine(Root(tenantId, companyId), "stages", stageId + ".json");
    }

    internal static async Task<FileStream> AcquireLeaseAsync(string path, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline) { await Task.Delay(50, ct); }
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(HoldingsMigrationProfile))]
[JsonSerializable(typeof(HoldingsMigrationProfileRecord[]))]
[JsonSerializable(typeof(HoldingsMigrationStage))]
[JsonSerializable(typeof(HoldingsStageSummary))]
[JsonSerializable(typeof(HoldingsStageList))]
[JsonSerializable(typeof(HoldingsMigrationAcceptRequest))]
[JsonSerializable(typeof(HoldingsReconciliationReport))]
[JsonSerializable(typeof(HoldingsExportResult))]
public partial class HoldingsMigrationJsonContext : JsonSerializerContext;
