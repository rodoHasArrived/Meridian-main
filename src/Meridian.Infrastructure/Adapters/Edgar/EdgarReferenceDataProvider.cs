using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Utilities;
using Microsoft.Extensions.Logging;

namespace Meridian.Infrastructure.Adapters.Edgar;

/// <summary>
/// Fetches SEC EDGAR ticker, submissions, and companyfacts reference data.
/// </summary>
public sealed class EdgarReferenceDataProvider : IEdgarReferenceDataProvider, IDisposable
{
    internal const string CompanyTickersUrl = "https://www.sec.gov/files/company_tickers.json";
    internal const string CompanyTickersExchangeUrl = "https://www.sec.gov/files/company_tickers_exchange.json";
    internal const string CompanyTickersMutualFundsUrl = "https://www.sec.gov/files/company_tickers_mf.json";
    internal const string SubmissionsBulkUrl = "https://www.sec.gov/Archives/edgar/daily-index/bulkdata/submissions.zip";
    internal const string CompanyFactsBulkUrl = "https://www.sec.gov/Archives/edgar/daily-index/xbrl/companyfacts.zip";
    internal const string SubmissionsBaseUrl = "https://data.sec.gov/submissions/CIK{0}.json";
    internal const string CompanyFactsBaseUrl = "https://data.sec.gov/api/xbrl/companyfacts/CIK{0}.json";

    private const string EdgarUserAgent = "Meridian/1.0 contact@meridian.io";
    private const int MaxJsonCharacters = 32 * 1024 * 1024;
    private const int MaxHistoricalFiles = 128;
    private const int MaxHistoricalRows = 250_000;
    private const long MaxArchiveBytes = 8L * 1024 * 1024 * 1024;

    private static readonly string[] AssetsConcepts = ["Assets"];
    private static readonly string[] LiabilitiesConcepts = ["Liabilities"];
    private static readonly string[] EquityConcepts =
    [
        "StockholdersEquity",
        "StockholdersEquityIncludingPortionAttributableToNoncontrollingInterest"
    ];
    private static readonly string[] RevenueConcepts =
    [
        "RevenueFromContractWithCustomerExcludingAssessedTax",
        "Revenues",
        "SalesRevenueNet"
    ];
    private static readonly string[] NetIncomeConcepts = ["NetIncomeLoss", "ProfitLoss"];
    private static readonly string[] EpsDilutedConcepts = ["EarningsPerShareDiluted"];
    private static readonly string[] OperatingCashFlowConcepts = ["NetCashProvidedByUsedInOperatingActivities"];
    private static readonly string[] SharesOutstandingConcepts =
    [
        "EntityCommonStockSharesOutstanding",
        "WeightedAverageNumberOfDilutedSharesOutstanding",
        "WeightedAverageNumberOfSharesOutstandingBasic"
    ];
    private static readonly string[] PublicFloatConcepts = ["EntityPublicFloat"];
    private static readonly string[] TradingSymbolConcepts = ["TradingSymbol"];
    private static readonly string[] SecurityTitleConcepts = ["Security12bTitle"];
    private static readonly string[] SecurityExchangeNameConcepts = ["SecurityExchangeName"];
    private static readonly string[] EntityFileNumberConcepts = ["EntityFileNumber"];
    private static readonly string[] CommonStockSharesIssuedConcepts = ["CommonStockSharesIssued"];
    private static readonly string[] WeightedAverageBasicSharesConcepts = ["WeightedAverageNumberOfSharesOutstandingBasic"];
    private static readonly string[] WeightedAverageDilutedSharesConcepts = ["WeightedAverageNumberOfDilutedSharesOutstanding"];

    private readonly HttpClient _webClient;
    private readonly HttpClient _dataClient;
    private readonly HttpClient _archiveClient;
    private readonly bool _ownsWebClient;
    private readonly bool _ownsDataClient;
    private readonly bool _ownsArchiveClient;
    private readonly RateLimiter _rateLimiter;
    private readonly ILogger<EdgarReferenceDataProvider> _logger;
    private bool _disposed;

    public EdgarReferenceDataProvider(
        ILogger<EdgarReferenceDataProvider> logger,
        IHttpClientFactory? httpClientFactory = null,
        HttpClient? webClient = null,
        HttpClient? dataClient = null,
        HttpClient? archiveClient = null)
    {
        _logger = logger;

        _webClient = webClient
            ?? httpClientFactory?.CreateClient(HttpClientNames.EdgarSymbolSearch)
            ?? HttpClientFactoryProvider.CreateClient(HttpClientNames.EdgarSymbolSearch);
        _dataClient = dataClient
            ?? httpClientFactory?.CreateClient(HttpClientNames.EdgarSecurityMaster)
            ?? HttpClientFactoryProvider.CreateClient(HttpClientNames.EdgarSecurityMaster);
        _archiveClient = archiveClient
            ?? httpClientFactory?.CreateClient(HttpClientNames.EdgarSecurityMaster)
            ?? HttpClientFactoryProvider.CreateClient(HttpClientNames.EdgarSecurityMaster);

        _ownsWebClient = webClient is null && httpClientFactory is null;
        _ownsDataClient = dataClient is null && httpClientFactory is null;
        _ownsArchiveClient = archiveClient is null && httpClientFactory is null;

        foreach (var client in new[] { _webClient, _dataClient, _archiveClient })
        {
            ConfigureEdgarHeaders(client);
        }

        // SEC fair-access guidance is currently 10 requests/second; use 8/sec to leave headroom.
        _rateLimiter = new RateLimiter(8, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(125), null);
    }

