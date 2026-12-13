using System.Globalization;
using Meridian.Contracts.Lifecycle;

namespace Meridian.Application.Composition.Startup;

/// <summary>
/// The single owner of the data-root readiness rule. The host's <c>data-root</c> lifecycle check
/// and the offline <c>--setup-readiness</c> assessment both evaluate the directory through this
/// class, so a command-line answer cannot disagree with what the running host would report.
/// </summary>
public static class DataRootReadiness
{
    /// <summary>
    /// Free space below which the data-root readiness check reports Degraded. Matches the
    /// critical disk threshold <c>SystemHealthConfig</c> uses (2 GiB): below it WAL and sink
    /// writes are close to failing.
    /// </summary>
    public const long CriticalFreeBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Evaluates a data root on this machine.</summary>
    public static RuntimeReadinessCheckResult Evaluate(string dataRoot) =>
        Evaluate(dataRoot, Directory.Exists, AvailableFreeBytes, CriticalFreeBytes);

    /// <summary>
    /// The data-root readiness result. A missing data root is Failing, which makes the host
    /// NotReady. Low free space is Degraded rather than Failing: the host keeps accepting work
    /// (reads, recovery and freeing space all still need it), while <c>/readyz</c> and the
    /// lifecycle state show the condition before writes start failing. When free space cannot
    /// be measured the check passes on the directory alone.
    /// </summary>
    public static RuntimeReadinessCheckResult Evaluate(
        string dataRoot,
        Func<string, bool> directoryExists,
        Func<string, long?> availableFreeBytes,
        long criticalFreeBytes)
    {
        ArgumentNullException.ThrowIfNull(directoryExists);
        ArgumentNullException.ThrowIfNull(availableFreeBytes);

        if (!directoryExists(dataRoot))
            return new RuntimeReadinessCheckResult(LifecycleCheckStatus.Failing, "Data root is unavailable.");

        var freeBytes = availableFreeBytes(dataRoot);
        if (freeBytes is null)
            return new RuntimeReadinessCheckResult(LifecycleCheckStatus.Passing, "Data root is available.");

        var freeGb = freeBytes.Value / (1024d * 1024d * 1024d);
        return freeBytes.Value < criticalFreeBytes
            ? new RuntimeReadinessCheckResult(
                LifecycleCheckStatus.Degraded,
                string.Create(CultureInfo.InvariantCulture,
                    $"Data root is available but its volume has only {freeGb:F1} GB free; writes will fail when it fills."))
            : new RuntimeReadinessCheckResult(
                LifecycleCheckStatus.Passing,
                string.Create(CultureInfo.InvariantCulture, $"Data root is available ({freeGb:F1} GB free)."));
    }

    /// <summary>
    /// Free bytes on the volume holding <paramref name="path"/>, or <see langword="null"/> when it
    /// cannot be measured. On Unix <see cref="DriveInfo"/> measures the filesystem containing any
    /// path, so the data root itself reports the volume it is mounted on (often not "/"); Windows
    /// needs the drive root.
    /// </summary>
    public static long? AvailableFreeBytes(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var target = OperatingSystem.IsWindows() ? Path.GetPathRoot(fullPath) : fullPath;
            if (string.IsNullOrEmpty(target))
                return null;

            var drive = new DriveInfo(target);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
