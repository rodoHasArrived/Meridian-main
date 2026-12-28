using System.Diagnostics;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;

namespace Meridian.Backtesting;

/// <summary>
/// Default implementation of the backtest trust gate.
/// </summary>
public sealed class BacktestPreflightService : IBacktestPreflightService
{
    private static readonly string[] KnownReplayDataTypes = ["bars", "quotes", "book", "trades"];
    private static readonly Dictionary<string, string> ReplayDataTypeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bars"] = "bars",
        ["historicalbar"] = "bars",
        ["quotes"] = "quotes",
        ["bboquote"] = "quotes",
        ["book"] = "book",
        ["l2snapshot"] = "book",
        ["trades"] = "trades",
        ["trade"] = "trades"
    };

    private readonly ISecurityValidationGateService? _securityValidationGate;
    private readonly BacktestInstrumentSupportService? _instrumentSupport;

    public BacktestPreflightService(
        ISecurityValidationGateService? securityValidationGate = null,
        BacktestInstrumentSupportService? instrumentSupport = null)
    {
        _securityValidationGate = securityValidationGate;
        _instrumentSupport = instrumentSupport;
    }

    public Task<BacktestPreflightReportV2Dto> RunAsync(BacktestPreflightRequestDto request, CancellationToken ct = default)
        => RunStudyAsync(request, null, ct);

    internal static Task<BacktestPreflightReportV2Dto> RunHostedAsync(
        IBacktestPreflightService service, BacktestRequest request, StudyReplayInputs? inputs, CancellationToken ct)
    {
        var preflight = new BacktestPreflightRequestDto(request.From, request.To, request.DataRoot,
            request.Symbols, request.DefaultExecutionModel.ToString())
        {
            RequireTermsRecordedByEnd = request.RequireTermsRecordedByEnd
        };
        return service is BacktestPreflightService hosted && inputs is not null && request.ResearchWorkingSetId is null
            ? hosted.RunStudyAsync(preflight, inputs, ct)
            : service.RunAsync(preflight, ct);
    }

    internal async Task<BacktestPreflightReportV2Dto> RunStudyAsync(
        BacktestPreflightRequestDto request, StudyReplayInputs? inputs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        var checks = new List<BacktestPreflightCheckResultDto>
        {
            ValidateDateRange(request.From, request.To),
            ValidateDataRoot(request.DataRoot),
            ValidateSymbols(request.Symbols),
        };

        var normalizedSymbols = (request.Symbols ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (Directory.Exists(request.DataRoot) && normalizedSymbols.Length > 0)
        {
            Dictionary<(string Symbol, DateOnly Month), HashSet<string>> Discover() =>
                IndexReplayData(request.DataRoot, normalizedSymbols, request.From, request.To, ct);
            // Order-book coverage is a blocking check on live L2 files, which a daily study does not hold.
            var requireLiveBook = string.Equals(request.RequiredExecutionModel, "OrderBook", StringComparison.OrdinalIgnoreCase);
            var index = inputs is null || requireLiveBook ? Discover() : await inputs.CoverageAsync(
                Path.GetFullPath(request.DataRoot), request.From, request.To, normalizedSymbols, Discover, ct).ConfigureAwait(false);
            checks.AddRange(ValidateReplayCoverage(request, normalizedSymbols, index));
        }

        if (_instrumentSupport is { IsSecurityMasterAvailable: true } && NormalizeSymbols(request.Symbols) is { Length: > 0 } symbols)
        {
            checks.Add(await ValidateInstrumentSupportAsync(_instrumentSupport, symbols, request, ct).ConfigureAwait(false));
        }

        if (_securityValidationGate is not null)
        {
            checks.Add(await ValidateSecurityMasterAsync(request, ct).ConfigureAwait(false));
        }

        sw.Stop();

        var hasFailures = checks.Any(c => c.Status == BacktestPreflightCheckStatusDto.Failed);
        var hasWarnings = checks.Any(c => c.Status == BacktestPreflightCheckStatusDto.Warning);
        var summary = hasFailures
            ? "Backtest preflight failed"
            : hasWarnings
                ? "Backtest preflight passed with warnings"
                : "Backtest preflight passed";

        return new BacktestPreflightReportV2Dto(
            IsReadyToRun: !hasFailures,
            HasWarnings: hasWarnings,
            Checks: checks,
            TotalDurationMs: sw.ElapsedMilliseconds,
            CheckedAt: DateTimeOffset.UtcNow,
            SummaryMessage: summary);
    }

    /// <summary>
    /// Refuses, before any data is read, every requested symbol the engine cannot price. The engine
    /// refuses the same instruments itself, but only one at a time and after the universe is loaded.
    /// </summary>
    private static async Task<BacktestPreflightCheckResultDto> ValidateInstrumentSupportAsync(
        BacktestInstrumentSupportService support, string[] symbols, BacktestPreflightRequestDto request, CancellationToken ct)
    {
        const string name = "Instrument Support";
        // The same instant the engine resolves a run's securities at.
        var asOf = AppliedOn.StartOf(request.To).Instant;
        var window = request.From > request.To
            ? null // the date-range check already fails this run
            : new ReplaySupportWindow(AppliedOn.StartOf(request.From).Instant,
                new DateTimeOffset(request.To, TimeOnly.MaxValue, TimeSpan.Zero), request.RequireTermsRecordedByEnd);
        var assessed = await support.AssessAsync(symbols, asOf, ct, window).ConfigureAwait(false);
        var details = new Dictionary<string, string>();
        void Detail(string key, IEnumerable<BacktestSymbolSupportDto> rows)
        {
            if (string.Join(",", rows.Select(static row => row.Symbol)) is { Length: > 0 } joined)
                details[key] = joined;
        }

        var refused = assessed
            .Where(static row => row.Paths.For(BacktestPaths.NativeReplay).State == BacktestSupportState.Unsupported)
            .ToArray();
        var unread = assessed.Where(static row => row.Resolution == BacktestSymbolResolution.Unavailable).ToArray();
        Detail("unsupportedSymbols", refused);
        Detail("uncheckedSymbols", unread);
        Detail("termsRecordedLaterSymbols", assessed.Where(static row => row.TermsRecordedLater is not null));
        Detail("assumedShareSymbols", assessed.Where(static row => row.Resolution == BacktestSymbolResolution.NotFound));

        if (refused.Length > 0)
        {
            return new BacktestPreflightCheckResultDto(
                name,
                BacktestPreflightCheckStatusDto.Failed,
                "The backtest engine cannot price " + string.Join(" ", refused.Select(static row =>
                    $"'{row.Symbol}'{(row.AssetClass is { } assetClass ? $" ({assetClass})" : "")}: {row.Paths.For(BacktestPaths.NativeReplay).Reason}")),
                "Remove these symbols from the run, or correct their asset class, dates and terms in the Security Master if they are recorded wrongly.",
                details);
        }

        if (unread.Length > 0)
        {
            return new BacktestPreflightCheckResultDto(
                name,
                BacktestPreflightCheckStatusDto.Warning,
                $"The Security Master could not be read for {unread.Length} symbol(s), so whether the engine can price them was not checked.",
                "Check the Security Master, then run again.",
                details);
        }

        return new BacktestPreflightCheckResultDto(
            name,
            BacktestPreflightCheckStatusDto.Passed,
            "The engine can price every requested symbol."
                + (details.ContainsKey("assumedShareSymbols") ? " Symbols without a known security for the period are replayed as plain shares." : "")
                + (details.ContainsKey("termsRecordedLaterSymbols")
                    ? " Some terms were recorded after the period; the run uses those that applied then as known now, or else the earliest recorded." : ""),
            Details: details.Count == 0 ? null : details);
    }

    private async Task<BacktestPreflightCheckResultDto> ValidateSecurityMasterAsync(
        BacktestPreflightRequestDto request,
        CancellationToken ct)
    {
        var normalizedSymbols = NormalizeSymbols(request.Symbols);
        if (normalizedSymbols.Length == 0)
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Security Master Validation",
                Status: BacktestPreflightCheckStatusDto.Warning,
                Message: "Security Master validation was skipped because no symbols were specified.",
                Remediation: "Specify symbols so StrategyRun preflight can validate canonical instrument identity.");
        }

        var results = new List<SecurityValidationGateResultDto>(normalizedSymbols.Length);
        foreach (var symbol in normalizedSymbols)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await _securityValidationGate!
                .ValidateSymbolAsync(
                    symbol,
                    SecurityValidationWorkflowDto.StrategyRunPreflight,
                    workflowReference: $"{request.From:yyyy-MM-dd}:{request.To:yyyy-MM-dd}",
                    actor: "strategy-run-preflight",
                    persistSnapshot: false,
                    ct)
                .ConfigureAwait(false));
        }

        var blocked = results
            .Where(static result => result.IsBlocked)
            .Select(static result => result.Symbol ?? result.SecurityId?.ToString() ?? "unknown")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static symbol => symbol, StringComparer.Ordinal)
            .ToArray();
        var warnings = results
            .Where(static result => !result.IsBlocked && result.Report.Issues.Count > 0)
            .Select(static result => result.Symbol ?? result.SecurityId?.ToString() ?? "unknown")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static symbol => symbol, StringComparer.Ordinal)
            .ToArray();
        var issueCodes = results
            .SelectMany(static result => result.Report.Issues.Select(static issue => issue.Code))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static code => code, StringComparer.Ordinal)
            .ToArray();

        if (blocked.Length > 0)
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Security Master Validation",
                Status: BacktestPreflightCheckStatusDto.Failed,
                Message: $"Security Master validation blocked {blocked.Length} strategy input symbol(s).",
                Remediation: "Resolve blocking Security Master validation issues before replaying the StrategyRun.",
                Details: new Dictionary<string, string>
                {
                    ["blockedSymbols"] = string.Join(",", blocked),
                    ["issueCodes"] = string.Join(",", issueCodes)
                });
        }

        if (warnings.Length > 0)
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Security Master Validation",
                Status: BacktestPreflightCheckStatusDto.Warning,
                Message: $"Security Master validation found warning issues for {warnings.Length} strategy input symbol(s).",
                Remediation: "Review Security Master warnings before relying on governed replay outputs.",
                Details: new Dictionary<string, string>
                {
                    ["warningSymbols"] = string.Join(",", warnings),
                    ["issueCodes"] = string.Join(",", issueCodes)
                });
        }

        return new BacktestPreflightCheckResultDto(
            Name: "Security Master Validation",
            Status: BacktestPreflightCheckStatusDto.Passed,
            Message: "Requested strategy input symbols passed Security Master validation.");
    }

    private static IEnumerable<BacktestPreflightCheckResultDto> ValidateReplayCoverage(
        BacktestPreflightRequestDto request, string[] normalizedSymbols,
        Dictionary<(string Symbol, DateOnly Month), HashSet<string>> bySymbolMonth)
    {
        var requiredTypes = ResolveRequiredTypes(request.RequiredReplayDataTypes, request.RequiredExecutionModel);
        var gaps = new List<string>();
        var orderBookMissing = new List<string>();
        foreach (var symbol in normalizedSymbols)
        {
            foreach (var month in EnumerateMonths(request.From, request.To))
            {
                var key = (symbol, month);
                bySymbolMonth.TryGetValue(key, out var typesPresent);
                typesPresent ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var requiredType in requiredTypes)
                {
                    if (typesPresent.Contains(requiredType))
                        continue;

                    gaps.Add($"{symbol}:{month:yyyy-MM}:{requiredType}");
                    if (requiredType.Equals("book", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(request.RequiredExecutionModel, "OrderBook", StringComparison.OrdinalIgnoreCase))
                    {
                        orderBookMissing.Add($"{symbol}:{month:yyyy-MM}");
                    }
                }
            }
        }

        if (orderBookMissing.Count > 0)
        {
            yield return new BacktestPreflightCheckResultDto(
                Name: "Execution Model Compatibility",
                Status: BacktestPreflightCheckStatusDto.Failed,
                Message: "OrderBook execution was requested but Level 2 replay data is missing.",
                Remediation: "Provide order-book replay files for all requested symbol/month buckets or switch execution model.",
                Details: new Dictionary<string, string>
                {
                    ["executionModel"] = request.RequiredExecutionModel ?? "",
                    ["missingL2Buckets"] = string.Join(",", orderBookMissing.OrderBy(x => x, StringComparer.Ordinal))
                });
        }
        else if (!string.IsNullOrWhiteSpace(request.RequiredExecutionModel))
        {
            yield return new BacktestPreflightCheckResultDto(
                Name: "Execution Model Compatibility",
                Status: BacktestPreflightCheckStatusDto.Passed,
                Message: $"Execution model '{request.RequiredExecutionModel}' is compatible with replay data coverage.");
        }

        if (gaps.Count > 0)
        {
            yield return new BacktestPreflightCheckResultDto(
                Name: "Replay Coverage",
                Status: BacktestPreflightCheckStatusDto.Warning,
                Message: "Replay coverage has gaps by symbol/month for requested data types.",
                Remediation: "Backfill missing data types for each symbol/month before running high-trust simulations.",
                Details: new Dictionary<string, string>
                {
                    ["requiredTypes"] = string.Join(",", requiredTypes),
                    ["missingBuckets"] = string.Join(",", gaps.OrderBy(x => x, StringComparer.Ordinal))
                });
        }
        else
        {
            yield return new BacktestPreflightCheckResultDto(
                Name: "Replay Coverage",
                Status: BacktestPreflightCheckStatusDto.Passed,
                Message: "Replay data coverage includes requested symbol/month buckets and data types.");
        }
    }

    private static Dictionary<(string Symbol, DateOnly Month), HashSet<string>> IndexReplayData(string dataRoot, IReadOnlyList<string> symbols, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var symbolSet = new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase);
        var dict = new Dictionary<(string Symbol, DateOnly Month), HashSet<string>>();

        foreach (var file in Directory.EnumerateFiles(dataRoot, "*.jsonl*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (!TryParseReplayFile(file, dataRoot, symbolSet, out var symbol, out var type, out var date))
                continue;

            if (date < from || date > to)
                continue;

            var month = new DateOnly(date.Year, date.Month, 1);
            var key = (symbol, month);
            if (!dict.TryGetValue(key, out var types))
            {
                types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                dict[key] = types;
            }

            types.Add(type);
        }

        return dict;
    }

    private static bool TryParseReplayFile(string file, string dataRoot, HashSet<string> symbolSet, out string symbol, out string type, out DateOnly date)
    {
        symbol = string.Empty;
        type = string.Empty;
        date = default;

        var relativePath = Path.GetRelativePath(dataRoot, file);
        var pathTokens = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (pathTokens.Length >= 3)
        {
            var bySymbolCandidate = pathTokens[0].Trim().ToUpperInvariant();
            var bySymbolTypeToken = pathTokens[1].Trim();
            var bySymbolDateToken = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(pathTokens[^1]));
            if (symbolSet.Contains(bySymbolCandidate) &&
                TryNormalizeReplayType(bySymbolTypeToken, out var bySymbolType) &&
                DateOnly.TryParse(bySymbolDateToken, out var bySymbolDate))
            {
                symbol = bySymbolCandidate;
                type = bySymbolType;
                date = bySymbolDate;
                return true;
            }
        }

        var name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file));
        var tokens = name.Split(['_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3)
            return false;

        var flatSymbol = tokens[0].Trim().ToUpperInvariant();
        if (!symbolSet.Contains(flatSymbol))
            return false;

        if (!TryNormalizeReplayType(tokens[1], out var flatType))
            return false;

        if (!DateOnly.TryParse(tokens[2], out var flatDate))
            return false;

        symbol = flatSymbol;
        type = flatType;
        date = flatDate;
        return true;
    }

    private static bool TryNormalizeReplayType(string rawType, out string normalizedType)
    {
        normalizedType = string.Empty;
        if (string.IsNullOrWhiteSpace(rawType))
            return false;

        var compactType = rawType.Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (!ReplayDataTypeAliases.TryGetValue(compactType, out var resolvedType))
            return false;

        normalizedType = resolvedType;
        return true;
    }

    private static string[] ResolveRequiredTypes(IReadOnlyList<string>? requestedTypes, string? executionModel)
    {
        var resolved = (requestedTypes ?? ["bars", "quotes", "trades"])
            .Where(static x => !string.IsNullOrWhiteSpace(x))
            .Select(static x => x.Trim().ToLowerInvariant())
            .Where(static x => KnownReplayDataTypes.Contains(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (resolved.Count == 0)
            resolved.AddRange(["bars", "quotes", "trades"]);

        if (string.Equals(executionModel, "OrderBook", StringComparison.OrdinalIgnoreCase) &&
            !resolved.Contains("book", StringComparer.OrdinalIgnoreCase))
        {
            resolved.Add("book");
        }

        return resolved.ToArray();
    }

    private static string[] NormalizeSymbols(IReadOnlyList<string>? symbols)
        => (symbols ?? [])
            .Where(static symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(static symbol => symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static symbol => symbol, StringComparer.Ordinal)
            .ToArray();

    private static IEnumerable<DateOnly> EnumerateMonths(DateOnly from, DateOnly to)
    {
        var cursor = new DateOnly(from.Year, from.Month, 1);
        var end = new DateOnly(to.Year, to.Month, 1);
        while (cursor <= end)
        {
            yield return cursor;
            cursor = cursor.AddMonths(1);
        }
    }

    private static BacktestPreflightCheckResultDto ValidateDateRange(DateOnly from, DateOnly to)
    {
        if (from > to)
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Date Range",
                Status: BacktestPreflightCheckStatusDto.Failed,
                Message: $"Start date {from:yyyy-MM-dd} is after end date {to:yyyy-MM-dd}",
                Remediation: "Set a From date that is on or before the To date.");
        }

        return new BacktestPreflightCheckResultDto(
            Name: "Date Range",
            Status: BacktestPreflightCheckStatusDto.Passed,
            Message: "Date range is valid.");
    }

    private static BacktestPreflightCheckResultDto ValidateDataRoot(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Data Root",
                Status: BacktestPreflightCheckStatusDto.Failed,
                Message: "Data root is required.",
                Remediation: "Provide a readable data root path.");
        }

        if (!Directory.Exists(dataRoot))
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Data Root",
                Status: BacktestPreflightCheckStatusDto.Failed,
                Message: $"Data root '{dataRoot}' does not exist.",
                Remediation: "Create the directory or select an existing data root.");
        }

        return new BacktestPreflightCheckResultDto(
            Name: "Data Root",
            Status: BacktestPreflightCheckStatusDto.Passed,
            Message: "Data root exists and is readable.");
    }

    private static BacktestPreflightCheckResultDto ValidateSymbols(IReadOnlyList<string>? symbols)
    {
        if (symbols is null || symbols.Count == 0)
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Symbol Scope",
                Status: BacktestPreflightCheckStatusDto.Warning,
                Message: "No symbols were specified. The engine will infer symbols from available data.",
                Remediation: "Specify symbols to constrain replay scope and reduce run time.");
        }

        var duplicates = symbols
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .GroupBy(s => s)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .OrderBy(s => s)
            .ToArray();

        if (duplicates.Length > 0)
        {
            return new BacktestPreflightCheckResultDto(
                Name: "Symbol Scope",
                Status: BacktestPreflightCheckStatusDto.Warning,
                Message: "Duplicate symbols were detected.",
                Remediation: "Remove duplicate symbols to avoid redundant processing.",
                Details: new Dictionary<string, string>
                {
                    ["duplicates"] = string.Join(",", duplicates)
                });
        }

        return new BacktestPreflightCheckResultDto(
            Name: "Symbol Scope",
            Status: BacktestPreflightCheckStatusDto.Passed,
            Message: "Symbol list is valid.");
    }
}
