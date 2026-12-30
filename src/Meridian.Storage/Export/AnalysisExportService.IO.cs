using System.Text;
using System.Text.Json;
using Meridian.Storage.Archival;
using Meridian.Storage.Replay;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.Export;

/// <summary>
/// Documentation generation, loader scripts, and I/O utility methods.
/// </summary>
public sealed partial class AnalysisExportService
{
    private async Task<string> GenerateDataDictionaryAsync(
        string outputDir,
        string[] eventTypes,
        ExportProfile profile,
        CancellationToken ct)
    {
        var dictPath = Path.Combine(outputDir, "data_dictionary.md");

        var sb = new StringBuilder();
        sb.AppendLine("# Data Dictionary");
        sb.AppendLine();
        sb.AppendLine($"Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"Export Profile: {profile.Name}");
        sb.AppendLine($"Format: {profile.Format}");
        sb.AppendLine();

        if (string.Equals(profile.TargetTool, "PostgreSQL", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("meridian_observation_v2 retains each distinct JSON line with its SHA-256 digest. Reruns are idempotent.");
            sb.AppendLine("meridian_observation_measurements_v2 exposes numeric quantity, optional exact_quantity and legacy_quantity.");
            sb.AppendLine("These rows are raw publications. Resolve amendments and revisions before calculating financial totals.");
            sb.AppendLine();
        }

        if (profile.Format == ExportFormat.Parquet)
        {
            sb.AppendLine("Each artifact holds one event type. Use load_data.py with lineage_manifest.json and pandas with PyArrow.");
            sb.AppendLine("All JSON numbers use DECIMAL(38, scale) based on the entire column. Types below are illustrative. Strings remain text.");
            sb.AppendLine();
        }

        if (profile.Format == ExportFormat.Arrow)
        {
            sb.AppendLine("Arrow numeric columns retain exact values: Int64 for integers within the Int64 range; Decimal128/Decimal256 for other exactly representable values.");
            sb.AppendLine("Precision and scale come from the complete column and are recorded in the IPC schema; illustrative types below are not fixed scales.");
            sb.AppendLine("Numbers outside exact CLR decimal capacity fail the export. Nulls remain missing; amounts in different currencies are not aggregated.");
            sb.AppendLine("Use the supplied loader to retain decimal and nullable integer types in pandas. Legacy double exports cannot recover lost digits.");
            sb.AppendLine("Validated optional consumer: pyarrow==23.0.0 and pandas==2.2.3. Install with: python -m pip install pyarrow==23.0.0 pandas==2.2.3");
            sb.AppendLine();
        }

        foreach (var eventType in eventTypes)
        {
            sb.AppendLine($"## {eventType} Event");
            sb.AppendLine();
            sb.AppendLine("| Field | Type | Description | Example |");
            sb.AppendLine("|-------|------|-------------|---------|");

            switch (eventType.ToLowerInvariant())
            {
                case "trade":
                    sb.AppendLine("| Timestamp | datetime64[ns] | Event timestamp in UTC | 2026-01-03T14:30:00.123456789Z |");
                    sb.AppendLine("| Symbol | string | Ticker symbol | AAPL |");
                    sb.AppendLine("| Price | decimal(18,8) | Trade price | 185.2500 |");
                    sb.AppendLine("| Size | int64 | Legacy reported share count | 100 |");
                    sb.AppendLine("| ExactSize | decimal | Exact shares if reported | 100.125 |");
                    sb.AppendLine("| Side | enum | Aggressor side (Buy/Sell/Unknown) | Buy |");
                    sb.AppendLine("| Exchange | string | Exchange code | XNAS |");
                    sb.AppendLine("| TradeId | string | Unique trade identifier | T123456789 |");
                    sb.AppendLine("| Conditions | string[] | Trade condition codes | [\"@\", \"F\"] |");
                    break;

                case "bboquote":
                case "quote":
                    sb.AppendLine("| Timestamp | datetime64[ns] | Event timestamp in UTC | 2026-01-03T14:30:00.123456789Z |");
                    sb.AppendLine("| Symbol | string | Ticker symbol | AAPL |");
                    sb.AppendLine("| BidPrice | decimal(18,8) | Best bid price | 185.2400 |");
                    sb.AppendLine("| BidSize | int64 | Bid size in the recorded unit | 500 |");
                    sb.AppendLine("| AskPrice | decimal(18,8) | Best ask price | 185.2600 |");
                    sb.AppendLine("| AskSize | int64 | Ask size in the recorded unit | 300 |");
                    sb.AppendLine("| Exchange | string | Exchange code | XNAS |");
                    break;
            }

            sb.AppendLine();
        }

        await AtomicFileWriter.WriteAsync(dictPath, sb.ToString(), ct);
        return dictPath;
    }

    private async Task<string> GenerateLoaderScriptAsync(
        string outputDir,
        ExportProfile profile,
        List<ExportedFile> files,
        CancellationToken ct)
    {
        string scriptPath;
        string script;

        switch (profile.TargetTool.ToLowerInvariant())
        {
            case "python" or "pyarrow" when profile.Format == ExportFormat.Parquet:
                scriptPath = Path.Combine(outputDir, "load_data.py");
                script = ParquetLoader.Replace("__EVENT_TYPES__", JsonSerializer.Serialize(
                    Enum.GetNames<Meridian.Contracts.Domain.Enums.MarketEventType>().Except(["Unknown"])));
                break;
            case "python":
                scriptPath = Path.Combine(outputDir, "load_data.py");
                script = GeneratePythonLoader(files, profile);
                break;
            case "pyarrow":
                scriptPath = Path.Combine(outputDir, "load_data.py");
                script = GeneratePyArrowLoader(files, profile);
                break;
            case "r":
                scriptPath = Path.Combine(outputDir, "load_data.R");
                script = GenerateRLoader(files, profile);
                break;
            case "postgresql":
                scriptPath = Path.Combine(outputDir, "load_data.sh");
                script = GeneratePostgresLoader(files, profile);
                break;
            case "runmat":
                scriptPath = Path.Combine(outputDir, "load_data.m");
                script = GenerateRunMatLoader(files, profile);
                break;
            default:
                return string.Empty;
        }

        await AtomicFileWriter.WriteAsync(scriptPath, script, ct);
        return scriptPath;
    }

    private string GeneratePythonLoader(List<ExportedFile> files, ExportProfile profile)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#!/usr/bin/env python3");
        sb.AppendLine("\"\"\"");
        sb.AppendLine("Market Data Loader");
        sb.AppendLine($"Generated by Meridian - {profile.Name}");
        sb.AppendLine("\"\"\"");
        sb.AppendLine();
        sb.AppendLine("import pandas as pd");
        sb.AppendLine("from pathlib import Path");
        sb.AppendLine();
        sb.AppendLine("DATA_DIR = Path(__file__).parent");
        sb.AppendLine();

        if (profile.Format == ExportFormat.Csv)
        {
            sb.AppendLine("""
def load_trades(symbol: str = None) -> pd.DataFrame:
    \"\"\"Load trade data into a pandas DataFrame.\"\"\"
    pattern = f"{symbol}_*.csv" if symbol else "*.csv"
    files = list(DATA_DIR.glob(pattern))
    if not files:
        raise FileNotFoundError(f"No CSV files found matching {pattern}")
    return pd.concat([pd.read_csv(f, parse_dates=['Timestamp']) for f in files], ignore_index=True)

""");
        }

        sb.AppendLine("""
if __name__ == "__main__":
    # Example usage
    df = load_trades()
    print(f"Loaded {len(df):,} records")
    print(df.head())
""");

        return sb.ToString();
    }

    private string GenerateRLoader(List<ExportedFile> files, ExportProfile profile)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Market Data Loader");
        sb.AppendLine($"# Generated by Meridian - {profile.Name}");
        sb.AppendLine();
        sb.AppendLine("library(tidyverse)");
        sb.AppendLine("library(lubridate)");
        sb.AppendLine();
        sb.AppendLine("data_dir <- dirname(rstudioapi::getActiveDocumentContext()$path)");
        sb.AppendLine();
        sb.AppendLine("""
load_trades <- function(symbol = NULL) {
  pattern <- if (!is.null(symbol)) paste0(symbol, "_.*\\.csv$") else ".*\\.csv$"
  files <- list.files(data_dir, pattern = pattern, full.names = TRUE)

  if (length(files) == 0) {
    stop("No CSV files found")
  }

  df <- files %>%
    map_dfr(read_csv) %>%
    mutate(Timestamp = ymd_hms(Timestamp))

  return(df)
}

# Example usage
# trades <- load_trades("AAPL")
# head(trades)
""");

        return sb.ToString();
    }

