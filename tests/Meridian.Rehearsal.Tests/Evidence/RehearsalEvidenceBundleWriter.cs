using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.Integrity;
using Meridian.Rehearsal.Tests.Runner;
using Meridian.Storage.Archival;

namespace Meridian.Rehearsal.Tests.Evidence;

/// <summary>The commit a run is bound to. <see cref="Dirty"/> marks a tree with uncommitted changes.</summary>
public sealed record RehearsalRunIdentity(string Commit, bool Dirty);

/// <summary>Evidence the product itself retained, referenced by its own content hash rather than copied.</summary>
public sealed record RehearsalVaultArtifact(string ArtifactId, string ContentHashSha256);

/// <summary>End-state evidence gathered from the host after the last step.</summary>
public sealed record RehearsalEndState(
    bool LedgerAuditVerified,
    JsonElement? LedgerAuditIntegrity,
    IReadOnlyList<RehearsalVaultArtifact> VaultArtifacts);

public sealed record RehearsalBundleManifest(string Directory, string ManifestPath, string ManifestSha256, string Verdict);

/// <summary>
/// Writes one run's evidence bundle. The manifest lists a SHA-256 for every file and names the
/// commit, so a changed file is detectable. It is hash-bound, not signed, and carries no
/// timestamps: writing the same run twice gives the same bytes.
/// </summary>
public sealed class RehearsalEvidenceBundleWriter
{
    public const string ManifestFileName = "manifest.json";
    public const string VerdictPassed = "passed";
    public const string VerdictFailed = "failed";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public async Task<RehearsalBundleManifest> WriteAsync(
        RehearsalRunResult result, RehearsalRunIdentity identity, RehearsalEndState endState, string outputDirectory, CancellationToken ct)
    {
        var scenario = result.Scenario;
        var directory = Path.Combine(outputDirectory, scenario.Id);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);

