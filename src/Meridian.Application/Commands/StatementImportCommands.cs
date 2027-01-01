using System.Globalization;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Domain.Reconciliation;
using Meridian.Platform.Results;
using Serilog;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles CLI requests to validate or commit broker statement imports.
/// </summary>
public sealed class StatementImportCommands(
    IStatementImportCommitService importCommitService,
    ILogger log) : ICliCommand
{
    internal const string CompareCash = "--statement-compare-cash";

    public IReadOnlyList<string> Triggers { get; } = ["--statement-validate", "--statement-import"];

    public bool CanHandle(string[] args)
        => Has(args, CompareCash)
           || ((Has(args, "--statement-validate") || Has(args, "--statement-import"))
               && (Has(args, "--statement-broker") || Has(args, "--statement-date") || Has(args, "--statement-selector")));

    private static bool ValidComparison(string[] args)
    {
        // Only validation and its local source options may accompany this read-only operation.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!seen.Add(args[i]))
                return false;
            switch (args[i].ToLowerInvariant())
            {
                case CompareCash:
                case "--statement-validate":
                    break;
                case "--statement-source-path":
                case "--statement-connector-id":
                case "--statement-broker":
                case "--statement-selector":
                case "--statement-external-account-id":
                    if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                        return false;
                    break;
                default:
                    return false;
            }
        }
        return seen.Contains("--statement-validate");
    }

    public async Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        var compare = Has(args, CompareCash);
        if (compare && !ValidComparison(args))
        {
            Console.Error.WriteLine("Use --statement-compare-cash with --statement-validate and local file options only. Dates come from the file.");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        var broker = Get(args, "--statement-broker") ?? "samplebroker";
        var path = Get(args, "--statement-source-path");
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.Error.WriteLine("Missing required option: --statement-source-path <path>");
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);
        }

        if (!TryGetStatementDate(args, out var statementDate))
        {
            Console.Error.WriteLine("Invalid --statement-date. Use yyyy-MM-dd.");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        byte[] content;
        try
        {
            // Bound the file before buffering it into memory: the connectors are invoked only after the
            // whole file is read, and a very large camt.053/BAI2 file could otherwise exhaust the CLI
            // process. Apply the same 20 MiB limit the workstation upload route enforces.
            var fileInfo = new FileInfo(path);
            if (fileInfo.Exists && fileInfo.Length > StatementConnectorLimits.MaxFileBytes)
            {
                Console.Error.WriteLine(
                    $"Statement file exceeds the {StatementConnectorLimits.MaxFileBytes / (1024 * 1024)} MiB import limit.");
                return CliResult.Fail(ErrorCode.ValidationFailed);
            }

            // Read the raw source once and route both validate and import through the connector pipeline
            // (CSV, OFX, IB Flex, Alpaca, camt.053, BAI2) rather than the CSV/IB-Flex-only broker router,
            // so the bank formats registered for the workstation are equally usable from the CLI. The
            // connector resolves from file content unless an explicit connector id is supplied.
            content = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return CliResult.Fail(ErrorCode.FileNotFound);
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return CliResult.Fail(ErrorCode.FileAccessDenied);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return CliResult.Fail(ErrorCode.ReadFailed);
        }

        var document = new StatementSourceDocument(
            Path.GetFileName(path),
            content,
            MappingProfileId: Get(args, "--statement-mapping-profile-id"),
            ExternalAccountId: Get(args, "--statement-external-account-id"))
        {
            StatementSelector = Get(args, "--statement-selector")
        };
        if (Has(args, "--statement-selector") && (string.IsNullOrWhiteSpace(document.StatementSelector)
            || document.StatementSelector.StartsWith("--", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("--statement-selector requires a selector from statement validation.");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        if (args.Contains("--statement-validate", StringComparer.OrdinalIgnoreCase))
        {
            var result = await importCommitService
                .ValidateAsync(document, Get(args, "--statement-connector-id"), ct)
                .ConfigureAwait(false);
            Console.WriteLine($"valid={result.IsValid}; rows={result.RecordCount}");
            foreach (var choice in result.StatementChoices)
                Console.WriteLine($"statement-choice={System.Text.Json.JsonSerializer.Serialize(choice)}");
            foreach (var error in result.Errors)
                Console.WriteLine($"error={error}");
            if (compare && result.IsValid)
                return WriteClosingCash(result);

            return result.IsValid ? CliResult.Ok() : CliResult.Fail(ErrorCode.ValidationFailed);
        }

        // The connector pipeline distinguishes the source channel (broker vs custodian), not a broker
        // name; derive it from the request and carry the operator's broker/custodian label as the
        // institution.
        var sourceKind = Get(args, "--statement-source-kind")
            ?? (string.Equals(broker, "custodian", StringComparison.OrdinalIgnoreCase) ? "custodian" : "broker");

        if (document.StatementSelector is not null
            && (string.IsNullOrWhiteSpace(document.ExternalAccountId) || string.IsNullOrWhiteSpace(Get(args, "--statement-fund-account-id"))))
        {
            Console.Error.WriteLine("A selected statement requires --statement-external-account-id and --statement-fund-account-id.");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }
        DateOnly periodStart;
        DateOnly periodEnd;
        if (document.StatementSelector is not null)
        {
            var validation = await importCommitService.ValidateAsync(document, Get(args, "--statement-connector-id"), ct).ConfigureAwait(false);
            if (!validation.IsValid || validation.SelectedStatement is not { } selected)
            {
                Console.Error.WriteLine($"Cannot validate the selected statement. {string.Join(" ", validation.Errors)}");
                return CliResult.Fail(ErrorCode.ValidationFailed);
            }
            var selectedStart = SelectedBoundary(args, "--statement-period-start", selected.PeriodStart);
            var selectedEnd = SelectedBoundary(args, "--statement-period-end", selected.PeriodEnd);
            if (selectedStart is null || selectedEnd is null || selectedStart > selectedEnd)
            {
                Console.Error.WriteLine("Supply --statement-period-start and --statement-period-end for missing source dates. Dates must agree with the statement and be in chronological order.");
                return CliResult.Fail(ErrorCode.ValidationFailed);
            }
            periodStart = selectedStart.Value;
            periodEnd = selectedEnd.Value;
        }
        else
        {
            periodStart = TryGetDate(args, "--statement-period-start", out var start) ? start : statementDate;
            periodEnd = TryGetDate(args, "--statement-period-end", out var end) ? end : statementDate;
        }

        var commitRequest = new StatementImportCommitRequest(
            document,
            ConnectorId: Get(args, "--statement-connector-id"),
            SourceKind: sourceKind,
            SourceInstitution: Get(args, "--statement-source-institution") ?? Get(args, "--statement-custodian") ?? broker,
            FundAccountId: Get(args, "--statement-fund-account-id") ?? "legacy-fund-account",
            ExternalAccountId: Get(args, "--statement-external-account-id") ?? "legacy-external-account",
            PeriodStart: periodStart,
            PeriodEnd: periodEnd,
            ToleranceProfileId: Get(args, "--statement-tolerance-profile-id") ?? StatementToleranceProfile.DefaultProfileId,
            ImportedBy: Get(args, "--statement-imported-by") ?? Environment.UserName);

        var imported = await importCommitService.CommitAsync(commitRequest, ct).ConfigureAwait(false);
        Console.WriteLine($"imported={imported.RunId}; rows={imported.RecordCount}; breaks={imported.BreakCount}; cases={imported.CaseCount}");
        log.Information("Imported statement {RunId} from {SourcePath} through the connector pipeline", imported.RunId, path);
        return CliResult.Ok();
    }

    private static DateOnly? SelectedBoundary(string[] args, string key, DateOnly? source)
    {
        if (!Has(args, key))
            return source;
        if (!DateOnly.TryParseExact(Get(args, key), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            return null;
        return source is null || source == value ? value : null;
    }

    private static CliResult WriteClosingCash(StatementImportValidationResult result)
    {
        if (result.ClosingCash is not { } cash)
        {
            Console.WriteLine("cash-comparison=unsupported-format");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        static string Amount(decimal? amount) => amount?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

        Console.WriteLine($"cash-comparison={cash.Limitation ?? "comparable"}; connector={cash.ConnectorId}; source-sha256={cash.SourceSha256}");
        if (result.SelectedStatement is { } selected)
            Console.WriteLine($"statement-selector={selected.Selector}");
        if (cash.AsOf is { } date)
        {
            Console.WriteLine(FormattableString.Invariant($"statement-close={date:yyyy-MM-dd}; currency={cash.Currency}"));
            Console.WriteLine($"booked={Amount(cash.Booked)}; available={Amount(cash.Available)}; booked-minus-available={Amount(cash.BookedMinusAvailable)}");
        }

        return cash.Limitation is null ? CliResult.Ok() : CliResult.Fail(ErrorCode.ValidationFailed);
    }

    private static bool Has(string[] args, string key)
        => args.Contains(key, StringComparer.OrdinalIgnoreCase);

    private static string? Get(string[] args, string key)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i < args.Length - 1 ? args[i + 1] : null;
    }

    private static bool TryGetStatementDate(string[] args, out DateOnly statementDate)
    {
        if (TryGetDate(args, "--statement-date", out statementDate))
            return true;

        if (!Has(args, "--statement-date"))
        {
            statementDate = DateOnly.FromDateTime(DateTime.UtcNow);
            return true;
        }

        return false;
    }

    private static bool TryGetDate(string[] args, string key, out DateOnly date)
    {
        var value = Get(args, key);
        return DateOnly.TryParse(value, out date);
    }
}