    public async Task<IReadOnlyList<EdgarTickerAssociation>> FetchTickerAssociationsAsync(CancellationToken ct = default)
    {
        var associations = new Dictionary<string, EdgarTickerAssociation>(StringComparer.OrdinalIgnoreCase);

        var companyTickerJson = await FetchRequiredTextAsync(_webClient, CompanyTickersUrl, ct).ConfigureAwait(false);
        AddRequiredAssociations(ParseCompanyTickers(companyTickerJson), associations);

        var exchangeJson = await FetchRequiredTextAsync(_webClient, CompanyTickersExchangeUrl, ct).ConfigureAwait(false);
        AddRequiredAssociations(ParseCompanyTickersExchange(exchangeJson), associations);

        var mutualFundJson = await FetchRequiredTextAsync(_webClient, CompanyTickersMutualFundsUrl, ct).ConfigureAwait(false);
        AddRequiredAssociations(ParseMutualFundTickers(mutualFundJson), associations);

        return associations.Values
            .OrderBy(a => a.Cik, StringComparer.Ordinal)
            .ThenBy(a => a.Ticker, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.SeriesId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ClassId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<EdgarFilerRecord>> FetchBulkSubmissionsAsync(
        int? maxFilers = null,
        CancellationToken ct = default)
    {
        if (maxFilers is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFilers));
        var records = new List<EdgarFilerRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);
        using var response = await _archiveClient.GetAsync(
                SubmissionsBulkUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct)
            .ConfigureAwait(false);

        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException($"EDGAR submissions archive unavailable: {response.StatusCode}.", null, response.StatusCode);

        await using var stream = await SpoolArchiveAsync(response.Content, ct).ConfigureAwait(false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

        // Index only historical filenames, not their contents. Duplicate names cannot be resolved safely.
        var historicalEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var historical in zip.Entries.Where(e => e.Name.Contains("-submissions-", StringComparison.Ordinal)))
            if (!historicalEntries.TryAdd(historical.Name, historical))
                throw new InvalidDataException("Duplicate EDGAR historical archive entry.");

        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (IsDirectory(entry) || !entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            // Historical sidecars are not independent issuers; single-issuer acquisition checks their index.
            if (entry.Name.Contains("-submissions-", StringComparison.Ordinal))
                continue;

            var entryCik = ExtractCikFromEntryName(entry.FullName);
            if (entryCik.Length == 0 || !seen.Add(entryCik))
                throw new InvalidDataException("Malformed or duplicate EDGAR submissions archive entry identity.");

            string json;
            await using (var entryStream = entry.Open())
                json = await ReadBoundedTextAsync(entryStream, ct).ConfigureAwait(false);
            var record = ParseSubmission(json, fallbackCik: entryCik)
                ?? throw new InvalidDataException("EDGAR submissions archive entry identity or payload mismatch.");
            record = record with
            {
                RecentFilings = record.RecentFilings.Select(row => row with { SourceLocation = $"{SubmissionsBulkUrl}#{entry.FullName}" }).ToArray()
            };
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.GetProperty("filings").TryGetProperty("files", out var historicalFiles))
            {
                record = await CompleteHistoricalFilesAsync(record, historicalFiles, async (name, token) =>
                {
                    if (!historicalEntries.TryGetValue(name, out var historical))
                        throw new InvalidDataException("EDGAR archive omitted a referenced historical filing file.");
                    await using var historyStream = historical.Open();
                    var text = await ReadBoundedTextAsync(historyStream, token).ConfigureAwait(false);
                    return (text, $"{SubmissionsBulkUrl}#{historical.FullName}");
                }, ct).ConfigureAwait(false);
            }

            if (records.Count >= 250_000)
                throw new InvalidDataException("EDGAR bulk filer population exceeds the bounded acquisition budget.");
            records.Add(record);
            if (maxFilers is > 0 && records.Count >= maxFilers.Value)
                break;
        }

