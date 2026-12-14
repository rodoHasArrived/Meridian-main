using System.Diagnostics;
using Meridian.Rehearsal.Tests.Evidence;
using Meridian.Rehearsal.Tests.Runner;
using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests.Hosting;

/// <summary>One scenario on one fresh host: run the steps, then read the end state.</summary>
public static class RehearsalSession
{
    public static async Task<(RehearsalRunResult Result, RehearsalEndState EndState)> RunAsync(RehearsalScenario scenario, CancellationToken ct)
    {
        await using var host = await RehearsalHost.StartAsync(scenario, ct).ConfigureAwait(false);
        var runner = new RehearsalRunner([new HttpStepHandler(), new AdvanceClockStepHandler(), new ServiceStepHandler(host)]);
        var result = await runner.RunAsync(new RehearsalContext(scenario, host.Clock, host.ClientFor), ct).ConfigureAwait(false);
        var endState = await host.ReadEndStateAsync(host.AuditActor, ct).ConfigureAwait(false);
        var vault = result.RetainedArtifacts.Select(static a => new RehearsalVaultArtifact(a.ArtifactId, a.ContentHashSha256)).ToArray();
        return (result, endState with { VaultArtifacts = vault });
    }

    /// <summary>Where bundles are written; a relative override resolves against the repository root. CI uploads this directory.</summary>
    public static string OutputDirectory()
        => Environment.GetEnvironmentVariable("MERIDIAN_REHEARSAL_OUTPUT") is { Length: > 0 } configured
            ? Path.GetFullPath(configured, RepositoryRoot.Find())
            : Path.Combine(RepositoryRoot.Find(), "artifacts", "acceptance-rehearsal");

    /// <summary>The commit from CI, else from git; an unknown commit is recorded as such and marked dirty.</summary>
    public static RehearsalRunIdentity Identity()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_SHA") is { Length: > 0 } sha)
            return new(sha, Dirty: false);
        var commit = Git("rev-parse HEAD");
        return commit is null ? new("unknown", Dirty: true) : new(commit, Dirty: Git("status --porcelain") is not "");
    }

    private static string? Git(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = RepositoryRoot.Find(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}
