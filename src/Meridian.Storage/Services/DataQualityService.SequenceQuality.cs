using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Services;

public sealed partial class DataQualityService
{
    private readonly record struct SequenceQuality(
        (double Score, string[] Issues) Consistency,
        (double Score, string[] Issues) Continuity,
        bool RetryContinuity);

    private async Task<SequenceQuality> CalculateSequenceQualityAsync(string path, CancellationToken ct)
    {
        var duplicates = 0;
        var schemaViolations = 0;
        var totalLines = 0;
        var physicalLine = 0;
        var gaps = 0;
        long lastSequence = -1;
        HashSet<long>? seenSequences = null;
        Exception? consistencyFailure = null;
        Exception? continuityFailure = null;
        var retryContinuity = false;

        // The observers have independent failure contracts. A consistency observer failure
        // must not prevent continuity from inspecting the remaining immutable input.
        try
        {
            seenSequences = new HashSet<long>();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            consistencyFailure = exception;
        }

        try
        {
            await foreach (var line in File.ReadLinesAsync(path, ct))
            {
                physicalLine++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (consistencyFailure is null)
                    totalLines++;

                long? sequence = null;
                JsonException? parseFailure = null;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("Sequence", out var property))
                        sequence = property.GetInt64();
                }
                catch (JsonException exception)
                {
                    parseFailure = exception;
                }

                if (consistencyFailure is null)
                {
                    try
                    {
                        if (parseFailure is not null)
                        {
                            schemaViolations++;
                            _logger.LogDebug(parseFailure, "Schema violation at line {LineNumber} in {FilePath}", totalLines, path);
                        }
                        else if (sequence is { } value && !seenSequences!.Add(value))
                        {
                            duplicates++;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        consistencyFailure = exception;
                        seenSequences = null;
                    }
                }

                if (continuityFailure is null)
                {
                    try
                    {
                        if (parseFailure is not null)
                        {
                            _logger.LogDebug(parseFailure, "JSON parsing error at line {LineNumber} during continuity check of {FilePath}", physicalLine, path);
                        }
                        else if (sequence is { } value)
                        {
                            if (lastSequence >= 0 && value != lastSequence + 1 && value > lastSequence)
                                gaps++;
                            lastSequence = value;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        continuityFailure = exception;
                    }
                }

                if (consistencyFailure is not null && continuityFailure is not null)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The old continuity pass got a fresh attempt after a consistency read/parse
            // failure. Keep that exceptional path, including potentially transient I/O.
            consistencyFailure ??= exception;
            retryContinuity = continuityFailure is null;
        }

        (double Score, string[] Issues) consistency;
        if (consistencyFailure is not null)
        {
            _logger.LogWarning(consistencyFailure, "Consistency check failed for {FilePath}", path);
            consistency = (0.5, ["Could not read file for consistency check"]);
        }
        else
        {
            var issues = new List<string>();
            if (duplicates > 0)
                issues.Add($"{duplicates} duplicate events");
            if (schemaViolations > 0)
                issues.Add($"{schemaViolations} schema violations");
            // Keep the original denominator and order of floating-point operations.
            var score = totalLines == 0
                ? 1.0
                : Math.Max(0, 1.0 - (double)duplicates / totalLines - (double)schemaViolations / totalLines);
            consistency = (score, issues.ToArray());
        }

        (double Score, string[] Issues) continuity;
        if (continuityFailure is not null)
        {
            _logger.LogWarning(continuityFailure, "Continuity check failed for {FilePath}", path);
            continuity = (0.5, ["Could not read file for continuity check"]);
        }
        else
        {
            var score = gaps == 0 ? 1.0 : Math.Max(0.5, 1.0 - (gaps * 0.1));
            continuity = (score, gaps > 0 ? [$"{gaps} sequence gaps detected"] : []);
        }

        return new SequenceQuality(consistency, continuity, retryContinuity);
    }

    // Recovery path only: preserve the previous independent continuity read and fallback.
    private async Task<(double Score, string[] Issues)> CalculateContinuityAfterFailureAsync(string path, CancellationToken ct)
    {
        var issues = new List<string>();
        var gaps = 0;
        long lastSeq = -1;
        var lineNumber = 0;

        try
        {
            await foreach (var line in File.ReadLinesAsync(path, ct))
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("Sequence", out var seqProp))
                    {
                        var seq = seqProp.GetInt64();
                        if (lastSeq >= 0 && seq != lastSeq + 1 && seq > lastSeq)
                        {
                            gaps++;
                        }
                        lastSeq = seq;
                    }
                }
                catch (JsonException ex)
                {
                    _logger.LogDebug(ex, "JSON parsing error at line {LineNumber} during continuity check of {FilePath}", lineNumber, path);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Continuity check failed for {FilePath}", path);
            return (0.5, new[] { "Could not read file for continuity check" });
        }

        var score = gaps == 0 ? 1.0 : Math.Max(0.5, 1.0 - (gaps * 0.1));

        if (gaps > 0)
            issues.Add($"{gaps} sequence gaps detected");

        return (score, issues.ToArray());
    }

}
