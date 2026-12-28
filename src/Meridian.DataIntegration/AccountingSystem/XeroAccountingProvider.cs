using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Meridian.Contracts.AccountingSystem;
using Meridian.DataIntegration.Credentials;
using Meridian.ProviderSdk.AccountingSystem;
using static Meridian.DataIntegration.AccountingSystem.AccountingProviderJson;

namespace Meridian.DataIntegration.AccountingSystem;

/// <summary>Imports read-only Xero accounting evidence and validates controlled exports using stored provider credentials.</summary>
public sealed class XeroAccountingProvider(IProviderCredentialStore store, HttpClient client)
    : CredentialedAccountingProvider(store, client), IConnectionBoundAccountingProvider
{
    public IAccountingSystemConnectionVerifier BindCredentials(IProviderCredentialStore credentialStore)
        => new XeroAccountingProvider(credentialStore, Client);

    public const string Id = "xero";
    public override string ProviderId => Id;
    public override string DisplayName => "Xero";
    public override AccountingSystemProviderCapabilities Capabilities { get; } = new(true, true, true, false,
        ["XeroAccount", "XeroJournal", "XeroTrialBalance"], RequiresCredentials: true)
    { JournalPopulationSource = "xero:journals:v1" };
    protected override string CompanyField => "TenantId";
    protected override string[] ExportControls => ["tracking-category-options", "contact-mapping", "tax-rate-mapping", "bank-account-scope"];
    protected override string ConnectionScope(ProviderCredentialReadResult connection)
        => $"xero:tenant:{Tenant(connection)}";
    protected override Uri TokenEndpoint(ProviderCredentialReadResult connection) => new("https://identity.xero.com/connect/token");

    private static string Tenant(ProviderCredentialReadResult connection)
        => Guid.TryParse(Field(connection, "TenantId"), out var id) && id != Guid.Empty ? id.ToString("D")
            : throw new InvalidOperationException("A valid Xero tenant ID is required.");

    private async Task<JsonDocument> GetAsync(ProviderCredentialReadResult connection, string token, string path, CancellationToken ct)
    {
        for (var retry = 0; ; retry++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.xero.com/api.xro/2.0/{path}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("xero-tenant-id", Tenant(connection));
            using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && retry < 3)
            {
                var hint = response.Headers.RetryAfter;
                var delay = hint?.Delta ?? hint?.Date - DateTimeOffset.UtcNow;
                // Retry the same read/cursor after minute limits, but bound exhausted/daily limits.
                if (delay.HasValue && delay.Value <= TimeSpan.FromMinutes(2))
                {
                    response.Dispose();
                    await Task.Delay(delay.Value > TimeSpan.Zero ? delay.Value : TimeSpan.Zero, ct).ConfigureAwait(false);
                    continue;
                }
            }
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Provider request returned HTTP {(int)response.StatusCode}.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            try
            {
                ValidateResponse(document.RootElement);
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
    }

    private static void ValidateResponse(JsonElement root)
    {
        if (root.TryGetProperty("Status", out _) && Text(root, "Status") != "OK" ||
            root.TryGetProperty("Warnings", out var warnings) &&
                (warnings.ValueKind != JsonValueKind.Array || warnings.GetArrayLength() != 0) ||
            root.EnumerateObject().Any(p => p.Name.ToLowerInvariant() is "truncated" or "istruncated" or "hasmoredata" or "hasmore"
                && (!bool.TryParse(p.Value.ToString(), out var more) || more)))
            throw new InvalidOperationException("Xero returned an incomplete response.");
    }

    private async Task<(string Currency, int YearEndMonth, int YearEndDay)> OrganisationAsync(ProviderCredentialReadResult connection, string token, CancellationToken ct)
    {
        using var document = await GetAsync(connection, token, "Organisation", ct).ConfigureAwait(false);
        var organisations = Rows(document.RootElement, "Organisations");
        if (organisations.Length != 1 || !string.Equals(RequiredText(organisations[0], "OrganisationID"), Tenant(connection), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Xero returned a different organisation.");
        var month = int.Parse(RequiredText(organisations[0], "FinancialYearEndMonth"), CultureInfo.InvariantCulture);
        var day = int.Parse(RequiredText(organisations[0], "FinancialYearEndDay"), CultureInfo.InvariantCulture);
        _ = new DateOnly(2000, month, day);
        return (RequiredText(organisations[0], "BaseCurrency"), month, day);
    }

    protected override async Task VerifyScopeAsync(ProviderCredentialReadResult connection, string token, CancellationToken ct)
        => _ = await OrganisationAsync(connection, token, ct).ConfigureAwait(false);

    protected override async Task<AccountingSystemImportDetailDto> ReadAsync(ProviderCredentialReadResult connection,
        string token, AccountingSystemImportRequestDto request, CancellationToken ct)
    {
        var (currency, yearEndMonth, yearEndDay) = await OrganisationAsync(connection, token, ct).ConfigureAwait(false);
        var asOf = request.PeriodEnd!.Value;
        DateOnly YearEnd(int year) => new(year, yearEndMonth, Math.Min(yearEndDay, DateTime.DaysInMonth(year, yearEndMonth)));
        var incomeStart = (asOf <= YearEnd(asOf.Year) ? YearEnd(asOf.Year - 1) : YearEnd(asOf.Year)).AddDays(1);
        var scope = ConnectionScope(connection);
        using var accountDocument = await GetAsync(connection, token, "Accounts", ct).ConfigureAwait(false);
        var accountRows = Rows(accountDocument.RootElement, "Accounts");
        var accounts = accountRows.Select(row => new AccountingSystemChartAccountDto(
            RequiredText(row, "AccountID"), string.IsNullOrWhiteSpace(Text(row, "Code")) ? $"xero-account:{RequiredText(row, "AccountID")}" : Text(row, "Code").Trim(), RequiredText(row, "Name"), RequiredText(row, "Type"),
            currency, RequiredText(row, "Status") == "ACTIVE", EvidenceRef: $"{scope}:account:{RequiredText(row, "AccountID")}")).ToArray();
        var accountLookup = accounts.ToDictionary(a => a.ExternalAccountId, StringComparer.OrdinalIgnoreCase);
        var incomeCodes = accounts.Where(a => a.AccountType.ToUpperInvariant() is "REVENUE" or "SALES" or "OTHERINCOME" or "EXPENSE" or "OVERHEADS" or "DIRECTCOSTS" or "DEPRECIATN" or "WAGESEXPENSE" or "SUPERANNUATIONEXPENSE")
            .Select(a => a.AccountCode).ToArray();
        var retainedIds = accountRows.Where(row => Text(row, "SystemAccount") == "RETAINEDEARNINGS")
            .Select(row => RequiredText(row, "AccountID")).ToArray();
        if (retainedIds.Length > 1 || (incomeCodes.Length > 0 && retainedIds.Length != 1) ||
            retainedIds.Any(id => !accountLookup[id].IsActive || accountLookup[id].AccountType != "EQUITY"))
            throw new InvalidOperationException("Xero income-statement reconciliation requires an unambiguous system retained-earnings account.");
        var journals = await JournalsAsync(connection, token, request, currency, accountLookup, ct).ConfigureAwait(false);
        using var report = await GetAsync(connection, token, $"Reports/TrialBalance?date={request.PeriodEnd:yyyy-MM-dd}&paymentsOnly=false", ct).ConfigureAwait(false);
        var balances = TrialBalance(report.RootElement, request.PeriodEnd!.Value, currency, scope, accountLookup);
        var detail = Detail(connection, request, accounts, journals, balances,
            "Xero Journals access requires accounting.journals.read and provider entitlement. Trial balance uses accrual YTD balances in organisation base currency.");
        return detail with
        {
            Summary = detail.Summary with
            {
                // These notices describe the supported scope. Invalid provider rows throw during ingestion.
                ReviewWarnings = [],
                JournalCoverage = AccountingSystemJournalCoverageDto.FromRead(Capabilities.JournalPopulationSource!,
                    detail.Summary.PeriodStart, detail.Summary.PeriodEnd, currency, detail.JournalEntries),
                TrialBalanceBasis = new(incomeStart, incomeCodes,
            retainedIds.Length == 1 ? accountLookup[retainedIds[0]].AccountCode : null)
            }
        };
    }

    private static IReadOnlyDictionary<string, string>? TrackingDimensions(JsonElement line)
    {
        if (!line.TryGetProperty("TrackingCategories", out var tracking) || tracking.ValueKind == JsonValueKind.Null)
            return null;
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in Rows(line, "TrackingCategories"))
        {
            var key = RequiredText(item, "TrackingCategoryID").Trim().ToLowerInvariant();
            var option = Text(item, "TrackingOptionID");
            if (string.IsNullOrWhiteSpace(option))
                option = RequiredText(item, "Option");
            if (!values.TryAdd("tracking:" + key, option.Trim()))
                throw new InvalidOperationException("A Xero journal line repeats a tracking category.");
        }
        return values.Count == 0 ? null : values;
    }

    private async Task<IReadOnlyList<AccountingSystemJournalEntryDto>> JournalsAsync(ProviderCredentialReadResult connection,
        string token, AccountingSystemImportRequestDto request, string currency,
        IReadOnlyDictionary<string, AccountingSystemChartAccountDto> accounts, CancellationToken ct)
    {
        var result = new List<AccountingSystemJournalEntryDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long offset = 0;
        // Journal dates need not follow journal numbers (backdated entries); scan every page.
        for (var page = 0; page < 1000; page++)
        {
            using var document = await GetAsync(connection, token, $"Journals?offset={offset}&paymentsOnly=false", ct).ConfigureAwait(false);
            var rows = Rows(document.RootElement, "Journals");
            if (rows.Length == 0)
                return result;
            var nextOffset = offset;
            foreach (var row in rows)
            {
                var id = RequiredText(row, "JournalID");
                if (!seen.Add(id) || !long.TryParse(RequiredText(row, "JournalNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= nextOffset)
                    throw new InvalidOperationException("Xero journal pagination repeated or regressed.");
                nextOffset = number;
                var date = Date(RequiredText(row, "JournalDate"));
                if (date < request.PeriodStart || date > request.PeriodEnd)
                    continue;
                var evidence = $"{ConnectionScope(connection)}:journal:{id}";
                var lines = Rows(row, "JournalLines").Select(line =>
                {
                    var accountId = RequiredText(line, "AccountID");
                    if (!accounts.TryGetValue(accountId, out var account))
                        throw new InvalidOperationException("Xero journal references an unknown account.");
                    var amount = Amount(RequiredText(line, "NetAmount"));
                    var lineId = RequiredText(line, "JournalLineID");
                    return new AccountingSystemJournalLineDto(lineId, accountId, account.AccountCode, Text(line, "Description"),
                        Math.Max(amount, 0), Math.Max(-amount, 0), currency, $"{evidence}:line:{lineId}")
                    {
                        ProviderDimensions = TrackingDimensions(line)
                    };
                }).ToArray();
                if (lines.Length == 0 || lines.Select(l => l.ExternalLineId).Distinct().Count() != lines.Length)
                    throw new InvalidOperationException("Xero journal lines are missing or duplicated.");
                result.Add(new(id, date, Text(row, "Reference"), currency, lines.Sum(l => l.Debit), lines.Sum(l => l.Credit), lines, evidence));
            }
            offset = nextOffset;
        }
        throw new InvalidOperationException("Xero pagination limit reached; incomplete evidence cannot be retained.");
    }

    private static IReadOnlyList<AccountingSystemTrialBalanceLineDto> TrialBalance(JsonElement root, DateOnly asOf,
        string currency, string scope, IReadOnlyDictionary<string, AccountingSystemChartAccountDto> accounts)
    {
        var reports = Rows(root, "Reports");
        if (reports.Length != 1 || RequiredText(reports[0], "ReportType") != "TrialBalance")
            throw new InvalidOperationException("Xero trial balance report is missing.");
        var report = reports[0];
        ValidateResponse(report);
        if (report.TryGetProperty("Currency", out _) && Text(report, "Currency") != currency ||
            report.TryGetProperty("ReportBasis", out _) && !string.Equals(Text(report, "ReportBasis"), "Accrual", StringComparison.OrdinalIgnoreCase) ||
            report.TryGetProperty("AsOfDate", out _) && Date(RequiredText(report, "AsOfDate")) != asOf ||
            report.TryGetProperty("PaymentsOnly", out _) && (!bool.TryParse(Text(report, "PaymentsOnly"), out var cash) || cash))
            throw new InvalidOperationException("Xero returned a different trial balance scope.");
        // ReportDate is the generation date. Xero's as-at date is the last report title.
        if (report.TryGetProperty("ReportTitles", out _))
        {
            var title = Rows(report, "ReportTitles").Last().GetString()?.Trim();
            if (title is null || !(title.StartsWith("As at ", StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith("As of ", StringComparison.OrdinalIgnoreCase)) ||
                !DateOnly.TryParseExact(title[6..], ["d MMMM yyyy", "d MMM yyyy", "MMMM d, yyyy", "yyyy-MM-dd"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date != asOf)
                throw new InvalidOperationException("Xero returned an unverified trial balance date.");
        }
        var rows = Flatten(Rows(report, "Rows")).ToArray();
        var header = rows.Single(r => Text(r, "RowType") == "Header");
        var labels = Rows(header, "Cells").Select(c => Text(c, "Value")).ToArray();
        var debitIndex = Array.IndexOf(labels, "YTD Debit");
        var creditIndex = Array.IndexOf(labels, "YTD Credit");
        if (debitIndex <= 0 || creditIndex <= 0 || Array.LastIndexOf(labels, "YTD Debit") != debitIndex ||
            Array.LastIndexOf(labels, "YTD Credit") != creditIndex)
            throw new InvalidOperationException("Xero trial balance YTD columns are missing or ambiguous.");
        var result = new List<AccountingSystemTrialBalanceLineDto>();
        (decimal Debit, decimal Credit)? total = null;
        foreach (var row in rows)
        {
            var type = RequiredText(row, "RowType");
            if (type is "Header" or "Section")
                continue;
            var cells = Rows(row, "Cells");
            if (cells.Length != labels.Length || type is not ("Row" or "SummaryRow"))
                throw new InvalidOperationException("Xero trial balance columns are incomplete.");
            decimal ReadAmount(int index)
                => cells[index].TryGetProperty("Value", out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                    ? Amount(value.ToString(), true) : throw new InvalidOperationException("Xero omitted an amount.");
            var debit = ReadAmount(debitIndex);
            var credit = ReadAmount(creditIndex);
            if (type == "SummaryRow")
            {
                if (total.HasValue || !string.Equals(Text(cells[0], "Value").Trim(), "Total", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Xero returned ambiguous trial balance totals.");
                total = (debit, credit);
                continue;
            }
            var accountId = Rows(cells[0], "Attributes").Where(a => Text(a, "Id") == "account")
                .Select(a => RequiredText(a, "Value")).Single();
            if (!accounts.TryGetValue(accountId, out var account))
                throw new InvalidOperationException("Xero trial balance references an unknown account.");
            result.Add(new(accountId, account.AccountCode, account.DisplayName, account.AccountType,
                debit, credit, currency, asOf, $"{scope}:trial-balance:{asOf:yyyy-MM-dd}:{accountId}"));
        }
        if (total.HasValue && total != (result.Sum(row => row.Debit), result.Sum(row => row.Credit)))
            throw new InvalidOperationException("Xero trial balance totals disagree with the provided accounts.");
        return result;
    }

    private static IEnumerable<JsonElement> Flatten(IEnumerable<JsonElement> rows)
    {
        foreach (var row in rows)
        {
            yield return row;
            if (Text(row, "RowType") == "Section")
            {
                if (row.TryGetProperty("Cells", out _))
                    throw new InvalidOperationException("Xero returned a hybrid section and detail row.");
                foreach (var child in Flatten(Rows(row, "Rows")))
                    yield return child;
            }
            else if (row.TryGetProperty("Rows", out _))
                throw new InvalidOperationException("Only a Xero section can contain child rows.");
        }
    }
}