    private string GenerateRunMatLoader(List<ExportedFile> files, ExportProfile profile)
    {
        var exampleSymbol = files.Select(f => f.Symbol)
            .FirstOrDefault(symbol => !string.IsNullOrWhiteSpace(symbol)) ?? "SPY";

        var sb = new StringBuilder();
        sb.AppendLine("% Market Data Loader for RunMat");
        sb.AppendLine($"% Generated by Meridian - {profile.Name}");
        sb.AppendLine("% Numeric CSV layout:");
        sb.AppendLine("%   1 Timestamp (Unix ms)");
        sb.AppendLine("%   2 Price");
        sb.AppendLine("%   3 Size");
        sb.AppendLine("%   4 BidPrice");
        sb.AppendLine("%   5 BidSize");
        sb.AppendLine("%   6 AskPrice");
        sb.AppendLine("%   7 AskSize");
        sb.AppendLine("%   8 Open");
        sb.AppendLine("%   9 High");
        sb.AppendLine("%  10 Low");
        sb.AppendLine("%  11 Close");
        sb.AppendLine("%  12 Volume");
        sb.AppendLine();
        sb.AppendLine("data = load_data();");
        sb.AppendLine("price_series = pick_price_series(data);");
        sb.AppendLine("timestamp_ms = data(:, 1);");
        sb.AppendLine("plot(timestamp_ms, price_series);");
        sb.AppendLine("xlabel('Timestamp (Unix ms)');");
        sb.AppendLine("ylabel('Price');");
        sb.AppendLine("title('Meridian Export Loaded In RunMat');");
        sb.AppendLine();
        sb.AppendLine("% Example:");
        sb.AppendLine($"% symbol_data = load_data('{exampleSymbol}');");
        sb.AppendLine();
        sb.AppendLine("function data = load_data(symbol)");
        sb.AppendLine("  if nargin < 1");
        sb.AppendLine("    symbol = '';");
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  base_dir = fileparts(mfilename('fullpath'));");
        sb.AppendLine("  pattern = '*.csv';");
        sb.AppendLine("  if ~isempty(symbol)");
        sb.AppendLine("    pattern = strcat(symbol, '_*.csv');");
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  files = dir(fullfile(base_dir, pattern));");
        sb.AppendLine("  if isempty(files)");
        sb.AppendLine("    error('No CSV files found for pattern %s', pattern);");
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  data = [];");
        sb.AppendLine("  for i = 1:numel(files)");
        sb.AppendLine("    file_path = fullfile(base_dir, files(i).name);");
        sb.AppendLine("    matrix = readmatrix(file_path);");
        sb.AppendLine("    if ~isempty(matrix)");
        sb.AppendLine("      data = [data; matrix];");
        sb.AppendLine("    end");
        sb.AppendLine("  end");
        sb.AppendLine("end");
        sb.AppendLine();
        sb.AppendLine("function series = pick_price_series(data)");
        sb.AppendLine("  if size(data, 2) >= 11 && any(~isnan(data(:, 11)))");
        sb.AppendLine("    series = data(:, 11);");
        sb.AppendLine("  elseif size(data, 2) >= 2 && any(~isnan(data(:, 2)))");
        sb.AppendLine("    series = data(:, 2);");
        sb.AppendLine("  else");
        sb.AppendLine("    error('No price-compatible columns were found in the export.');");
        sb.AppendLine("  end");
        sb.AppendLine("end");

        return sb.ToString();
    }

