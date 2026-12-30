using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Utilities;
using Microsoft.Extensions.Logging;

namespace Meridian.Infrastructure.Adapters.NasdaqTrader;

/// <summary>Which directory rows become Security Master create requests.</summary>
public enum NasdaqTraderIngestScope
{
    /// <summary>Preferred-like listings only: preferred stock, preferred depositary shares and trust preferreds.</summary>
    Preferred = 0,

    /// <summary>Every listing the Equity asset class can hold: common, preferred-like and depositary receipts.</summary>
    Equity = 1
}

/// <summary>The outcome of one directory fetch, with the reasons rows were left out.</summary>
public sealed record NasdaqTraderIngestBatch(
    IReadOnlyList<CreateSecurityRequest> Requests,
    int DirectoryRows,
    int TestIssuesSkipped,
    int OutOfScopeSkipped,
    int MalformedLines,
    IReadOnlyDictionary<NasdaqSymbolDirectoryFile, DateTimeOffset?> FileCreatedAtUtc);

/// <summary>
/// Downloads the public Nasdaq Trader symbol directories (<c>nasdaqlisted.txt</c>,
/// <c>otherlisted.txt</c>) and yields <see cref="CreateSecurityRequest"/> objects for Security
/// Master ingest. Each security carries its ACT, CQS and Nasdaq Integrated symbols as
/// provider-symbol aliases, and preferred series are mastered under Meridian's canonical
/// <c>ROOT-P{Series}</c> ticker.
/// </summary>
/// <remarks>
/// No credentials are needed. Nasdaq serves the same files over HTTPS, so no FTP client is used.
/// The instrument kind comes from <see cref="ListedSecurityNameClassifier"/>, which is
/// name-based. It proposes a classification for review and never supplies preferred terms.
/// </remarks>
public sealed class NasdaqTraderSecurityMasterIngestProvider : IDisposable
{
    /// <summary>The public HTTPS location of the symbol-directory files.</summary>
    public const string DirectoryBaseUrl = "https://www.nasdaqtrader.com/dynamic/SymDir/";

    /// <summary>The Security Master source-system name for rows from this provider.</summary>
    public const string SourceSystem = "nasdaq-trader";

    /// <summary>Provider names used on the alias identifiers.</summary>
    public const string NasdaqIntegratedProvider = "nasdaq-integrated";
    public const string ActProvider = "finra-act";
    public const string CqsProvider = "cqs";

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<NasdaqTraderSecurityMasterIngestProvider> _logger;
    private bool _disposed;

    public NasdaqTraderSecurityMasterIngestProvider(
        ILogger<NasdaqTraderSecurityMasterIngestProvider> logger,
        HttpClient? httpClient = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? HttpClientFactoryProvider.CreateClient(HttpClientNames.NasdaqTraderSymbolDirectory);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Meridian/1.0");
    }

    /// <summary>Downloads and parses one directory file.</summary>
    public async Task<NasdaqSymbolDirectory> FetchDirectoryAsync(NasdaqSymbolDirectoryFile file, CancellationToken ct = default)
    {
        var uri = new Uri(DirectoryBaseUrl + FileName(file), UriKind.Absolute);
        using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Nasdaq Trader directory {File} returned {Status}", file, response.StatusCode);
            throw new HttpRequestException($"Nasdaq Trader symbol directory {FileName(file)} could not be downloaded.", null, response.StatusCode);
        }

        var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var directory = NasdaqSymbolDirectoryParser.Parse(content, file);

        // A directory without its trailer may have been cut short; refuse it rather than
        // ingesting what looks like a complete but partial listing universe.
        if (directory.FileCreatedAtUtc is null)
            throw new InvalidDataException($"Nasdaq Trader symbol directory {FileName(file)} has no File Creation Time trailer and may be truncated.");

