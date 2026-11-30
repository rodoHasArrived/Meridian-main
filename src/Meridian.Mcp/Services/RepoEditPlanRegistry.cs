using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Meridian.Mcp.Services;

/// <summary>
/// Records the edit plans that <c>preview_repo_edit</c> wrote in this server process, so
/// <c>apply_repo_edit</c> only applies a plan that came from a preview and has not changed since.
/// </summary>
/// <remarks>
/// Each plan is keyed by its full path and stores the SHA-256 of the plan file as written. A plan
/// can be applied once: <see cref="TryConsume"/> removes the record. Records live in memory only,
/// so a server restart requires a new preview. This guards against hand-written, edited, or replayed
/// plans; it does not stop a writer that swaps the file between the hash check and the edit tool
/// reading it.
/// </remarks>
public sealed class RepoEditPlanRegistry
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ConcurrentDictionary<string, string> _plans = new(PathComparer);

    /// <summary>Records the current contents of a plan file produced by a preview.</summary>
    public void Record(string planPath)
        => _plans[Path.GetFullPath(planPath)] = HashFile(planPath);

    /// <summary>
    /// Removes and accepts the record for <paramref name="planPath"/> when the file still has the
    /// hash recorded at preview time.
    /// </summary>
    public PlanCheck TryConsume(string planPath)
    {
        var key = Path.GetFullPath(planPath);
        if (!_plans.ContainsKey(key))
            return PlanCheck.NotPreviewed;

        var hash = HashFile(planPath);
        if (_plans.TryRemove(new KeyValuePair<string, string>(key, hash)))
            return PlanCheck.Accepted;

        return _plans.ContainsKey(key) ? PlanCheck.ChangedSincePreview : PlanCheck.NotPreviewed;
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

/// <summary>Outcome of checking a plan against <see cref="RepoEditPlanRegistry"/>.</summary>
public enum PlanCheck
{
    /// <summary>The plan matches its preview and its record was consumed.</summary>
    Accepted,

    /// <summary>No preview in this server process produced the plan, or it was already applied.</summary>
    NotPreviewed,

    /// <summary>The plan file's contents differ from what the preview wrote.</summary>
    ChangedSincePreview,
}
