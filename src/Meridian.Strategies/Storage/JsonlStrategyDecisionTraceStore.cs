using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Etl;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Storage;

/// <summary>
/// One append-only JSONL history per run under <c>strategies/decision-traces</c>, named by the
/// SHA-256 of the run id so any run id is a safe file name and two runs never share a file.
/// </summary>
/// <remarks>
/// Each append is one write flushed to disk (<see cref="DurableLineAppender.AppendLinesAsync"/>),
/// so a host that crashes keeps every line it appended before the crash. A line torn by the crash
/// is counted as unreadable on read and never repaired. Lines are never rewritten: a later
/// version of a decision is a later line, and the latest one wins.
/// </remarks>
public sealed class JsonlStrategyDecisionTraceStore : IStrategyDecisionTraceStore
{
    private readonly string _directory;

    public JsonlStrategyDecisionTraceStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _directory = Path.Combine(Path.GetFullPath(dataRoot), "strategies", "decision-traces");
    }

    /// <summary>The history file for <paramref name="runId"/>.</summary>
    internal string PathFor(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return Path.Combine(_directory, Sha256Digest.ComputeUtf8(runId) + ".jsonl");
    }

    /// <inheritdoc />
    public Task AppendAsync(string runId, IReadOnlyList<StoredStrategyDecisionTrace> lines, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count == 0)
            return Task.CompletedTask;

        var serialized = new string[lines.Count];
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index] ?? throw new ArgumentException("A decision trace line cannot be null.", nameof(lines));
            if (!string.Equals(line.RunId, runId, StringComparison.Ordinal))
                throw new ArgumentException("A decision trace line can only be appended to its own run.", nameof(lines));
            if (line.Kind == StoredStrategyDecisionTraceKinds.Decision && line.Decision is null)
                throw new ArgumentException("A decision line must carry its decision record.", nameof(lines));
            serialized[index] = JsonSerializer.Serialize(line, StrategyDecisionTraceJsonContext.Default.StoredStrategyDecisionTrace);
        }

        return DurableLineAppender.AppendLinesAsync(PathFor(runId), serialized, ct);
    }

    /// <inheritdoc />
    public async Task<StrategyDecisionTraceLoad> LoadAsync(string runId, CancellationToken ct = default)
    {
        if (JsonlHistoryFile.OpenOrNull(PathFor(runId)) is not { } opened)
            return StrategyDecisionTraceLoad.Empty;

        var order = new List<Guid>();
        var latest = new Dictionary<Guid, StoredStrategyDecisionTrace>();
        StoredStrategyDecisionTrace? truncation = null;
        var retained = 0;
        var unreadable = 0;
        long bytes = 0;
        await using var stream = opened;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            bytes += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            StoredStrategyDecisionTrace? stored;
            try
            {
                stored = JsonSerializer.Deserialize(line, StrategyDecisionTraceJsonContext.Default.StoredStrategyDecisionTrace);
            }
            catch (JsonException)
            {
                unreadable++;
                continue;
            }

            if (stored is null || !string.Equals(stored.RunId, runId, StringComparison.Ordinal))
            {
                unreadable++;
                continue;
            }

            if (stored.Kind == StoredStrategyDecisionTraceKinds.Truncated)
            {
                retained++;
                truncation ??= stored;
                continue;
            }

            if (stored.Kind != StoredStrategyDecisionTraceKinds.Decision || stored.Decision is not { } decision)
            {
                unreadable++;
                continue;
            }

            retained++;
            if (!latest.ContainsKey(decision.SignalId))
                order.Add(decision.SignalId);
            latest[decision.SignalId] = stored;
        }

        return new StrategyDecisionTraceLoad(
            order.Select(signal => latest[signal]).ToArray(), truncation, retained, unreadable, bytes);
    }
}