        return records;
    }

    public async Task<IReadOnlyList<EdgarXbrlFact>> FetchBulkCompanyFactsAsync(
        IReadOnlySet<string>? ciks = null,
        int? maxFilers = null,
        CancellationToken ct = default)
    {
        if (maxFilers is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFilers));
        var facts = new List<EdgarXbrlFact>();
        var normalizedFilter = ciks?.Select(RequireCik).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matchedFilers = 0;

        await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);
        using var response = await _archiveClient.GetAsync(
                CompanyFactsBulkUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct)
            .ConfigureAwait(false);

        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException($"EDGAR companyfacts archive unavailable: {response.StatusCode}.", null, response.StatusCode);

        await using var stream = await SpoolArchiveAsync(response.Content, ct).ConfigureAwait(false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

        // Stream ZIP entries one at a time; companyfacts.zip is large enough that all-entry buffering is unsafe.
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (IsDirectory(entry) || !entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            var entryCik = ExtractCikFromEntryName(entry.FullName);
            if (entryCik.Length == 0 || !seen.Add(entryCik))
                throw new InvalidDataException("Malformed or duplicate EDGAR companyfacts archive entry identity.");
            if (normalizedFilter is not null && !normalizedFilter.Contains(entryCik))
                continue;

            await using var entryStream = entry.Open();
            var json = await ReadBoundedTextAsync(entryStream, ct).ConfigureAwait(false);
            var parsed = ParseCompanyFacts(json, entryCik, strict: true, sourceLocation: $"{CompanyFactsBulkUrl}#{entry.FullName}");
            if (parsed.Count > 2_000_000 - facts.Count)
                throw new InvalidDataException("EDGAR bulk fact population exceeds the bounded acquisition budget.");

            facts.AddRange(parsed);
            matchedFilers++;

            if (maxFilers is > 0 && matchedFilers >= maxFilers.Value)
                break;
        }

        if (normalizedFilter is not null &&
            matchedFilers != Math.Min(normalizedFilter.Count, maxFilers ?? int.MaxValue))
            throw new InvalidDataException("EDGAR bulk archive did not contain the requested issuer population.");

        return facts;
    }

    public async Task<EdgarFilerRecord?> FetchSubmissionAsync(string cik, CancellationToken ct = default)
    {
        var normalized = RequireCik(cik);
        var url = string.Format(SubmissionsBaseUrl, normalized);
        var json = await FetchRequiredTextAsync(_dataClient, url, ct).ConfigureAwait(false);
        var filer = ParseSubmission(json, normalized)
            ?? throw new InvalidDataException("Invalid EDGAR submission or issuer identity.");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("filings", out var filings) || filings.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("EDGAR submission lacks a filing population.");

        // A missing file index is not proof of complete history.
        if (!filings.TryGetProperty("files", out var files))
            return filer;
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > MaxHistoricalFiles)
            throw new InvalidDataException("EDGAR historical file index is malformed or exceeds the bounded acquisition budget.");

        return await CompleteHistoricalFilesAsync(filer, files, async (name, token) =>
        {
            var source = $"https://data.sec.gov/submissions/{name}";
            return (await FetchRequiredTextAsync(_dataClient, source, token).ConfigureAwait(false), source);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<EdgarFilerRecord> CompleteHistoricalFilesAsync(
        EdgarFilerRecord filer, JsonElement files,
        Func<string, CancellationToken, Task<(string Json, string Source)>> fetch, CancellationToken ct)
    {
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > MaxHistoricalFiles)
            throw new InvalidDataException("EDGAR historical file index is malformed or exceeds the bounded acquisition budget.");

        var normalized = filer.Cik;
        var all = new List<EdgarFilingSummary>(filer.RecentFilings);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (file.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Malformed EDGAR historical file descriptor.");
            var name = GetString(file, "name");
            var prefix = $"CIK{normalized}-submissions-";
            if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal) ||
                !name.EndsWith(".json", StringComparison.Ordinal) ||
                name.Length != prefix.Length + 3 + 5 ||
                !name.AsSpan(prefix.Length, 3).ToString().All(c => c is >= '0' and <= '9') ||
                !names.Add(name))
                throw new InvalidDataException("Invalid, repeated or foreign EDGAR historical file identity.");

            var expectedCount = GetInt(file, "filingCount");
            if (expectedCount is null or < 0 || expectedCount > MaxHistoricalRows - all.Count)
                throw new InvalidDataException("EDGAR historical filing count is missing or exceeds the acquisition budget.");
            var from = GetDateOnly(file, "filingFrom");
            var to = GetDateOnly(file, "filingTo");
            if (from is null || to is null || from > to)
                throw new InvalidDataException("Invalid EDGAR historical coverage dates.");

            var (history, source) = await fetch(name, ct).ConfigureAwait(false);
            using var historyDocument = JsonDocument.Parse(history);
            var rows = ParseFilingArray(historyDocument.RootElement, normalized, HashText(history), source);
            if (rows.Count != expectedCount ||
                rows.Any(row => row.FilingDate is null || row.FilingDate < from || row.FilingDate > to))
                throw new InvalidDataException("EDGAR historical file does not match its declared coverage.");
            all.AddRange(rows);
        }

        return filer with
        {
            RecentFilings = DeduplicateFilings(all),
            HistoricalFilesComplete = true
        };
    }

    public async Task<IReadOnlyList<EdgarXbrlFact>> FetchCompanyFactsAsync(string cik, CancellationToken ct = default)
    {
        var normalized = RequireCik(cik);
        var url = string.Format(CompanyFactsBaseUrl, normalized);
        var json = await FetchRequiredTextAsync(_dataClient, url, ct).ConfigureAwait(false);
        return ParseCompanyFacts(json, normalized, strict: true, sourceLocation: url);
    }

    public async Task<EdgarSecurityDataRecord> FetchSecurityDataAsync(
        EdgarFilerRecord filer,
        int? maxFilings = null,
        CancellationToken ct = default)
    {
        var debtOfferings = new List<EdgarDebtOfferingTerms>();
        var fundHoldings = new List<EdgarFundHolding>();
        var candidateFilings = filer.RecentFilings
            .Where(IsSecurityDataCandidate)
            .Take(maxFilings.GetValueOrDefault(25))
            .ToArray();

        foreach (var filing in candidateFilings)
        {
            ct.ThrowIfCancellationRequested();

            var documents = await FetchCandidateFilingDocumentsAsync(filing, ct).ConfigureAwait(false);
            foreach (var document in documents)
            {
                ct.ThrowIfCancellationRequested();

                var content = await FetchTextAsync(_archiveClient, document.Url, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(content))
                    continue;

                if (IsFundHoldingCandidate(filing, document))
                {
                    fundHoldings.AddRange(EdgarSecurityDocumentParser.ParseFundHoldings(
                        filing,
                        document.Name,
                        content));
                }

                if (IsDebtCandidate(filing, document))
                {
                    debtOfferings.AddRange(EdgarSecurityDocumentParser.ParseDebtOfferings(
                        filing,
                        document.Name,
                        document.Description,
                        content));
                }
            }
        }

        return new EdgarSecurityDataRecord(
            filer.Cik,
            debtOfferings,
            fundHoldings,
            DateTimeOffset.UtcNow);
    }

    internal static IReadOnlyList<EdgarTickerAssociation> ParseCompanyTickers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<EdgarTickerAssociation>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Array.Empty<EdgarTickerAssociation>();

            var results = new List<EdgarTickerAssociation>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var obj = prop.Value;
                var cik = NormalizeCik(GetString(obj, "cik_str"));
                var ticker = NormalizeTicker(GetString(obj, "ticker"));
                var name = GetString(obj, "title");

                if (cik.Length == 0 || ticker.Length == 0)
                    continue;

                results.Add(new EdgarTickerAssociation(
                    Cik: cik,
                    Ticker: ticker,
                    Name: name,
                    Exchange: null,
                    SeriesId: null,
                    ClassId: null,
                    SecurityType: "OperatingCompany",
                    Source: "company_tickers"));
            }

            return results;
        }
        catch (JsonException)
        {
            return Array.Empty<EdgarTickerAssociation>();
        }
    }

    internal static IReadOnlyList<EdgarTickerAssociation> ParseCompanyTickersExchange(string? json)
        => ParseFieldsDataAssociations(json, "company_tickers_exchange", defaultSecurityType: "OperatingCompany");

    internal static IReadOnlyList<EdgarTickerAssociation> ParseMutualFundTickers(string? json)
        => ParseFieldsDataAssociations(json, "company_tickers_mf", defaultSecurityType: "MutualFund");

    internal static EdgarFilerRecord? ParseSubmission(string? json, string? fallbackCik)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var cik = ReadCik(root);
            if (cik.Length == 0 || (fallbackCik is not null && NormalizeCik(fallbackCik) != cik))
                return null;

            var name = GetString(root, "name")
                ?? GetString(root, "entityName")
                ?? cik;

            return new EdgarFilerRecord(
                Cik: cik,
                Name: name,
                EntityType: GetString(root, "entityType"),
                Sic: GetString(root, "sic"),
                SicDescription: GetString(root, "sicDescription"),
                Category: GetString(root, "category"),
                StateOfIncorporation: GetString(root, "stateOfIncorporation"),
                StateOfIncorporationDescription: GetString(root, "stateOfIncorporationDescription"),
                FiscalYearEnd: GetString(root, "fiscalYearEnd"),
                Ein: GetString(root, "ein"),
                Description: GetString(root, "description"),
                Website: GetString(root, "website"),
                InvestorWebsite: GetString(root, "investorWebsite"),
                Phone: GetString(root, "phone"),
                BusinessAddress: ParseAddress(root, "business"),
                MailingAddress: ParseAddress(root, "mailing"),
                InsiderTransactionForOwnerExists: GetBool(root, "insiderTransactionForOwnerExists"),
                InsiderTransactionForIssuerExists: GetBool(root, "insiderTransactionForIssuerExists"),
                Flags: GetStringArray(root, "flags"),
                Tickers: GetStringArray(root, "tickers"),
                Exchanges: GetStringArray(root, "exchanges"),
                FormerNames: ParseFormerNames(root),
                RecentFilings: ParseRecentFilings(root, cik, HashText(json)),
                RetrievedAtUtc: DateTimeOffset.UtcNow)
            {
                SourceSha256 = HashText(json)
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<EdgarXbrlFact> ParseCompanyFacts(
        string? json, string? expectedCik = null, bool strict = false, string? sourceLocation = null)
    {
        IReadOnlyList<EdgarXbrlFact> Invalid()
        {
            if (strict)
                throw new InvalidDataException("EDGAR companyfacts payload is malformed or has conflicting identity.");
            return Array.Empty<EdgarXbrlFact>();
        }

        if (string.IsNullOrWhiteSpace(json))
            return Invalid();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("facts", out var factsNode) ||
                factsNode.ValueKind != JsonValueKind.Object)
                return Invalid();

            var cik = ReadCik(root);
            if (cik.Length == 0 || (expectedCik is not null && NormalizeCik(expectedCik) != cik))
                return Invalid();

            var sourceHash = HashText(json);

            var facts = new List<EdgarXbrlFact>();
            foreach (var taxonomy in factsNode.EnumerateObject())
            {
                if (taxonomy.Value.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(taxonomy.Name))
                    return Invalid();

                foreach (var concept in taxonomy.Value.EnumerateObject())
                {
                    if (concept.Value.ValueKind != JsonValueKind.Object ||
                        !concept.Value.TryGetProperty("units", out var units) ||
                        units.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(concept.Name))
                        return Invalid();

                    foreach (var unit in units.EnumerateObject())
                    {
                        if (unit.Value.ValueKind != JsonValueKind.Array || string.IsNullOrWhiteSpace(unit.Name))
                            return Invalid();

                        foreach (var factNode in unit.Value.EnumerateArray())
                        {
                            if (factNode.ValueKind != JsonValueKind.Object)
                                return Invalid();
                            var accession = GetString(factNode, "accn");
                            var start = GetDateOnly(factNode, "start");
                            var end = GetDateOnly(factNode, "end");
                            var filed = GetDateOnly(factNode, "filed");
                            if (strict && (!EdgarIdentity.IsAccession(accession) || end is null || filed is null ||
                                (start.HasValue && start > end) || !factNode.TryGetProperty("val", out var value) ||
                                value.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.True or JsonValueKind.False))
                                return Invalid();

                            facts.Add(new EdgarXbrlFact(
                                Cik: cik,
                                Taxonomy: taxonomy.Name,
                                Concept: concept.Name,
                                Unit: unit.Name,
                                NumericValue: GetDecimal(factNode, "val"),
                                RawValue: GetRawScalar(factNode, "val"),
                                StartDate: GetDateOnly(factNode, "start"),
                                EndDate: GetDateOnly(factNode, "end"),
                                FiscalYear: GetInt(factNode, "fy"),
                                FiscalPeriod: GetString(factNode, "fp"),
                                Form: GetString(factNode, "form"),
                                AccessionNumber: GetString(factNode, "accn"),
                                FiledDate: GetDateOnly(factNode, "filed"),
                                Frame: GetString(factNode, "frame"))
                            {
                                SourceSha256 = sourceHash,
                                SourceLocation = sourceLocation
                            });
                        }
                    }
                }
            }

            return facts;
        }
        catch (JsonException)
        {
            return Invalid();
        }
    }

    public static IssuerFactSnapshot CreateIssuerFactSnapshot(
        string cik,
        IReadOnlyList<EdgarXbrlFact> facts)
        => new(
            NormalizeCik(cik),
            DateTimeOffset.UtcNow,
            PickAnyFact(facts, TradingSymbolConcepts),
            PickAnyFact(facts, SecurityTitleConcepts),
            PickAnyFact(facts, SecurityExchangeNameConcepts),
            PickAnyFact(facts, EntityFileNumberConcepts),
            PickFact(facts, AssetsConcepts),
            PickFact(facts, LiabilitiesConcepts),
            PickFact(facts, EquityConcepts),
            PickFact(facts, RevenueConcepts),
            PickFact(facts, NetIncomeConcepts),
            PickFact(facts, EpsDilutedConcepts),
            PickFact(facts, OperatingCashFlowConcepts),
            PickFact(facts, SharesOutstandingConcepts),
            PickFact(facts, CommonStockSharesIssuedConcepts),
            PickFact(facts, WeightedAverageBasicSharesConcepts),
            PickFact(facts, WeightedAverageDilutedSharesConcepts),
            PickFact(facts, PublicFloatConcepts));

    internal static string NormalizeCik(string? cik)
        => EdgarIdentity.NormalizeCik(cik);

    private static string RequireCik(string cik)
    {
        var normalized = NormalizeCik(cik);
        return normalized.Length > 0 ? normalized : throw new ArgumentException("Invalid SEC CIK.", nameof(cik));
    }

    private static string ReadCik(JsonElement root)
    {
        var properties = root.EnumerateObject().Where(p => p.Name.Equals("cik", StringComparison.OrdinalIgnoreCase)).ToArray();
        return properties.Length == 1 ? NormalizeCik(properties[0].Value.GetScalarStringOrNull()) : string.Empty;
    }

    private static string HashText(string text)
        => Sha256Digest.ComputeUtf8(text);

    private async Task<string> FetchRequiredTextAsync(HttpClient client, string url, CancellationToken ct)
    {
        await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException($"EDGAR source did not return a complete HTTP 200 response: {response.StatusCode}.", null, response.StatusCode);

        await using var stream = await OpenDecodedStreamAsync(response.Content, ct).ConfigureAwait(false);
        return await ReadBoundedTextAsync(stream, ct).ConfigureAwait(false);
    }

    private static async Task<string> ReadBoundedTextAsync(Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var buffer = new char[8192];
        var text = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            if (count > MaxJsonCharacters - text.Length)
                throw new InvalidDataException("EDGAR text exceeds the bounded acquisition budget.");
            text.Append(buffer, 0, count);
        }

        return text.ToString();
    }

    private static async Task<FileStream> SpoolArchiveAsync(HttpContent content, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"meridian-edgar-{Guid.NewGuid():N}.zip");
        var target = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await using var source = await OpenDecodedStreamAsync(content, ct).ConfigureAwait(false);
            var buffer = new byte[65536];
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
            {
                if (count > MaxArchiveBytes - target.Length)
                    throw new InvalidDataException("EDGAR bulk archive exceeds the bounded acquisition budget.");
                await target.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }

            target.Position = 0;
            return target;
        }
        catch
        {
            await target.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<string?> FetchTextAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            await _rateLimiter.WaitForSlotAsync(ct).ConfigureAwait(false);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("EDGAR request to {Url} returned {Status}", url, response.StatusCode);
                return null;
            }

            await using var stream = await OpenDecodedStreamAsync(response.Content, ct).ConfigureAwait(false);
            return await ReadBoundedTextAsync(stream, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EDGAR request to {Url} failed", url);
            return null;
        }
    }

    private static async Task<Stream> OpenDecodedStreamAsync(HttpContent content, CancellationToken ct)
    {
        var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var encoding = content.Headers.ContentEncoding.FirstOrDefault();

        return encoding?.ToLowerInvariant() switch
        {
            "gzip" => new GZipStream(stream, CompressionMode.Decompress),
            "deflate" => new DeflateStream(stream, CompressionMode.Decompress),
            "br" => new BrotliStream(stream, CompressionMode.Decompress),
            _ => stream
        };
    }

    private static void ConfigureEdgarHeaders(HttpClient client)
    {
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", EdgarUserAgent);
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");
    }

    private static void AddRequiredAssociations(
        IReadOnlyList<EdgarTickerAssociation> source, IDictionary<string, EdgarTickerAssociation> target)
    {
        if (source.Count == 0)
            throw new InvalidDataException("EDGAR ticker population was empty or malformed.");
        AddAssociations(source, target);
    }

    private static void AddAssociations(
        IEnumerable<EdgarTickerAssociation> source,
        IDictionary<string, EdgarTickerAssociation> target)
    {
        foreach (var association in source)
        {
            var key = AssociationKey(association);
            if (!target.TryGetValue(key, out var existing))
            {
                target[key] = association;
                continue;
            }

            target[key] = existing with
            {
                Name = association.Name ?? existing.Name,
                Exchange = association.Exchange ?? existing.Exchange,
                SeriesId = association.SeriesId ?? existing.SeriesId,
                ClassId = association.ClassId ?? existing.ClassId,
                SecurityType = association.SecurityType ?? existing.SecurityType,
                Source = association.Source
            };
        }
    }

    private static string AssociationKey(EdgarTickerAssociation association)
        => string.Join(
            '|',
            association.Cik,
            association.Ticker,
            association.SeriesId ?? string.Empty,
            association.ClassId ?? string.Empty);

    private static IReadOnlyList<EdgarTickerAssociation> ParseFieldsDataAssociations(
        string? json,
        string source,
        string defaultSecurityType)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<EdgarTickerAssociation>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Array.Empty<EdgarTickerAssociation>();

            if (root.TryGetProperty("fields", out var fieldsNode) &&
                root.TryGetProperty("data", out var dataNode) &&
                fieldsNode.ValueKind == JsonValueKind.Array &&
                dataNode.ValueKind == JsonValueKind.Array)
            {
                var fields = fieldsNode.EnumerateArray()
                    .Select(e => e.GetString() ?? string.Empty)
                    .ToArray();

                var results = new List<EdgarTickerAssociation>();
                foreach (var row in dataNode.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array)
                        continue;

                    var values = row.EnumerateArray().ToArray();
                    var association = BuildAssociationFromRow(fields, values, source, defaultSecurityType);
                    if (association is not null)
                        results.Add(association);
                }

                return results;
            }

            var dictionaryResults = new List<EdgarTickerAssociation>();
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var obj = prop.Value;
                var cik = NormalizeCik(GetString(obj, "cik") ?? GetString(obj, "cik_str"));
                var ticker = NormalizeTicker(GetString(obj, "ticker"));
                if (cik.Length == 0 || ticker.Length == 0)
                    continue;

                dictionaryResults.Add(new EdgarTickerAssociation(
                    cik,
                    ticker,
                    GetString(obj, "name") ?? GetString(obj, "title"),
                    GetString(obj, "exchange"),
                    GetString(obj, "seriesId") ?? GetString(obj, "series"),
                    GetString(obj, "classId") ?? GetString(obj, "class"),
                    defaultSecurityType,
                    source));
            }

            return dictionaryResults;
        }
        catch (JsonException)
        {
            return Array.Empty<EdgarTickerAssociation>();
        }
    }

    private static EdgarTickerAssociation? BuildAssociationFromRow(
        IReadOnlyList<string> fields,
        IReadOnlyList<JsonElement> values,
        string source,
        string defaultSecurityType)
    {
        string? Get(params string[] aliases)
        {
            for (var i = 0; i < fields.Count && i < values.Count; i++)
            {
                if (aliases.Any(alias => string.Equals(fields[i], alias, StringComparison.OrdinalIgnoreCase)))
                    return values[i].GetScalarStringOrNull();
            }

            return null;
        }

        var cik = NormalizeCik(Get("cik", "cik_str"));
        var ticker = NormalizeTicker(Get("ticker", "symbol"));
        if (cik.Length == 0 || ticker.Length == 0)
            return null;

        return new EdgarTickerAssociation(
            Cik: cik,
            Ticker: ticker,
            Name: Get("name", "title"),
            Exchange: Get("exchange"),
            SeriesId: Get("seriesId", "series_id", "series"),
            ClassId: Get("classId", "class_id", "class"),
            SecurityType: Get("securityType", "security_type") ?? defaultSecurityType,
            Source: source);
    }

    private static IReadOnlyList<EdgarFormerName> ParseFormerNames(JsonElement root)
    {
        if (!root.TryGetProperty("formerNames", out var node) || node.ValueKind != JsonValueKind.Array)
            return Array.Empty<EdgarFormerName>();

        var results = new List<EdgarFormerName>();
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var name = GetString(item, "name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            results.Add(new EdgarFormerName(
                name,
                GetDateOnly(item, "from"),
                GetDateOnly(item, "to")));
        }

        return results;
    }

    private static IReadOnlyList<EdgarFilingSummary> ParseRecentFilings(JsonElement root, string cik, string sourceHash)
    {
        if (!root.TryGetProperty("filings", out var filings) ||
            filings.ValueKind != JsonValueKind.Object ||
            !filings.TryGetProperty("recent", out var recent))
            throw new InvalidDataException("Missing EDGAR recent filing population.");

        return DeduplicateFilings(ParseFilingArray(recent, cik, sourceHash, string.Format(SubmissionsBaseUrl, cik)));
    }

    private static IReadOnlyList<EdgarFilingSummary> ParseFilingArray(
        JsonElement recent, string cik, string sourceHash, string sourceLocation)
    {
        if (recent.ValueKind != JsonValueKind.Object ||
            !recent.TryGetProperty("accessionNumber", out var accessions) ||
            accessions.ValueKind != JsonValueKind.Array ||
            accessions.GetArrayLength() > MaxHistoricalRows)
            throw new InvalidDataException("Malformed or oversized EDGAR filing population.");

        var count = accessions.GetArrayLength();
        foreach (var property in recent.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() != count)
                throw new InvalidDataException($"Misaligned EDGAR filing column: {property.Name}.");
        }

        foreach (var required in new[] { "form", "filingDate" })
            if (!recent.TryGetProperty(required, out _))
                throw new InvalidDataException($"Missing EDGAR filing column: {required}.");

        string? Value(string name, int i)
            => recent.TryGetProperty(name, out var column) ? column[i].GetScalarStringOrNull() : null;

        var sizes = GetLongArray(recent, "size");
        var xbrlFlags = GetBoolArray(recent, "isXBRL");
        var inlineXbrlFlags = GetBoolArray(recent, "isInlineXBRL");
        var results = new List<EdgarFilingSummary>(count);
        for (var i = 0; i < count; i++)
        {
            var accession = Value("accessionNumber", i);
            var form = Value("form", i);
            var filed = ParseDateOnly(Value("filingDate", i));
            if (!EdgarIdentity.IsAccession(accession) || string.IsNullOrWhiteSpace(form) || filed is null)
                throw new InvalidDataException("Invalid required EDGAR filing identity, form or date.");

            var acceptance = Value("acceptanceDateTime", i);
            DateTimeOffset? accepted = null;
            if (!string.IsNullOrWhiteSpace(acceptance))
            {
                if ((!acceptance.EndsWith("Z", StringComparison.OrdinalIgnoreCase) &&
                     !(acceptance.Length >= 6 && acceptance[^6] is '+' or '-' && acceptance[^3] == ':')) ||
                    !DateTimeOffset.TryParse(acceptance, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    throw new InvalidDataException("EDGAR acceptance timestamp has no valid explicit offset.");
                accepted = parsed.ToUniversalTime();
            }

            var description = Value("primaryDocDescription", i);
            var items = Value("items", i);
            results.Add(new EdgarFilingSummary(
                Cik: cik,
                AccessionNumber: accession!,
                Form: form,
                FilingDate: filed,
                ReportDate: ParseDateOnly(Value("reportDate", i)),
                PrimaryDocument: Value("primaryDocument", i),
                PrimaryDocDescription: description,
                FileNumber: Value("fileNumber", i),
                FilmNumber: Value("filmNumber", i),
                Items: items,
                Size: At(sizes, i),
                IsXbrl: At(xbrlFlags, i),
                IsInlineXbrl: At(inlineXbrlFlags, i),
                SecurityDataTags: BuildSecurityDataTags(form, description, items))
            {
                AcceptedAtUtc = accepted,
                SourceSha256 = sourceHash,
                SourceLocation = sourceLocation
            });
        }

        return results;
    }

    private static IReadOnlyList<EdgarFilingSummary> DeduplicateFilings(IEnumerable<EdgarFilingSummary> rows)
    {
        var result = new Dictionary<string, EdgarFilingSummary>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!result.TryAdd(row.AccessionNumber, row))
            {
                var old = result[row.AccessionNumber];
                if ((old with { SecurityDataTags = Array.Empty<string>(), SourceSha256 = null, SourceLocation = null }) !=
                    (row with { SecurityDataTags = Array.Empty<string>(), SourceSha256 = null, SourceLocation = null }))
                    throw new InvalidDataException("Conflicting EDGAR accession records.");
            }
        }

        return result.Values.OrderByDescending(r => r.FilingDate)
            .ThenBy(r => r.AccessionNumber, StringComparer.Ordinal).ToArray();
    }

    private async Task<IReadOnlyList<EdgarArchiveDocument>> FetchCandidateFilingDocumentsAsync(
        EdgarFilingSummary filing,
        CancellationToken ct)
    {
        var baseUrl = ArchiveFilingBaseUrl(filing);
        if (baseUrl is null)
            return Array.Empty<EdgarArchiveDocument>();

        var documents = new List<EdgarArchiveDocument>();
        if (!string.IsNullOrWhiteSpace(filing.PrimaryDocument))
        {
            documents.Add(new EdgarArchiveDocument(
                filing.PrimaryDocument,
                filing.PrimaryDocDescription,
                filing.Form,
                $"{baseUrl}/{Uri.EscapeDataString(filing.PrimaryDocument)}"));
        }

        var indexUrl = $"{baseUrl}/{AccessionWithoutDashes(filing.AccessionNumber)}-index.json";
        var indexJson = await FetchTextAsync(_archiveClient, indexUrl, ct).ConfigureAwait(false);
        foreach (var document in ParseArchiveIndex(indexJson, baseUrl))
        {
            if (documents.Any(d => string.Equals(d.Name, document.Name, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (IsCandidateArchiveDocument(filing, document))
                documents.Add(document);
        }

        return documents.Take(8).ToArray();
    }

    internal static IReadOnlyList<EdgarArchiveDocument> ParseArchiveIndex(string? json, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<EdgarArchiveDocument>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("directory", out var directory) ||
                !directory.TryGetProperty("item", out var items) ||
                items.ValueKind != JsonValueKind.Array)
                return Array.Empty<EdgarArchiveDocument>();

            var documents = new List<EdgarArchiveDocument>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var name = GetString(item, "name");
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                documents.Add(new EdgarArchiveDocument(
                    name,
                    GetString(item, "description"),
                    GetString(item, "type"),
                    $"{baseUrl}/{Uri.EscapeDataString(name)}"));
            }

            return documents;
        }
        catch (JsonException)
        {
            return Array.Empty<EdgarArchiveDocument>();
        }
    }

    private static bool IsCandidateArchiveDocument(
        EdgarFilingSummary filing,
        EdgarArchiveDocument document)
    {
        var name = document.Name;
        if (!name.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IsFundHoldingCandidate(filing, document) || IsDebtCandidate(filing, document))
            return true;

        return ContainsAny(
            $"{document.Name} {document.Description} {document.Type}",
            ["prospectus", "supplement", "indenture", "note", "debenture", "n-port", "nport", "13f"]);
    }

    private static bool IsSecurityDataCandidate(EdgarFilingSummary filing)
        => filing.SecurityDataTags.Count > 0 ||
           IsDebtRegistrationForm(filing.Form) ||
           IsFundHoldingForm(filing.Form);

    private static bool IsDebtCandidate(EdgarFilingSummary filing, EdgarArchiveDocument document)
        => IsDebtRegistrationForm(filing.Form) ||
           ContainsAny(
               $"{document.Name} {document.Description} {document.Type} {filing.PrimaryDocDescription}",
               ["424b", "prospectus", "supplement", "indenture", "note", "debenture", "bond"]);

    private static bool IsFundHoldingCandidate(EdgarFilingSummary filing, EdgarArchiveDocument document)
        => IsFundHoldingForm(filing.Form) ||
           ContainsAny(
               $"{document.Name} {document.Description} {document.Type} {filing.PrimaryDocDescription}",
               ["n-port", "nport", "13f", "information table", "infotable"]);

    private static bool IsDebtRegistrationForm(string form)
        => form.StartsWith("424B", StringComparison.OrdinalIgnoreCase) ||
           form.Equals("FWP", StringComparison.OrdinalIgnoreCase) ||
           form.StartsWith("S-3", StringComparison.OrdinalIgnoreCase) ||
           form.StartsWith("F-3", StringComparison.OrdinalIgnoreCase) ||
           form.StartsWith("S-1", StringComparison.OrdinalIgnoreCase) ||
           form.StartsWith("F-1", StringComparison.OrdinalIgnoreCase) ||
           form.Equals("8-K", StringComparison.OrdinalIgnoreCase);

    private static bool IsFundHoldingForm(string form)
        => form.StartsWith("NPORT", StringComparison.OrdinalIgnoreCase) ||
           form.StartsWith("N-PORT", StringComparison.OrdinalIgnoreCase) ||
           form.StartsWith("13F", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> BuildSecurityDataTags(
        string form,
        string? primaryDocDescription,
        string? items)
    {
        var tags = new List<string>();
        if (IsDebtRegistrationForm(form) ||
            ContainsAny($"{primaryDocDescription} {items}", ["prospectus", "indenture", "note", "debt", "bond"]))
            tags.Add("debt-offering");

        if (IsFundHoldingForm(form))
            tags.Add("fund-holdings");

        if (form.StartsWith("S-", StringComparison.OrdinalIgnoreCase) ||
            form.StartsWith("F-", StringComparison.OrdinalIgnoreCase))
            tags.Add("registration");

        return tags.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool ContainsAny(string? value, IReadOnlyList<string> needles)
        => !string.IsNullOrWhiteSpace(value) &&
           needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private static string? ArchiveFilingBaseUrl(EdgarFilingSummary filing)
    {
        var cikPath = filing.Cik.TrimStart('0');
        var accession = AccessionWithoutDashes(filing.AccessionNumber);
        if (string.IsNullOrWhiteSpace(cikPath) || string.IsNullOrWhiteSpace(accession))
            return null;

        return $"https://www.sec.gov/Archives/edgar/data/{cikPath}/{accession}";
    }

    private static string AccessionWithoutDashes(string accessionNumber)
        => accessionNumber.Replace("-", string.Empty, StringComparison.Ordinal);

    private static string? At(IReadOnlyList<string> values, int index)
        => index >= 0 && index < values.Count ? values[index] : null;

    private static long? At(IReadOnlyList<long?> values, int index)
        => index >= 0 && index < values.Count ? values[index] : null;

    private static bool? At(IReadOnlyList<bool?> values, int index)
        => index >= 0 && index < values.Count ? values[index] : null;

    private static EdgarAddress? ParseAddress(JsonElement root, string addressKind)
    {
        if (!root.TryGetProperty("addresses", out var addresses) ||
            addresses.ValueKind != JsonValueKind.Object ||
            !addresses.TryGetPropertyIgnoreCase(addressKind, out var address) ||
            address.ValueKind != JsonValueKind.Object)
            return null;

        var parsed = new EdgarAddress(
            Street1: GetString(address, "street1"),
            Street2: GetString(address, "street2"),
            City: GetString(address, "city"),
            StateOrCountry: GetString(address, "stateOrCountry"),
            StateOrCountryDescription: GetString(address, "stateOrCountryDescription"),
            ZipCode: GetString(address, "zipCode"));

        return parsed.Street1 is null &&
               parsed.Street2 is null &&
               parsed.City is null &&
               parsed.StateOrCountry is null &&
               parsed.StateOrCountryDescription is null &&
               parsed.ZipCode is null
            ? null
            : parsed;
    }

    private static EdgarXbrlFact? PickFact(
        IReadOnlyList<EdgarXbrlFact> facts,
        IReadOnlyList<string> concepts)
        => PickAnyFact(facts, concepts, numericOnly: true);

    private static EdgarXbrlFact? PickAnyFact(
        IReadOnlyList<EdgarXbrlFact> facts,
        IReadOnlyList<string> concepts)
        => PickAnyFact(facts, concepts, numericOnly: false);

    private static EdgarXbrlFact? PickAnyFact(
        IReadOnlyList<EdgarXbrlFact> facts,
        IReadOnlyList<string> concepts,
        bool numericOnly)
        => concepts
            .SelectMany((concept, priority) => facts
                .Where(f => string.Equals(f.Concept, concept, StringComparison.OrdinalIgnoreCase))
                .Select(f => (Fact: f, Priority: priority)))
            .Where(item => !numericOnly || item.Fact.NumericValue.HasValue)
            .OrderBy(item => item.Priority)
            .ThenByDescending(item => item.Fact.FiledDate ?? DateOnly.MinValue)
            .ThenByDescending(item => item.Fact.EndDate ?? DateOnly.MinValue)
            .ThenByDescending(item => item.Fact.FiscalYear ?? 0)
            .Select(item => item.Fact)
            .FirstOrDefault();

    private static IReadOnlyList<string> GetStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetPropertyIgnoreCase(propertyName, out var node))
            return Array.Empty<string>();

        if (node.ValueKind == JsonValueKind.String)
        {
            var single = node.GetString();
            return string.IsNullOrWhiteSpace(single) ? Array.Empty<string>() : new[] { single };
        }

        if (node.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        var values = new List<string>();
        foreach (var item in node.EnumerateArray())
        {
            var value = item.GetScalarStringOrNull();
            if (!string.IsNullOrWhiteSpace(value))
                values.Add(value);
        }

        return values;
    }

    private static IReadOnlyList<long?> GetLongArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetPropertyIgnoreCase(propertyName, out var node) || node.ValueKind != JsonValueKind.Array)
            return Array.Empty<long?>();

        var values = new List<long?>();
        foreach (var item in node.EnumerateArray())
        {
            values.Add(item.GetInt64OrNull());
        }

        return values;
    }

    private static IReadOnlyList<bool?> GetBoolArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetPropertyIgnoreCase(propertyName, out var node) || node.ValueKind != JsonValueKind.Array)
            return Array.Empty<bool?>();

        var values = new List<bool?>();
        foreach (var item in node.EnumerateArray())
        {
            values.Add(item.GetBoolOrNull());
        }

        return values;
    }

    // EDGAR documents vary property casing between files, so all scalar lookups route through
    // the shared case-insensitive helpers in JsonElementExtensions.

    private static string? GetString(JsonElement root, string propertyName)
        => root.TryGetPropertyIgnoreCase(propertyName, out var node) ? node.GetScalarStringOrNull() : null;

    private static int? GetInt(JsonElement root, string propertyName)
        => root.TryGetPropertyIgnoreCase(propertyName, out var node) ? node.GetInt32OrNull() : null;

    private static bool? GetBool(JsonElement root, string propertyName)
        => root.TryGetPropertyIgnoreCase(propertyName, out var node) ? node.GetBoolOrNull() : null;

    private static decimal? GetDecimal(JsonElement root, string propertyName)
        => root.TryGetPropertyIgnoreCase(propertyName, out var node) ? node.GetDecimalOrNull() : null;

    private static DateOnly? GetDateOnly(JsonElement root, string propertyName)
    {
        var value = GetString(root, propertyName);
        return ParseDateOnly(value);
    }

    private static DateOnly? ParseDateOnly(string? value)
        => ProviderDateParsing.ParseProviderDateOrNull(value);

    private static string? GetRawScalar(JsonElement root, string propertyName)
    {
        if (!root.TryGetPropertyIgnoreCase(propertyName, out var node) ||
            node.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        return node.GetRawText().Trim('"');
    }

    private static string NormalizeTicker(string? ticker)
        => string.IsNullOrWhiteSpace(ticker) ? string.Empty : ticker.Trim().ToUpperInvariant();

    private static bool IsDirectory(ZipArchiveEntry entry)
        => string.IsNullOrEmpty(entry.Name);

    private static string ExtractCikFromEntryName(string entryName)
    {
        var fileName = Path.GetFileNameWithoutExtension(entryName);
        return fileName.StartsWith("CIK", StringComparison.OrdinalIgnoreCase) && fileName.Length == 13
            ? NormalizeCik(fileName[3..])
            : string.Empty;
    }

    internal sealed record EdgarArchiveDocument(
        string Name,
        string? Description,
        string? Type,
        string Url);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _rateLimiter.Dispose();

        if (_ownsWebClient)
            _webClient.Dispose();
        if (_ownsDataClient)
            _dataClient.Dispose();
        if (_ownsArchiveClient)
            _archiveClient.Dispose();
    }
}