        async Task<string> WriteFileAsync(string relativePath, string content)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            await AtomicFileWriter.WriteAsync(Path.Combine(directory, relativePath), bytes, ct).ConfigureAwait(false);
            var hash = Sha256Digest.Compute(bytes);
            files[relativePath.Replace('\\', '/')] = hash;
            return hash;
        }

        var scenarioHash = await WriteFileAsync("scenario.json", scenario.SourceText).ConfigureAwait(false);
        foreach (var bodyFile in scenario.Steps.Select(static s => s.Request?.BodyFile).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            var source = await File.ReadAllTextAsync(Path.Combine(scenario.SourceDirectory, bodyFile), ct).ConfigureAwait(false);
            await WriteFileAsync(Path.Combine("inputs", bodyFile), source).ConfigureAwait(false);
        }

        var stepNodes = new JsonArray();
        var responseFiles = new Dictionary<string, (string Path, string Hash)>(StringComparer.Ordinal);
        for (var index = 0; index < result.Steps.Count; index++)
        {
            var step = result.Steps[index];
            var prefix = Path.Combine("steps", $"{(index + 1).ToString("D3", CultureInfo.InvariantCulture)}-{step.StepId}");
            var node = new JsonObject
            {
                ["id"] = step.StepId,
                ["kind"] = step.Kind,
                ["outcome"] = OutcomeText(step.Outcome),
            };
            if (step.Actor is not null)
                node["actor"] = step.Actor;
            if (step.Method is not null)
                node["request"] = $"{step.Method} {step.Route}";
            if (step.HttpStatus is { } status)
                node["httpStatus"] = status;
            if (step.Failure is not null)
                node["failure"] = step.Failure;
            if (step.RequestBody is not null)
            {
                var path = prefix + ".request.json";
                node["requestFile"] = path.Replace('\\', '/');
                await WriteFileAsync(path, step.RequestBody).ConfigureAwait(false);
            }

            if (step.ResponseBody is not null)
            {
                var path = prefix + ".response.json";
                var hash = await WriteFileAsync(path, step.ResponseBody).ConfigureAwait(false);
                node["responseFile"] = path.Replace('\\', '/');
                node["responseSha256"] = hash;
                responseFiles[step.StepId] = (path.Replace('\\', '/'), hash);
            }

            stepNodes.Add(node);
        }

        var checkpointNodes = new JsonArray();
        foreach (var checkpoint in result.Checkpoints)
        {
            var node = new JsonObject
            {
                ["id"] = checkpoint.CheckpointId,
                ["outcome"] = OutcomeText(checkpoint.Outcome),
                ["step"] = checkpoint.StepId,
                ["covers"] = new JsonArray([.. checkpoint.Covers.Select(static c => (JsonNode)new JsonObject
                {
                    ["item"] = c.Item,
                    ["criteria"] = new JsonArray([.. c.Criteria.Select(static i => (JsonNode)JsonValue.Create(i))]),
                })]),
                ["assertions"] = new JsonArray([.. checkpoint.Assertions.Select(static a => (JsonNode)new JsonObject
                {
                    ["path"] = a.Path,
                    ["expected"] = a.Expectation,
                    ["actual"] = a.Actual,
                    ["passed"] = a.Passed,
                })]),
            };
            if (checkpoint.StepId is not null && responseFiles.TryGetValue(checkpoint.StepId, out var response))
            {
                node["responseFile"] = response.Path;
                node["responseSha256"] = response.Hash;
            }

            checkpointNodes.Add(node);
        }

        var verdict = result.Passed && endState.LedgerAuditVerified ? VerdictPassed : VerdictFailed;
        await WriteFileAsync("summary.md", Summary(result, identity, endState, verdict)).ConfigureAwait(false);

        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["scenarioId"] = scenario.Id,
            ["scenarioSha256"] = scenarioHash,
            ["commit"] = identity.Commit,
            ["dirty"] = identity.Dirty,
            ["evidenceLabel"] = scenario.EvidenceLabel,
            ["verdict"] = verdict,
            ["steps"] = stepNodes,
            ["checkpoints"] = checkpointNodes,
            ["files"] = new JsonArray([.. files.Select(static f => (JsonNode)new JsonObject { ["path"] = f.Key, ["sha256"] = f.Value })]),
            ["vaultArtifacts"] = new JsonArray([.. endState.VaultArtifacts
                .OrderBy(static a => a.ArtifactId, StringComparer.Ordinal)
                .Select(static a => (JsonNode)new JsonObject { ["artifactId"] = a.ArtifactId, ["contentHashSha256"] = a.ContentHashSha256 })]),
            ["ledgerAuditVerified"] = endState.LedgerAuditVerified,
            ["ledgerAuditIntegrity"] = endState.LedgerAuditIntegrity is { } audit ? JsonNode.Parse(audit.GetRawText()) : null,
        };

        var manifestText = Sort(manifest)!.ToJsonString(Indented) + "\n";
        var manifestPath = Path.Combine(directory, ManifestFileName);
        var manifestBytes = Encoding.UTF8.GetBytes(manifestText);
        await AtomicFileWriter.WriteAsync(manifestPath, manifestBytes, ct).ConfigureAwait(false);
        return new(directory, manifestPath, Sha256Digest.Compute(manifestBytes), verdict);
    }

    /// <summary>Re-hashes every file the manifest lists and returns the paths that no longer match.</summary>
    public static async Task<IReadOnlyList<string>> VerifyAsync(string bundleDirectory, CancellationToken ct)
    {
        var manifestText = await File.ReadAllTextAsync(Path.Combine(bundleDirectory, ManifestFileName), ct).ConfigureAwait(false);
        using var manifest = JsonDocument.Parse(manifestText);
        var mismatches = new List<string>();
        foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            var relative = file.GetProperty("path").GetString()!;
            var full = Path.Combine(bundleDirectory, relative);
            if (!File.Exists(full))
            {
                mismatches.Add(relative);
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false);
            if (!Sha256Digest.FixedEquals(Sha256Digest.Compute(bytes), file.GetProperty("sha256").GetString()))
                mismatches.Add(relative);
        }

        return mismatches;
    }

    private static string OutcomeText(RehearsalOutcome outcome) => outcome switch
    {
        RehearsalOutcome.Passed => "passed",
        RehearsalOutcome.Failed => "failed",
        _ => "notReached",
    };

    private static JsonNode? Sort(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject source:
                var sorted = new JsonObject();
                foreach (var (key, value) in source.OrderBy(static p => p.Key, StringComparer.Ordinal).ToArray())
                    sorted[key] = Sort(value?.DeepClone());
                return sorted;
            case JsonArray array:
                return new JsonArray([.. array.Select(static item => Sort(item?.DeepClone()))]);
            default:
                return node?.DeepClone();
        }
    }

    private static string Summary(RehearsalRunResult result, RehearsalRunIdentity identity, RehearsalEndState endState, string verdict)
    {
        var text = new StringBuilder();
        text.Append("# Acceptance rehearsal: ").Append(result.Scenario.Title).Append("\n\n");
        text.Append("- Scenario: `").Append(result.Scenario.Id).Append("`\n");
        text.Append("- Commit: `").Append(identity.Commit).Append(identity.Dirty ? "` (uncommitted changes present)\n" : "`\n");
        text.Append("- Evidence label: ").Append(result.Scenario.EvidenceLabel).Append('\n');
        text.Append("- Verdict: **").Append(verdict).Append("**\n");
        text.Append("- Ledger audit chain verified: ").Append(endState.LedgerAuditVerified ? "yes" : "no").Append("\n\n");
        text.Append("This is synthetic evidence for an owner's acceptance decision. It changes no roadmap status and is not production certification.\n\n");
        text.Append("| Roadmap item | Criterion | Checkpoint | Outcome |\n|---|---|---|---|\n");
        foreach (var row in result.Checkpoints
                     .SelectMany(static c => c.Covers.SelectMany(cover => cover.Criteria.Select(index => (cover.Item, Index: index, c.CheckpointId, c.Outcome))))
                     .OrderBy(static r => r.Item, StringComparer.Ordinal).ThenBy(static r => r.Index).ThenBy(static r => r.CheckpointId, StringComparer.Ordinal))
        {
            text.Append("| ").Append(row.Item).Append(" | ").Append(row.Index.ToString(CultureInfo.InvariantCulture)).Append(" | ")
                .Append(row.CheckpointId).Append(" | ").Append(OutcomeText(row.Outcome)).Append(" |\n");
        }

        return text.ToString();
    }
}
