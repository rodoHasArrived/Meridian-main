using Meridian.Core.IO;
using System.Text.Json;
using Meridian.Contracts.CashFlows;
using Meridian.Storage;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>Write-once replay packets. A retry reads its retained packet before looking up live inputs.</summary>
public sealed class FileContractualCashFlowRunStore(StorageOptions options) : IContractualCashFlowRunStore
{
    private readonly string _root = Path.Combine(options.RootPath, "contractual-cashflow-runs");

    public async Task<ContractualCashFlowRun?> GetAsync(string subjectKind, Guid subjectId, Guid runId, CancellationToken ct = default)
    {
        var path = FilePath(subjectKind, subjectId, runId);
        if (!File.Exists(path))
            return null;
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        var retained = await JsonSerializer.DeserializeAsync(input, ContractualCashFlowJsonContext.Default.ContractualCashFlowRun, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Empty contractual cash-flow run.");
        if (retained.SubjectKind != subjectKind || retained.SubjectId != subjectId || retained.RunId != runId
            || !ContractualCashFlowEngine.Verify(retained) || !ValidAttestationContext(retained))
            throw new InvalidDataException("Contractual cash-flow replay packet failed identity or output verification.");
        return retained;
    }

    public async Task<ContractualCashFlowRun> SaveAsync(ContractualCashFlowRun run, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(run.Actor) || !run.Result.IsCalculated || !ContractualCashFlowEngine.Verify(run)
            || !ValidAttestationContext(run))
            throw new ArgumentException("Only a calculated, reproducible run with an authenticated actor may be retained.");
        var path = FilePath(run.SubjectKind, run.SubjectId, run.RunId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(file, run, ContractualCashFlowJsonContext.Default.ContractualCashFlowRun, ct).ConfigureAwait(false);
                await file.FlushAsync(ct).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            try
            { ExclusiveFilePublisher.PublishNew(staging, path); }
            catch (IOException) when (File.Exists(path))
            {
                var retained = await GetAsync(run.SubjectKind, run.SubjectId, run.RunId, ct).ConfigureAwait(false);
                if (retained is null || ContractualCashFlowEngine.Hash(retained.Request) != ContractualCashFlowEngine.Hash(run.Request)
                    || retained.AttestationContext != run.AttestationContext
                    || retained.AttestationContext is not null && !string.Equals(retained.Actor, run.Actor, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Run identity is already bound to a different projection request.");
                return retained;
            }
            return run;
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    public async Task<IReadOnlyList<ContractualCashFlowRunListing>> ListAsync(string subjectKind, Guid subjectId, CancellationToken ct = default)
    {
        var directory = SubjectDirectory(subjectKind, subjectId);
        if (!Directory.Exists(directory))
            return [];
        var listings = new List<ContractualCashFlowRunListing>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            // Staging files end in .tmp; only a completed write-once packet named by its run identity is listed.
            if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var runId) || runId == Guid.Empty)
                continue;
            try
            {
                var run = await GetAsync(subjectKind, subjectId, runId, ct).ConfigureAwait(false);
                if (run is not null)
                    listings.Add(new(runId, run, null));
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or NotSupportedException)
            {
                listings.Add(new(runId, null, "The retained packet failed identity or output verification and cannot be replayed."));
            }
        }
        return listings
            .OrderByDescending(static l => l.Run?.RecordedAt ?? DateTimeOffset.MinValue)
            .ThenBy(static l => l.RunId)
            .ToArray();
    }

    private static bool ValidAttestationContext(ContractualCashFlowRun run) => run.AttestationContext is not { } context
        || context.SchemaVersion == 1
        && !string.IsNullOrWhiteSpace(context.TenantId) && !string.IsNullOrWhiteSpace(context.CompanyId)
        && !string.IsNullOrWhiteSpace(context.PreparedBy) && !string.IsNullOrWhiteSpace(run.Actor)
        && string.Equals(context.PreparedBy.Trim(), run.Actor.Trim(), StringComparison.OrdinalIgnoreCase)
        && Enum.IsDefined(context.Origin);

    private string FilePath(string kind, Guid subjectId, Guid runId)
    {
        if (runId == Guid.Empty)
            throw new ArgumentException("A supported subject kind and non-empty subject/run identities are required.");
        return Path.Combine(SubjectDirectory(kind, subjectId), runId.ToString("N") + ".json");
    }

    private string SubjectDirectory(string kind, Guid subjectId)
    {
        if (!ContractualCashFlowSubjectKinds.IsSupported(kind) || subjectId == Guid.Empty)
            throw new ArgumentException("A supported subject kind and non-empty subject/run identities are required.");
        return Path.Combine(_root, kind, subjectId.ToString("N"));
    }
}
