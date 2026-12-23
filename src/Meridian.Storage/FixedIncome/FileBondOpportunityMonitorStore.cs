using System.Text.Json;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Storage.FixedIncome;

/// <summary>
/// Scheduled-recheck state of saved bond studies, one file per monitored study, partitioned by tenant
/// and company and kept apart from the immutable studies. Changes are serialised within this process.
/// </summary>
public sealed class FileBondOpportunityMonitorStore(string dataRoot) : IBondOpportunityMonitorStore
{
    private readonly string _root = Path.Combine(Path.GetFullPath(dataRoot), "bonds", "opportunity-monitors");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<BondOpportunityMonitorState?> GetAsync(string tenantId, string companyId, Guid studyId, CancellationToken ct = default)
    {
        var directory = Partition(tenantId, companyId);
        var path = Path.Combine(directory, studyId.ToString("N") + ".json");
        return File.Exists(path) ? await ReadAsync(path, directory, ct).ConfigureAwait(false) : null;
    }

    public Task<BondOpportunityMonitorList> ListAsync(string tenantId, string companyId, CancellationToken ct = default)
        => ReadAllAsync(Partition(tenantId, companyId), ct);

    public async Task<BondOpportunityMonitorList> ListEnabledAsync(CancellationToken ct = default)
    {
        var enabled = new List<BondOpportunityMonitorState>();
        var unreadable = 0;
        if (Directory.Exists(_root))
            foreach (var directory in Directory.EnumerateDirectories(_root).Order(StringComparer.Ordinal))
            {
                var scope = await ReadAllAsync(directory, ct).ConfigureAwait(false);
                enabled.AddRange(scope.States.Where(state => state.Monitor.Enabled));
                unreadable += scope.Unreadable;
            }
        return new(enabled, unreadable);
    }

    public async Task<BondOpportunityMonitorState?> UpdateAsync(string tenantId, string companyId, Guid studyId,
        Func<BondOpportunityMonitorState?, BondOpportunityMonitorState?> change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var directory = Partition(tenantId, companyId);
        var path = Path.Combine(directory, studyId.ToString("N") + ".json");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = File.Exists(path) ? await ReadAsync(path, directory, ct).ConfigureAwait(false) : null;
            if (change(current) is not { } next)
                return current;
            if (next.TenantId != tenantId || next.CompanyId != companyId || next.Monitor.StudyId != studyId)
                throw new InvalidOperationException("A bond study monitor cannot move to another owner or study.");
            Directory.CreateDirectory(directory);
            await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(next,
                BondOpportunityMonitorJsonContext.Default.BondOpportunityMonitorState), ct).ConfigureAwait(false);
            return next;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string Partition(string tenantId, string companyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        return Path.Combine(_root, Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new[] { tenantId, companyId })));
    }

    private async Task<BondOpportunityMonitorList> ReadAllAsync(string directory, CancellationToken ct)
    {
        if (!Directory.Exists(directory))
            return new([], 0);
        var unreadable = 0;
        var states = new List<BondOpportunityMonitorState>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            { states.Add(await ReadAsync(path, directory, ct).ConfigureAwait(false)); }
            catch (InvalidDataException)
            {
                // The others keep running; the count makes the stopped one visible.
                unreadable++;
            }
        }
        return new(states, unreadable);
    }

    /// <summary>A file that names another owner than its folder is never used: it would run with the wrong tenant's data.</summary>
    private async Task<BondOpportunityMonitorState> ReadAsync(string path, string directory, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var state = await JsonSerializer.DeserializeAsync(file, BondOpportunityMonitorJsonContext.Default.BondOpportunityMonitorState, ct).ConfigureAwait(false);
            return state is { Monitor.Runs: not null } && !string.IsNullOrWhiteSpace(state.TenantId) && !string.IsNullOrWhiteSpace(state.CompanyId)
                && Partition(state.TenantId, state.CompanyId) == directory && state.Monitor.StudyId.ToString("N") == Path.GetFileNameWithoutExtension(path)
                ? state : throw new InvalidDataException("A bond study schedule does not match its owner or study.");
        }
        catch (JsonException ex) { throw new InvalidDataException("A bond study schedule is corrupt.", ex); }
    }
}