    private async Task<string> GenerateLineageManifestAsync(
        string outputDir,
        ExportRequest request,
        ExportProfile profile,
        List<SourceFile> sourceFiles,
        List<ExportedFile> exportedFiles,
        Meridian.Contracts.Export.ExportUsageRightsAssessment? usageRights,
        CancellationToken ct)
    {
        var manifestPath = Path.Combine(outputDir, "lineage_manifest.json");

        var manifest = new
        {
            version = "1.0.0",
            parquetProfile = profile.Format == ExportFormat.Parquet ? "exact-v1" : null,
            splitBySymbol = profile.SplitBySymbol,
            generatedAtUtc = DateTime.UtcNow.ToString("o"),
            generator = "Meridian",
            exportProfile = new
            {
                id = profile.Id,
                name = profile.Name,
                format = profile.Format.ToString().ToLowerInvariant(),
                targetTool = profile.TargetTool
            },
            request = new
            {
                symbols = request.Symbols,
                eventTypes = request.EventTypes,
                startDate = request.StartDate.ToString("o"),
                endDate = request.EndDate.ToString("o"),
                sessionFilter = request.SessionFilter.ToString(),
                minQualityScore = request.MinQualityScore,
                intendedUse = request.IntendedUse
            },
            // Travels with the artifact so a later reader sees which provider rights it was exported under.
            usageRights = usageRights is null
                ? (object)new { status = "not-evaluated", basis = "No intended use was requested; provider usage rights were not checked." }
                : usageRights,
            sources = sourceFiles.Select(f =>
            {
                var fi = new FileInfo(f.ReadPath);
                return new
                {
                    path = Path.GetRelativePath(_dataRoot, f.Path),
                    symbol = f.Symbol,
                    eventType = f.EventType,
                    date = f.Date?.ToString("yyyy-MM-dd"),
                    isCompressed = f.IsCompressed,
                    sizeBytes = fi.Exists ? fi.Length : 0L
                };
            }).ToArray(),
            outputs = exportedFiles.Select(f => new
            {
                relativePath = f.RelativePath,
                symbols = f.MemberSymbols,
                symbol = f.Symbol,
                eventType = f.EventType,
                format = f.Format,
                sizeBytes = f.SizeBytes,
                recordCount = f.RecordCount,
                checksumSha256 = f.ChecksumSha256,
                firstTimestamp = f.FirstTimestamp?.ToString("o"),
                lastTimestamp = f.LastTimestamp?.ToString("o")
            }).ToArray(),
            summary = new
            {
                sourceFileCount = sourceFiles.Count,
                outputFileCount = exportedFiles.Count,
                totalRecords = exportedFiles.Sum(f => f.RecordCount),
                totalSourceBytes = sourceFiles.Sum(f =>
                {
                    var fi = new FileInfo(f.ReadPath);
                    return fi.Exists ? fi.Length : 0L;
                }),
                totalOutputBytes = exportedFiles.Sum(f => f.SizeBytes),
                distinctSymbols = exportedFiles.SelectMany(f => f.GetSymbols()).Distinct().Count()
            }
        };

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        // AtomicFileWriter (write-to-temp-then-rename) prevents partial manifest files on crash [S1]
        await AtomicFileWriter.WriteAsync(manifestPath, json, ct);

        return manifestPath;
    }