        _logger.LogInformation(
            "Nasdaq Trader directory {File} parsed: {Rows} rows, {Malformed} malformed, created {CreatedAt}",
            file, directory.Records.Count, directory.MalformedLineCount, directory.FileCreatedAtUtc);
        return directory;
    }

    /// <summary>Downloads both directories and maps the rows in <paramref name="scope"/> to create requests.</summary>
    public async Task<NasdaqTraderIngestBatch> FetchAllAsync(NasdaqTraderIngestScope scope = NasdaqTraderIngestScope.Preferred, CancellationToken ct = default)
    {
        var directories = new List<NasdaqSymbolDirectory>();
        foreach (var file in new[] { NasdaqSymbolDirectoryFile.NasdaqListed, NasdaqSymbolDirectoryFile.OtherListed })
        {
            ct.ThrowIfCancellationRequested();
            directories.Add(await FetchDirectoryAsync(file, ct).ConfigureAwait(false));
        }

        return BuildBatch(directories, scope);
    }

    /// <summary>Maps parsed directories to a create batch. Exposed for tests and offline files.</summary>
    public static NasdaqTraderIngestBatch BuildBatch(IReadOnlyList<NasdaqSymbolDirectory> directories, NasdaqTraderIngestScope scope)
    {
        ArgumentNullException.ThrowIfNull(directories);

        var requests = new List<CreateSecurityRequest>();
        int rows = 0, tests = 0, outOfScope = 0, malformed = 0;
        var createdAt = new Dictionary<NasdaqSymbolDirectoryFile, DateTimeOffset?>();

        foreach (var directory in directories)
        {
            createdAt[directory.File] = directory.FileCreatedAtUtc;
            malformed += directory.MalformedLineCount;
            var effectiveFrom = directory.FileCreatedAtUtc ?? DateTimeOffset.UtcNow;

            foreach (var record in directory.Records)
            {
                rows++;
                if (record.IsTestIssue)
                {
                    tests++;
                    continue;
                }

                var classification = ListedSecurityNameClassifier.Classify(record.SecurityName, record.IsEtf);
                var request = MapToCreateRequest(directory.File, record, classification, effectiveFrom, scope);
                if (request is null)
                    outOfScope++;
                else
                    requests.Add(request);
            }
        }

        return new NasdaqTraderIngestBatch(requests, rows, tests, outOfScope, malformed, createdAt);
    }

    /// <summary>
    /// Maps one directory row to an Equity create request, or returns null when the row is
    /// outside <paramref name="scope"/> or belongs to an asset class this ingest does not create.
    /// </summary>
    public static CreateSecurityRequest? MapToCreateRequest(
        NasdaqSymbolDirectoryFile file,
        NasdaqSymbolDirectoryRecord record,
        ListedSecurityClassification classification,
        DateTimeOffset effectiveFrom,
        NasdaqTraderIngestScope scope)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(classification);

        var inScope = scope switch
        {
            NasdaqTraderIngestScope.Preferred => classification.IsPreferredLike,
            NasdaqTraderIngestScope.Equity => classification.IsPreferredLike || classification.Kind is
                ListedInstrumentKind.CommonEquity or ListedInstrumentKind.DepositaryReceipt,
            _ => false
        };
        if (!inScope || record.IsTestIssue)
            return null;

        var ticker = ResolveTicker(record);
        var identifiers = new List<SecurityIdentifierDto>
        {
            new(SecurityIdentifierKind.Ticker, ticker, IsPrimary: true, ValidFrom: effectiveFrom, Provider: SourceSystem)
        };
        AddAlias(identifiers, record.NasdaqSymbol, NasdaqIntegratedProvider, effectiveFrom);
        AddAlias(identifiers, record.ActSymbol, ActProvider, effectiveFrom);
        AddAlias(identifiers, record.CqsSymbol, CqsProvider, effectiveFrom);

        var commonTerms = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["displayName"] = record.SecurityName,
            ["currency"] = "USD"
        };
        // A listing code the parser maps to a MIC is stored as the MIC; an unmapped directory letter is
        // kept as the venue label rather than passed off as one.
        if (record.ListingMic is { } listingMic)
            commonTerms["primaryListingMic"] = listingMic;
        else if (!string.IsNullOrWhiteSpace(record.ListingExchangeCode))
            commonTerms["exchange"] = record.ListingExchangeCode;

        // A directory name cannot supply preferred terms (dividend type, liquidation seniority), and
        // the Equity contract requires them for classification "Preferred". Preferred-like rows are
        // therefore created as "Other" with the detected kind as the label; an operator promotes
        // them to "Preferred" through the preferred-terms amend once the prospectus terms are known.
        var assetSpecific = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (OtherClassificationLabel(classification) is { } label)
        {
            assetSpecific["classification"] = "Other";
            assetSpecific["otherClassification"] = label;
        }
        else if (classification.Kind == ListedInstrumentKind.CommonEquity)
        {
            assetSpecific["classification"] = "Common";
        }

        return new CreateSecurityRequest(
            SecurityId: Guid.NewGuid(),
            AssetClass: SecurityAssetClassNames.Equity,
            CommonTerms: JsonSerializer.SerializeToElement(commonTerms),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(assetSpecific),
            Identifiers: identifiers,
            EffectiveFrom: effectiveFrom,
            SourceSystem: SourceSystem,
            UpdatedBy: nameof(NasdaqTraderSecurityMasterIngestProvider),
            SourceRecordId: $"{FileName(file)}:{record.ActSymbol ?? record.Symbol}",
            Reason: $"Bulk ingest from Nasdaq Trader {FileName(file)}; name-based classification {classification.Kind} ({classification.Confidence}): {classification.Reason}");
    }

    /// <summary>
    /// The ticker Meridian masters the row under. A preferred series written in CQS form
    /// (<c>ABRpD</c>) becomes the canonical <c>ABR-PD</c>; any other row keeps its listing symbol.
    /// </summary>
    public static string ResolveTicker(NasdaqSymbolDirectoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return PreferredSeriesSymbol.TryParse(record.CqsSymbol, PreferredSymbolConvention.Cqs, out var series)
            ? series.Format(PreferredSymbolConvention.Canonical)
            : record.Symbol;
    }

    /// <summary>
    /// The <c>otherClassification</c> label a preferred-like row is created with, or null for
    /// rows that are not preferred-like.
    /// </summary>
    public static string? OtherClassificationLabel(ListedSecurityClassification classification)
    {
        ArgumentNullException.ThrowIfNull(classification);
        return classification switch
        {
            { Kind: ListedInstrumentKind.PreferredEquity, Confidence: ListedClassificationConfidence.High } => PreferredStockLabel,
            { Kind: ListedInstrumentKind.PreferredEquity } => UnconfirmedPreferredLabel,
            { Kind: ListedInstrumentKind.PreferredDepositaryShare } => PreferredDepositaryShareLabel,
            { Kind: ListedInstrumentKind.TrustPreferred } => TrustPreferredLabel,
            _ => null
        };
    }

    /// <summary><c>otherClassification</c> labels for preferred-like rows awaiting terms.</summary>
    public const string PreferredStockLabel = "PreferredStock";
    public const string UnconfirmedPreferredLabel = "PreferredUnconfirmed";
    public const string PreferredDepositaryShareLabel = "PreferredDepositaryShare";
    public const string TrustPreferredLabel = "TrustPreferred";

    /// <summary>The directory file name for <paramref name="file"/>.</summary>
    public static string FileName(NasdaqSymbolDirectoryFile file) => file switch
    {
        NasdaqSymbolDirectoryFile.NasdaqListed => "nasdaqlisted.txt",
        NasdaqSymbolDirectoryFile.OtherListed => "otherlisted.txt",
        _ => throw new ArgumentOutOfRangeException(nameof(file), file, null)
    };

    private static void AddAlias(List<SecurityIdentifierDto> identifiers, string? value, string provider, DateTimeOffset validFrom)
    {
        if (!string.IsNullOrWhiteSpace(value))
            identifiers.Add(new(SecurityIdentifierKind.ProviderSymbol, value, IsPrimary: false, ValidFrom: validFrom, Provider: provider));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
