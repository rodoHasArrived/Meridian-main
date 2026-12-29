using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;

namespace Meridian.Backtesting.StrategyBuilder;

public sealed record StrategyTermChange(string TermPath, string ReferenceField, string PreviousValue,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ProposedValue);
public sealed record StrategyResearchTermMatch(string DefinitionId, string DefinitionRevision, string EvidenceId,
    DateTimeOffset RecordedAt, IReadOnlyList<StrategyBuilderSecurityTermInput> Inputs);
public sealed record StrategyResearchTermLineage(string ReceiptId, Guid SecurityId, long CanonicalVersion,
    IReadOnlyList<StrategyTermChange> ChangedTerms, int ScannedRecords, int UnknownRecords, bool Truncated,
    IReadOnlyList<StrategyResearchTermMatch> Matches, string? NextCursor);

public sealed partial class StrategyBuilderEvidenceStore
{
    private const int MaxLineageDefinitions = 50;
    private const int MaxLineageEvidence = 100;

    // The cursor is a position in an ordered, authorized scan. Its components are never used as paths.
    private sealed record Cursor(string Receipt, string Definition, string? LastFile);
    private sealed record ChangedInput(StrategyTermChange Change, decimal Previous);

    /// <summary>Searches the caller's retained evidence, including deleted definitions. No saved research is executed.</summary>
    public async Task<StrategyResearchTermLineage> FindTermLineageAsync(SecurityMasterImpactPreviewReceipt receipt,
        string? cursor = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var changes = ChangedInputs(receipt);
        var matches = new List<StrategyResearchTermMatch>();
        var scanned = 0;
        var unknown = 0;
        string? next = null;
        var scope = receipt.Scope;
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.CompanyId);
        var after = cursor is null ? null : DecodeCursor(cursor, receipt.ContentSha256);
        if (changes.Count > 0)
        {
            var root = Path.Combine(_root, StrategyDefinitionStore.ScopeKey(scope.TenantId, scope.CompanyId));
            var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            string[] definitions;
            try
            {
                definitions = Directory.EnumerateDirectories(root, "*", options)
                    .Select(dir => Path.GetFileName(dir)).Where(StrategyDefinitionStore.IsValidId)
                    .Where(id => after is null || string.CompareOrdinal(id, after.Definition) > 0
                        || (id == after.Definition && after.LastFile is not null))
                    .Order(StringComparer.Ordinal).Take(MaxLineageDefinitions + 1).ToArray();
            }
            catch (DirectoryNotFoundException) { definitions = []; }

            foreach (var definitionId in definitions.Take(MaxLineageDefinitions))
            {
                ct.ThrowIfCancellationRequested();
                var remaining = MaxLineageEvidence - scanned;
                var files = Directory.EnumerateFiles(Path.Combine(root, definitionId), $"{EvidencePrefix}*.json", options)
                    .Select(path => Path.GetFileName(path))
                    .Where(name => after?.Definition != definitionId || string.CompareOrdinal(name, after.LastFile) > 0)
                    .Order(StringComparer.Ordinal).Take(remaining + 1).ToArray();
                foreach (var file in files.Take(remaining))
                {
                    ct.ThrowIfCancellationRequested();
                    scanned++;
                    var record = await ReadFileAsync(Path.Combine(root, definitionId, file),
                        StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord, ct).ConfigureAwait(false);
                    if (record is null || !IsIntact(record, definitionId)
                        || !string.Equals(file, $"{EvidencePrefix}{record.EvidenceId}.json", StringComparison.Ordinal)
                        || record.Kind != StrategyBuilderEvidenceKind.Backtest || record.Backtest?.SecurityTermInputs is not { } inputs)
                    {
                        unknown++;
                        continue;
                    }

                    var matched = inputs.Where(input => input is not null && input.SecurityId == receipt.SecurityId
                        && input.StreamVersion == receipt.CanonicalVersion && changes.Any(change => Matches(input, change))).ToArray();
                    if (matched.Length > 0)
                        matches.Add(new(definitionId, record.DefinitionRevision, record.EvidenceId, record.RecordedAt, matched));
                }
                if (files.Length > remaining)
                {
                    // Stop at the last inspected file. The previous folder consumed the page exactly
                    // when remaining is zero, so resume at the start of this folder.
                    next = EncodeCursor(new(receipt.ContentSha256, definitionId, remaining == 0 ? "" : files[remaining - 1]));
                    break;
                }
            }
            if (next is null && definitions.Length > MaxLineageDefinitions)
                next = EncodeCursor(new(receipt.ContentSha256, definitions[MaxLineageDefinitions - 1], null));
        }

        return new(receipt.ContentSha256, receipt.SecurityId, receipt.CanonicalVersion,
            changes.Select(c => c.Change).ToArray(), scanned, unknown, next is not null, matches, next);
    }

    private static bool Matches(StrategyBuilderSecurityTermInput input, ChangedInput change) =>
        input.TermPath == change.Change.TermPath && input.ReferenceField == change.Change.ReferenceField
        && decimal.TryParse(input.SourceValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && value == change.Previous && input.EngineValue == (double)change.Previous;

    private static string EncodeCursor(Cursor cursor) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(cursor));

    private static Cursor DecodeCursor(string token, string receipt)
    {
        if (token.Length is > 0 and <= 2048)
        {
            try
            {
                var value = JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(token));
                if (value is not null && value.Receipt == receipt && StrategyDefinitionStore.IsValidId(value.Definition)
                    && (value.LastFile is null or "" || (value.LastFile.Length <= 255
                        && Path.GetFileName(value.LastFile) == value.LastFile
                        && value.LastFile.StartsWith(EvidencePrefix, StringComparison.Ordinal)
                        && value.LastFile.EndsWith(".json", StringComparison.Ordinal))))
                    return value;
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        throw new ArgumentException("The research continuation is invalid for this impact receipt.", nameof(token));
    }

    private static IReadOnlyList<ChangedInput> ChangedInputs(SecurityMasterImpactPreviewReceipt receipt)
    {
        var previous = receipt.PreviousTerms;
        var proposed = receipt.ProposedTerms;
        if (previous.SecurityId != receipt.SecurityId || proposed.SecurityId != receipt.SecurityId
            || previous.Version != receipt.CanonicalVersion || receipt.CanonicalVersion <= 0)
            return [];
        var changes = new List<ChangedInput>();
        foreach (var field in StrategyBuilderSecurityTermField.Supported)
        {
            var path = field.TermPath.Split('.');
            if (!TryValue(previous.AssetSpecificTerms, path, out var before) || before is null
                || !TryValue(proposed.AssetSpecificTerms, path, out var after) || before == after)
                continue;
            changes.Add(new(new(field.TermPath, field.ReferenceField, before.Value.ToString("G29", CultureInfo.InvariantCulture),
                after?.ToString("G29", CultureInfo.InvariantCulture)), before.Value));
        }
        return changes;
    }

    // Mirrors the number-only versioned projections. Missing or cleared is distinct from malformed.
    private static bool TryValue(JsonElement terms, string[] path, out decimal? value)
    {
        value = null;
        foreach (var key in path)
        {
            if (terms.ValueKind != JsonValueKind.Object)
                return false;
            if (!terms.TryGetProperty(key, out terms) || terms.ValueKind == JsonValueKind.Null)
                return true;
        }
        if (terms.ValueKind != JsonValueKind.Number || !terms.TryGetDecimal(out var numeric))
            return false;
        value = numeric;
        return true;
    }
}