    private async IAsyncEnumerable<Dictionary<string, object?>> ReadJsonlRecordsAsync(
        string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        ExportFormat? numericFormat = null,
        Func<JsonElement, bool>? include = null)
    {
        await using var source = File.OpenRead(path);
        using var reader = new StreamReader(CompressedJsonlStream.Decompress(source, path));
        while (!reader.EndOfStream)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line))
                continue;

            using var doc = JsonDocument.Parse(line);
            if (include is not null && !include(doc.RootElement))
                continue;
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (numericFormat is ExportFormat.Arrow or ExportFormat.Parquet && dict.ContainsKey(prop.Name))
                    throw new InvalidDataException($"{numericFormat} export contains duplicate column '{prop.Name}'.");
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number when numericFormat is ExportFormat.Parquet or ExportFormat.Arrow =>
                        ReadExactNumber(prop.Value, prop.Name, numericFormat.Value),
                    JsonValueKind.Object or JsonValueKind.Array when numericFormat == ExportFormat.Parquet &&
                        prop.Name.Equals("Payload", StringComparison.OrdinalIgnoreCase) => prop.Value.Clone(),
                    JsonValueKind.Number => prop.Value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => prop.Value.GetRawText()
                };
            }

            AddHistoricalPriceBasisMetadata(doc.RootElement, dict);
            yield return dict;
        }
    }

    private static object ReadExactNumber(JsonElement value, string column, ExportFormat format)
    {
        if (value.TryGetInt64(out var integer))
            return format == ExportFormat.Parquet ? new ExactNumber(integer, 0) : integer;
        if (format == ExportFormat.Parquet)
            return ExactNumber.Parse(value.GetRawText(), column);
        // Reuse Meridian's established no-rounding admission, including scientific notation and
        // underflow checks. TryGetDecimal alone may silently round or turn a tiny amount into zero.
        if (SecurityScheduleDecimal.TryRead(value, out var amount))
            return amount;
        throw new InvalidDataException(
            $"Arrow column '{column}' contains a number that cannot be represented exactly as a CLR decimal. Export the original JSONL to preserve unsupported numeric ranges.");
    }

    private async Task<long> CountRecordsAsync(string path, CancellationToken ct)
    {
        long count = 0;
        await foreach (var _ in ReadJsonlRecordsAsync(path, ct))
        {
            count++;
        }
        return count;
    }

    private async Task<string> ComputeChecksumAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await Sha256Digest.ComputeBytesAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string EscapeCsvValue(string value)
        => SpreadsheetFormulaGuard.EscapeCsvCell(value);

    private static string GeneratePostgresLoader(List<ExportedFile> files, ExportProfile profile)
    {
        const string preamble = """
            #!/usr/bin/env bash
            set -euo pipefail
            cd -- "$(dirname -- "$0")"
            psql -X -v ON_ERROR_STOP=1 -1 -U "${2:-postgres}" -d "${1:-marketdata}" -f create_tables.sql \
            """;
        if (profile.Format == ExportFormat.Sql && files.Single().RelativePath == "observations.sql")
            return preamble + "\n    -f observations.sql\n";
        if (profile.Format != ExportFormat.Csv || files.Single().RelativePath != "observations.csv")
            throw new InvalidOperationException("The PostgreSQL loader requires the matching observation export.");
        return preamble + "\n" + """
                -c 'CREATE TEMP TABLE staged_observations (line_sha256 text, event_json text) ON COMMIT DROP' \
                -c '\copy staged_observations FROM observations.csv WITH CSV HEADER' \
                -c 'INSERT INTO meridian_observation_v2 SELECT * FROM staged_observations ON CONFLICT DO NOTHING'
            """ + "\n";
    }
}
