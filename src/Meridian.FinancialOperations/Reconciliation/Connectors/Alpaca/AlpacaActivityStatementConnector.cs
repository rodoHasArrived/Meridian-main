using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Sdk;

namespace Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;

/// <summary>
/// Alpaca account statement connector. Fetches activity (fills + cash transactions +
/// dividend corporate actions) and portfolio state (positions + cash balance) through the
/// registered Alpaca brokerage gateway, retains the combined snapshot as a JSON document,
/// and parses that document into canonical records — so scheduled fetches, ad-hoc fetches,
/// and re-imports of retained snapshots all share one parse path. Degrades to file-only
/// when no Alpaca gateway is registered in the host.
/// </summary>
public sealed partial class AlpacaActivityStatementConnector : IFetchingStatementConnector
{
    public const string ConnectorId = "alpaca-activity";
    private const string ProviderId = "alpaca";

    private readonly StatementMappingProfileCatalog _catalog;
    private readonly StatementIngressLimits _limits;
    private readonly JsonTypeInfo<AlpacaStatementSnapshot> _snapshotTypeInfo;
    private readonly int _jsonDepthCeiling;
    private readonly IBrokerageActivitySync? _activitySync;
    private readonly IBrokeragePortfolioSync? _portfolioSync;

    public AlpacaActivityStatementConnector(
        StatementMappingProfileCatalog catalog,
        IEnumerable<IBrokerageActivitySync> activitySyncs,
        IEnumerable<IBrokeragePortfolioSync> portfolioSyncs,
        StatementIngressLimits? limits = null)
    {
        _catalog = catalog;
        _limits = limits ?? StatementIngressLimits.Default;

        // Both the pre-scan reader and the deserializer must be built from the configured depth, not from
        // System.Text.Json's built-in 64-level default. Left at the default, a deployment that raises
        // MaxNestingDepth above 64 cannot actually raise it here: the reader throws before the scan's own
        // depth check can report STATEMENT_NESTING_TOO_DEEP, and the deserializer then fails at the same
        // ceiling and reports INVALID_SNAPSHOT instead. One past the bound, so the named diagnostic wins.
        //
        // Saturating, for the reason CsvStatementConnector saturates its line allowance: int.MaxValue is
        // the natural value for a deployment that wants this ceiling effectively off, and + 1 wraps it to
        // int.MinValue. Both JsonSerializerOptions.MaxDepth and JsonReaderOptions.MaxDepth reject a
        // negative, so the wrap threw out of this constructor - such a deployment could not compose the
        // connector at all, let alone parse with it. A bound configured to permit everything must permit
        // everything rather than fail closed on arithmetic.
        //
        // Computed once and shared with the pre-scan reader rather than written out at both sites: the
        // reader and the deserializer disagreeing about the ceiling is precisely the divergence that
        // building both from the configured depth exists to prevent.
        _jsonDepthCeiling = _limits.MaxNestingDepth == int.MaxValue
            ? int.MaxValue
            : _limits.MaxNestingDepth + 1;

        // Copied from the source-generated context's options so the generated resolver is preserved.
        var snapshotOptions = new JsonSerializerOptions(AlpacaStatementSnapshotJsonContext.Default.Options)
        {
            MaxDepth = _jsonDepthCeiling
        };
        // An imported file may omit a numeric member without supplying a gap flag. Require
        // explicit headline amounts here so a missing JSON property cannot become a reported zero.
        snapshotOptions.TypeInfoResolver = AlpacaStatementSnapshotJsonContext.Default.WithAddedModifier(static typeInfo =>
        {
            AlpacaMaterializationBudget.Attach(typeInfo);
            if (typeInfo.Type != typeof(BrokerageBalanceSnapshotDto) && typeInfo.Type != typeof(BrokerageAccountSnapshotDto))
                return;
            foreach (var property in typeInfo.Properties)
            {
                if (property.Name is "cash" or "equity" or "buyingPower" or "currency")
                    property.IsRequired = true;
            }
        });
        _snapshotTypeInfo = (JsonTypeInfo<AlpacaStatementSnapshot>)snapshotOptions.GetTypeInfo(
            typeof(AlpacaStatementSnapshot));
        _activitySync = activitySyncs.FirstOrDefault(static sync =>
            string.Equals(sync.ProviderId, ProviderId, StringComparison.OrdinalIgnoreCase));
        _portfolioSync = portfolioSyncs.FirstOrDefault(static sync =>
            string.Equals(sync.ProviderId, ProviderId, StringComparison.OrdinalIgnoreCase));
        Descriptor = new StatementConnectorDescriptor(
            ConnectorId,
            "Alpaca account activity",
            [".json"],
            SupportsFileImport: true,
            SupportsRemoteFetch: _activitySync is not null || _portfolioSync is not null,
            RequiresMappingProfile: false,
            DefaultProfileId: StatementBuiltInProfiles.AlpacaActivityV1ProfileId);
    }

    public StatementConnectorDescriptor Descriptor { get; }

    public StatementDocumentMatch Match(StatementSourceDocument document) =>
        CanHandle(document) ? StatementDocumentMatch.Structure : StatementDocumentMatch.None;

    public bool CanHandle(StatementSourceDocument document)
    {
        // Only a root provider identifier is evidence. Notes or nested activity
        // rows can mention other providers. The full parser still enforces all limits.
        var prefix = document.Content.Span;
        var reader = new Utf8JsonReader(prefix[..Math.Min(4096, prefix.Length)], isFinalBlock: false, state: default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;
            while (reader.Read())
            {
                if (IsProviderProperty(ref reader))
                    return reader.Read() && reader.TokenType == JsonTokenType.String
                        && string.Equals(reader.GetString(), ProviderId, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // An incomplete or malformed UTF-8 discriminator provides no evidence.
            return false;
        }
        return false;
    }

    private static bool IsProviderProperty(ref Utf8JsonReader reader)
    {
        // Each of the ten characters can be encoded as a six-byte JSON escape.
        if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName || reader.ValueSpan.Length > 60)
            return false;
        Span<char> name = stackalloc char[60];
        var count = reader.CopyString(name);
        return name[..count].Equals("providerId", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<StatementSourceDocument> FetchAsync(StatementFetchRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExternalAccountId);
        if (request.Since.HasValue
            && request.UntilExclusive.HasValue
            && request.UntilExclusive.Value <= request.Since.Value)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.UntilExclusive),
                request.UntilExclusive,
                "The exclusive statement upper bound must be later than the lower bound.");
        }

        if (request.UntilExclusive.HasValue
            && request.Datasets.HasFlag(StatementFetchDatasets.Positions)
            && _portfolioSync is not null)
        {
            throw new NotSupportedException(
                "Alpaca cannot produce a historical portfolio snapshot at an exact statement-period end. Request bounded activity only.");
        }

        if (_activitySync is null && _portfolioSync is null)
        {
            throw new NotSupportedException("No Alpaca brokerage gateway is registered; remote fetch is unavailable.");
        }

        BrokerageActivitySnapshotDto? activity = null;
        if (request.Datasets.HasFlag(StatementFetchDatasets.Activity) && _activitySync is not null)
        {
            activity = request.UntilExclusive.HasValue
                ? await _activitySync
                    .GetActivitySnapshotAsync(
                        request.ExternalAccountId,
                        request.Since,
                        request.UntilExclusive,
                        ct)
                    .ConfigureAwait(false)
                : await _activitySync
                    .GetActivitySnapshotAsync(request.ExternalAccountId, request.Since, ct)
                    .ConfigureAwait(false);
            EnsureMatchingAccount(request.ExternalAccountId, activity.AccountId, "activity");
        }

        BrokeragePortfolioSnapshotDto? portfolio = null;
        if (request.Datasets.HasFlag(StatementFetchDatasets.Positions) && _portfolioSync is not null)
        {
            portfolio = await _portfolioSync.GetPortfolioSnapshotAsync(request.ExternalAccountId, ct).ConfigureAwait(false);
            EnsureMatchingAccount(request.ExternalAccountId, portfolio.Account.AccountId, "portfolio");
        }

        var retrievedAt = activity?.RetrievedAt ?? portfolio?.RetrievedAt ?? DateTimeOffset.UtcNow;
        var snapshot = new AlpacaStatementSnapshot(ProviderId, request.ExternalAccountId, retrievedAt, activity, portfolio);
        var json = JsonSerializer.Serialize(snapshot, AlpacaStatementSnapshotJsonContext.Default.AlpacaStatementSnapshot);
        var fileName = string.Create(
            CultureInfo.InvariantCulture,
            $"alpaca-activity-{SanitizeAccountForFileName(request.ExternalAccountId)}-{retrievedAt:yyyyMMddHHmmss}.json");
        return new StatementSourceDocument(
            fileName,
            Encoding.UTF8.GetBytes(json),
            request.MappingProfileId,
            request.ExternalAccountId);
    }

    public Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default)
    {
        var issues = new List<StatementParseIssue>();

        // Refuse before deserializing, as every other statement connector does. This one carried no
        // ingress limits at all: the Deserialize below builds the whole snapshot object graph from a
        // caller-supplied document, so a direct in-process caller - one that never passes through
        // StatementImportService, which does check the cap - could size the parse itself.
        if (document.Content.Length > _limits.MaxDocumentBytes)
        {
            issues.Add(_limits.DocumentTooLarge(document.Content.Length));
            return Task.FromResult(EmptyResult(document.MappingProfileId, issues));
        }

        // The byte cap bounds the document, not the object graph built from it.
        var scanRefusal = ScanForBoundBreach(document.Content.Span);
        if (scanRefusal is not null)
        {
            issues.Add(scanRefusal);
            return Task.FromResult(EmptyResult(document.MappingProfileId, issues));
        }

        AlpacaStatementSnapshot? snapshot = null;
        try
        {
            snapshot = new AlpacaMaterializationBudget(_limits.MaxDocumentEntries)
                .Deserialize(document.Content.Span, _snapshotTypeInfo);
        }
        catch (AlpacaMaterializationBudget.ExceededException)
        {
            issues.Add(_limits.TooManyEntries());
            return Task.FromResult(EmptyResult(document.MappingProfileId, issues));
        }
        catch (JsonException ex)
        {
            issues.Add(StatementParseIssue.Error("INVALID_SNAPSHOT", $"The file is not a valid Alpaca statement snapshot: {ex.Message}"));
        }

        // JSON null can stand where the contract requires an object; mapping would dereference it.
        if (snapshot is { Portfolio: { Account: null } }
            || HasNull(snapshot?.Activity?.Activities) || HasNull(snapshot?.Activity?.Fills)
            || HasNull(snapshot?.Activity?.CashTransactions) || HasNull(snapshot?.Activity?.CorporateActions)
            || HasNull(snapshot?.Portfolio?.Positions) || HasNull(snapshot?.Portfolio?.TaxLots)
            || HasNull(snapshot?.Portfolio?.BorrowPositions)
            || HasNull(snapshot?.Activity?.CashTransactions?.Select(static row => row.TransactionType))
            || HasNull(snapshot?.Activity?.CorporateActions?.Select(static row => row.EventType)))
        {
            snapshot = null;
        }

        if (snapshot is null)
        {
            if (issues.Count == 0)
            {
                issues.Add(StatementParseIssue.Error("INVALID_SNAPSHOT", "The file is not a valid Alpaca statement snapshot."));
            }

            return Task.FromResult(EmptyResult(document.MappingProfileId, issues));
        }

        if (!string.Equals(snapshot.ProviderId, ProviderId, StringComparison.OrdinalIgnoreCase)
            || snapshot.Activity is { ProviderId: { Length: > 0 } activityProvider }
                && !string.Equals(activityProvider, ProviderId, StringComparison.OrdinalIgnoreCase)
            || snapshot.Portfolio?.Account.ProviderId is { Length: > 0 } portfolioProvider
                && !string.Equals(portfolioProvider, ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(StatementParseIssue.Error("ALPACA_PROVIDER_MISMATCH",
                "The statement snapshot must identify Alpaca as its provider."));
            return Task.FromResult(EmptyResult(document.MappingProfileId, issues));
        }

        var expectedAccount = document.ExternalAccountId?.Trim();
        var snapshotAccount = snapshot.AccountId?.Trim();
        var activityAccount = snapshot.Activity?.AccountId?.Trim();
        var portfolioAccount = snapshot.Portfolio?.Account.AccountId?.Trim();
        if ((!string.IsNullOrWhiteSpace(expectedAccount)
             && !AccountsMatch(expectedAccount, snapshotAccount))
            || (!string.IsNullOrWhiteSpace(activityAccount)
                && !AccountsMatch(snapshotAccount, activityAccount))
            || (!string.IsNullOrWhiteSpace(portfolioAccount)
                && !AccountsMatch(snapshotAccount, portfolioAccount)))
        {
            issues.Add(StatementParseIssue.Error(
                "ACCOUNT_SCOPE_MISMATCH",
                "The Alpaca snapshot account does not match the requested external account."));
            return Task.FromResult(EmptyResult(document.MappingProfileId, issues));
        }

        // IsComplete is independent of the issue list and defaults to false, so an incomplete or older
        // snapshot that lists no issues is still not complete portfolio evidence.
        if (snapshot.Portfolio is { } portfolio
            && (!portfolio.IsComplete || portfolio.CompletenessIssues is { Count: > 0 }
                || portfolio.Balance is not { Gaps: BrokerageBalanceGaps.None, ReportedCash: not null }
                || portfolio.AccountSnapshot is { Gaps: not BrokerageBalanceGaps.None } or { ReportedCurrency: null }))
        {
            issues.Add(StatementParseIssue.Error(
                "INCOMPLETE_PORTFOLIO", "The Alpaca portfolio reports incomplete financial evidence; refresh it before importing."));
            return Task.FromResult(EmptyResult(document.MappingProfileId, issues));
        }

        return ParseSnapshotAsync(document, snapshot, issues, ct);
    }

    private static bool HasNull<T>(IEnumerable<T>? rows) where T : class => rows?.Any(static row => row is null) == true;

    private async Task<StatementParseResult> ParseSnapshotAsync(
        StatementSourceDocument document,
        AlpacaStatementSnapshot snapshot,
        List<StatementParseIssue> issues,
        CancellationToken ct)
    {
        var profileId = string.IsNullOrWhiteSpace(document.MappingProfileId)
            ? Descriptor.DefaultProfileId!
            : document.MappingProfileId.Trim();
        var profile = await CatalogProfileAsync(profileId, ct).ConfigureAwait(false);
        if (profile is null)
        {
            issues.Add(StatementParseIssue.Error("PROFILE_NOT_FOUND", $"Mapping profile '{profileId}' is not registered."));
            return EmptyResult(profileId, issues);
        }

        var account = string.IsNullOrWhiteSpace(snapshot.AccountId)
            ? document.ExternalAccountId ?? string.Empty
            : snapshot.AccountId;
        var accountCurrency = snapshot.Portfolio?.Account is { } portfolioAccount
            && AccountsMatch(account, portfolioAccount.AccountId?.Trim())
            && StatementCurrencyReading.Label(portfolioAccount.Currency, document.RetainedReplay) == "USD"
                ? "USD"
                : null;
        var activityCodeMap = StatementRecordMapper.BuildActivityCodeMap(profile);
        var reportedUnknownCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var records = new List<StatementCanonicalRecord>();
        var rowNumber = 0;

        var richActivities = snapshot.Activity?.Activities;

        // The five evidence collections are hoisted here rather than composed at the return, because they
        // count toward the same cap the canonical records do - StatementParseResult.TotalRetainedRows is
        // records plus all five - and a bound has to see everything it bounds. Deserialize has already
        // materialized them, so charging their real Count is charging what exists; nothing here predicts
        // what an input will produce.
        IReadOnlyList<BrokerageAccountSnapshotDto> accountSnapshots =
            snapshot.Portfolio?.AccountSnapshot is { } accountSnapshot ? [accountSnapshot] : [];
        IReadOnlyList<BrokerageActivityEventDto> activityEvents = richActivities ?? [];
        IReadOnlyList<BrokerageActivityCursorDto> activityCursors =
            snapshot.Activity?.Cursor is { } cursor ? [cursor] : [];
        IReadOnlyList<BrokerageTaxLotSnapshotDto> taxLots = snapshot.Portfolio?.TaxLots ?? [];
        IReadOnlyList<BrokerageBorrowPositionSnapshotDto> borrowPositions =
            snapshot.Portfolio?.BorrowPositions ?? [];

        // This connector had no record bound of its own. ScanForBoundBreach guards the token count and
        // nesting depth, and the byte cap guards the payload, but neither is MaxRecords: a snapshot with
        // a handful of rich activities sits far inside every one of those and still returns more retained
        // rows than the configured limit, and only StatementImportService refused it - after the whole
        // object graph was built, and not at all for a direct ParseAsync caller.
        //
        // The charge is taken on the append, never on a prediction of what the payload will yield. The
        // review suggestion was to count collection elements and their output multiplicity during the
        // pre-scan, and that cannot be made correct here: rich activities and fills are an either/or
        // branch, a corporate action with no Amount is skipped entirely, and each rich activity is
        // retained twice (once as a canonical record, once as an activity event). Any element count is
        // therefore an estimate, and an estimate in a refusal bound refuses valid documents - which is
        // how ten separate false refusals reached this branch already.
        var retained = accountSnapshots.Count
            + activityEvents.Count
            + activityCursors.Count
            + taxLots.Count
            + borrowPositions.Count;

        // One charge point for every canonical append. The alternative - a counter incremented at each of
        // the six call sites - only ever bounds the row kinds someone remembered to add it to, which is
        // the defect this same suite already corrected in IbFlexStatementConnector.
        bool TryRetain(StatementCanonicalRecord record)
        {
            records.Add(record);
            if (++retained > _limits.MaxRecords)
            {
                issues.Add(_limits.TooManyRecords());
                return false;
            }

            return true;
        }

        if (retained > _limits.MaxRecords)
        {
            issues.Add(_limits.TooManyRecords());
            return EmptyResult(profileId, issues);
        }

        if (richActivities is not null)
        {
            foreach (var activity in richActivities)
            {
                rowNumber++;
                if (activity.Subtype == BrokerageActivitySubtype.TradeFill
                    && (!activity.Quantity.HasValue || !activity.Price.HasValue))
                {
                    issues.Add(StatementParseIssue.Error("ALPACA_INVALID_AMOUNT",
                        "Trade fills require explicit quantity and price evidence."));
                    return EmptyResult(profileId, issues);
                }
                if (activity.Metadata?.TryGetValue("commission", out var commissionText) == true
                    && !decimal.TryParse(commissionText?.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out _))
                {
                    issues.Add(StatementParseIssue.Error("ALPACA_INVALID_AMOUNT",
                        "Supplied commission requires an invariant decimal without grouping separators."));
                    return EmptyResult(profileId, issues);
                }
                var multiplier = 1m;
                if (NeedsDerivedCash(activity)
                    && !TryResolveContractMultiplier(activity.Symbol, snapshot.Portfolio?.Positions, out multiplier))
                {
                    issues.Add(OptionMultiplierUnresolved(activity.Symbol, rowNumber));
                    return EmptyResult(profileId, issues);
                }

                if (!TryRetain(MapRichActivity(account, activity, accountCurrency, multiplier, document.RetainedReplay)))
                {
                    return EmptyResult(profileId, issues);
                }
            }
        }
        else
        {
            foreach (var fill in snapshot.Activity?.Fills ?? [])
            {
                rowNumber++;
                // Quantity and Price are non-nullable, so an omitted JSON property arrives as zero.
                // A fill always has a nonzero quantity and a positive price.
                if (fill.Quantity == 0m || fill.Price <= 0m)
                {
                    issues.Add(StatementParseIssue.Error("ALPACA_INVALID_AMOUNT",
                        "Trade fills require explicit quantity and price evidence."));
                    return EmptyResult(profileId, issues);
                }
                if (!TryResolveContractMultiplier(fill.Symbol, snapshot.Portfolio?.Positions, out var multiplier))
                {
                    issues.Add(OptionMultiplierUnresolved(fill.Symbol, rowNumber));
                    return EmptyResult(profileId, issues);
                }

                var signedQuantity = fill.Side == OrderSide.Sell ? -Math.Abs(fill.Quantity) : Math.Abs(fill.Quantity);
                if (!TryRetain(new StatementCanonicalRecord(
                    StatementRecordKind.Transaction,
                    account,
                    fill.Symbol,
                    signedQuantity,
                    fill.Price,
                    -signedQuantity * fill.Price * multiplier,
                    "trade",
                    DateOnly.FromDateTime(fill.FilledAt.UtcDateTime),
                    Currency: accountCurrency,
                    FeesCommission: fill.Commission,
                    ExternalTransactionId: fill.FillId,
                    ActivityCategory: BrokerageActivityCategory.Trade.ToString(),
                    ActivitySubtype: BrokerageActivitySubtype.TradeFill.ToString(),
                    OrderId: fill.OrderId)))
                {
                    return EmptyResult(profileId, issues);
                }
            }

            foreach (var cash in snapshot.Activity?.CashTransactions ?? [])
            {
                rowNumber++;
                var canonicalActivity = ResolveActivity(cash.TransactionType, activityCodeMap, profile, rowNumber, issues, reportedUnknownCodes);

                // Checked after ResolveActivity, which is what appends the warning: checking before it
                // would leave the last row's diagnostic uncounted, with no later iteration to catch it.
                if (issues.Count > _limits.MaxDiagnostics)
                {
                    issues.Add(_limits.TooManyDiagnostics());
                    return EmptyResult(document.MappingProfileId, issues);
                }
                if (!TryRetain(new StatementCanonicalRecord(
                    StatementRecordKindResolver.Resolve(canonicalActivity),
                    account,
                    cash.Symbol ?? string.Empty,
                    0m,
                    0m,
                    cash.Amount,
                    StatementRecordMapper.ToArtifactActivityType(StatementRecordKindResolver.Resolve(canonicalActivity)),
                    DateOnly.FromDateTime(cash.PostedAt.UtcDateTime),
                    Currency: StatementCurrencyReading.Label(cash.Currency, document.RetainedReplay),
                    ExternalTransactionId: cash.TransactionId,
                    ProviderActivityCode: cash.TransactionType,
                    Description: cash.Description)))
                {
                    return EmptyResult(profileId, issues);
                }
            }

            foreach (var corporateAction in snapshot.Activity?.CorporateActions ?? [])
            {
                if (corporateAction.Amount is not { } amount)
                {
                    continue;
                }

                rowNumber++;
                var canonicalActivity = ResolveActivity(corporateAction.EventType, activityCodeMap, profile, rowNumber, issues, reportedUnknownCodes);

                // Checked after ResolveActivity, which is what appends the warning: checking before it
                // would leave the last row's diagnostic uncounted, with no later iteration to catch it.
                if (issues.Count > _limits.MaxDiagnostics)
                {
                    issues.Add(_limits.TooManyDiagnostics());
                    return EmptyResult(document.MappingProfileId, issues);
                }
                var kind = StatementRecordKindResolver.Resolve(canonicalActivity);
                if (!TryRetain(new StatementCanonicalRecord(
                    kind,
                    account,
                    corporateAction.Symbol ?? string.Empty,
                    corporateAction.Quantity ?? 0m,
                    0m,
                    amount,
                    StatementRecordMapper.ToArtifactActivityType(kind),
                    corporateAction.EffectiveDate ?? corporateAction.ExDate ?? DateOnly.FromDateTime(snapshot.RetrievedAt.UtcDateTime),
                    Currency: StatementCurrencyReading.Label(corporateAction.Currency, document.RetainedReplay),
                    ExternalTransactionId: corporateAction.EventId,
                    ActivityCategory: BrokerageActivityCategory.CorporateAction.ToString(),
                    ProviderActivityCode: corporateAction.EventType,
                    Description: corporateAction.Description)))
                {
                    return EmptyResult(profileId, issues);
                }
            }
        }

        var snapshotDate = DateOnly.FromDateTime(snapshot.RetrievedAt.UtcDateTime);
        foreach (var position in snapshot.Portfolio?.Positions ?? [])
        {
            rowNumber++;
            if (!TryRetain(new StatementCanonicalRecord(
                StatementRecordKind.Position,
                account,
                position.Symbol,
                position.Quantity,
                position.MarketPrice,
                position.MarketValue,
                "position",
                snapshotDate,
                Currency: StatementCurrencyReading.Label(position.Currency, document.RetainedReplay),
                ExternalTransactionId: position.PositionId)
            {
                Instrument = new(
                    ProviderAssetClassCodeCatalog.TryResolveInput(ProviderAssetClassCodeProviders.Alpaca, position.AssetClass, out var assetClass)
                        ? assetClass.CatalogAssetClass : null,
                    position.Description,
                    AccruedInterest: position.AccruedInterest)
            }))
            {
                return EmptyResult(profileId, issues);
            }
        }

        if (snapshot.Portfolio?.Balance is { } balance)
        {
            if (!TryRetain(new StatementCanonicalRecord(
                StatementRecordKind.CashBalance,
                account,
                string.Empty,
                0m,
                0m,
                balance.Cash,
                "cash",
                snapshotDate,
                Currency: StatementCurrencyReading.Label(balance.Currency, document.RetainedReplay))))
            {
                return EmptyResult(profileId, issues);
            }
        }

        if (records.Count == 0)
        {
            issues.Add(StatementParseIssue.Warning(
                "NO_RECORDS",
                "The Alpaca snapshot contains no fills, cash transactions, corporate actions, positions, or balances."));
        }

        if (string.IsNullOrWhiteSpace(account))
        {
            issues.Add(StatementParseIssue.Error("ROW_MISSING_ACCOUNT", "The Alpaca snapshot does not identify an account."));
        }

        var detectedColumns = new[]
        {
            "accountId", "symbol", "quantity", "price", "amount", "activityType", "date", "currency", "commission", "externalId",
            "activityCategory", "activitySubtype", "providerActivityCode", "relatedTransactionId", "orderId", "description"
        };
        return new StatementParseResult(
            ConnectorId,
            profile.ProfileId,
            detectedColumns,
            StatementColumnConfidenceScorer.MapColumns(detectedColumns, profile),
            records,
            issues,
            new StatementFormatFingerprint(
                Sha256Digest.Compute(document.Content.Span),
                detectedColumns.Select(static column => column.ToLowerInvariant()).ToArray(),
                "json"),
            AccountSnapshots: accountSnapshots,
            ActivityEvents: activityEvents,
            ActivityCursors: activityCursors,
            TaxLots: taxLots,
            BorrowPositions: borrowPositions)
        {
            ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForProfile(ConnectorId, profile),
            ReportedStart = snapshot.Activity?.Coverage?.FromInclusive is { } start ? DateOnly.FromDateTime(start.UtcDateTime) : null,
            ReportedEnd = snapshot.Activity?.Coverage?.UntilExclusive is { } end && end > DateTimeOffset.MinValue
                ? DateOnly.FromDateTime(end.UtcDateTime.AddTicks(-1)) : null
        };
    }

    private static StatementCanonicalRecord MapRichActivity(
        string account,
        BrokerageActivityEventDto activity,
        string? accountCurrency,
        decimal contractMultiplier,
        bool retainedReplay)
    {
        string? currency = activity.Currency;
        if (string.IsNullOrWhiteSpace(currency)
            && activity.Category == BrokerageActivityCategory.Trade
            && activity.Subtype == BrokerageActivitySubtype.TradeFill)
        {
            currency = accountCurrency;
        }

        var kind = activity.Category switch
        {
            BrokerageActivityCategory.Fee => StatementRecordKind.Fee,
            BrokerageActivityCategory.Dividend => StatementRecordKind.Dividend,
            _ => StatementRecordKind.Transaction
        };
        var quantity = activity.Quantity ?? 0m;
        var price = activity.Price ?? 0m;
        var cashAmount = activity.NetAmount;
        if (NeedsDerivedCash(activity))
        {
            cashAmount = -quantity * price * contractMultiplier;
        }

        decimal? commission = null;
        if (activity.Metadata?.TryGetValue("commission", out var commissionText) == true &&
            decimal.TryParse(commissionText?.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var parsedCommission))
        {
            commission = parsedCommission;
        }

        return new StatementCanonicalRecord(
            Kind: kind,
            Account: account,
            Symbol: activity.Symbol ?? string.Empty,
            Quantity: quantity,
            Price: price,
            CashAmount: cashAmount,
            ActivityType: StatementRecordMapper.ToArtifactActivityType(kind),
            TradeDate: DateOnly.FromDateTime(activity.EffectiveAt.UtcDateTime),
            Currency: StatementCurrencyReading.Label(currency, retainedReplay),
            FeesCommission: commission,
            ExternalTransactionId: activity.EventId,
            ActivityCategory: activity.Category.ToString(),
            ActivitySubtype: activity.Subtype.ToString(),
            ProviderActivityCode: activity.ProviderCode,
            RelatedTransactionId: activity.RelatedEventId,
            OrderId: activity.OrderId,
            Description: activity.Description);
    }

    /// <summary>Alpaca fills report quantity and price but no net amount, so cash is derived from them.</summary>
    private static bool NeedsDerivedCash(BrokerageActivityEventDto activity)
        => activity.Category == BrokerageActivityCategory.Trade
            && activity.NetAmount == 0m
            && activity.Quantity.HasValue
            && activity.Price.HasValue;

    /// <summary>
    /// Finds how many underlying units one traded unit represents. An option premium is quoted per
    /// underlying share, so 10 contracts at 5.25 move 5,250 of cash, not 52.50.
    /// </summary>
    /// <remarks>
    /// The value the broker states for a holding in the same contract is preferred. Otherwise a root
    /// made only of letters is a standard contract of 100. An adjusted contract, whose root ends in a
    /// digit, can have another deliverable; it stays unresolved rather than being assumed standard.
    /// </remarks>
    private static bool TryResolveContractMultiplier(
        string? symbol,
        IReadOnlyList<BrokeragePositionSnapshotDto>? positions,
        out decimal multiplier)
    {
        multiplier = 1m;
        if (string.IsNullOrWhiteSpace(symbol) || OptionSymbolPattern().Match(symbol.Trim()) is not { Success: true } option)
        {
            return true;
        }

        var holding = positions?.FirstOrDefault(position =>
            string.Equals(position.Symbol?.Trim(), symbol.Trim(), StringComparison.OrdinalIgnoreCase));
        if (holding is not null && holding.Quantity * holding.MarketPrice is not 0m and var quoted)
        {
            var implied = decimal.Round(holding.MarketValue / quoted, 0);
            // A mark rounded to cents must still single out one multiplier: at 0.01, any whole-cent
            // value is an exact multiple and proves nothing.
            if (implied > 0m
                && 0.005m * implied < 0.5m * Math.Abs(holding.MarketPrice)
                && Math.Abs(holding.MarketValue - quoted * implied) <= 0.01m)
            {
                multiplier = implied;
                return true;
            }
        }

        multiplier = 100m;
        return !char.IsAsciiDigit(option.Groups["root"].ValueSpan[^1]);
    }

    private static StatementParseIssue OptionMultiplierUnresolved(string? symbol, int rowNumber)
        => StatementParseIssue.Error(
            "ALPACA_OPTION_MULTIPLIER_UNRESOLVED",
            $"Option fill '{symbol}' has no net amount and its contract multiplier cannot be established. Import a snapshot that includes the position, or supply the net amount.",
            rowNumber,
            "CashAmount");

    /// <summary>OCC option symbol: root, yyMMdd expiration, call or put, and an eight-digit strike.</summary>
    [GeneratedRegex(@"^(?<root>[A-Z]{1,5}[0-9]?)\s*[0-9]{6}[CP][0-9]{8}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OptionSymbolPattern();

    private static string ResolveActivity(
        string sourceType,
        IReadOnlyDictionary<string, string> activityCodeMap,
        StatementMappingProfileDocument profile,
        int rowNumber,
        List<StatementParseIssue> issues,
        HashSet<string> reportedUnknownCodes)
    {
        if (activityCodeMap.TryGetValue(sourceType, out var canonical))
        {
            return canonical;
        }

        if (reportedUnknownCodes.Add(sourceType))
        {
            issues.Add(StatementParseIssue.Warning(
                "UNKNOWN_ACTIVITY_CODE",
                $"Activity code '{sourceType}' is not mapped in profile '{profile.ProfileId}'; rows with it are treated as transactions. Add the code to the profile's activity codes to classify it.",
                rowNumber,
                "ActivityType"));
        }

        return sourceType;
    }

    private Task<StatementMappingProfileDocument?> CatalogProfileAsync(string profileId, CancellationToken ct)
        => _catalog.FindAsync(profileId, ct);

    private static void EnsureMatchingAccount(string expectedAccountId, string? actualAccountId, string dataset)
    {
        if (!AccountsMatch(expectedAccountId, actualAccountId))
        {
            throw new InvalidDataException(
                $"The Alpaca {dataset} snapshot account does not match the requested external account.");
        }
    }

    private static bool AccountsMatch(string? expectedAccountId, string? actualAccountId)
        => !string.IsNullOrWhiteSpace(expectedAccountId)
           && !string.IsNullOrWhiteSpace(actualAccountId)
           && string.Equals(
               expectedAccountId.Trim(),
               actualAccountId.Trim(),
               StringComparison.OrdinalIgnoreCase);

    private static string SanitizeAccountForFileName(string account)
    {
        var builder = new StringBuilder(account.Length);
        foreach (var character in account)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-');
        }

        return builder.Length == 0 ? "account" : builder.ToString();
    }

    /// <summary>
    /// Walks the snapshot's JSON tokens without materializing anything, returning the refusal when the
    /// payload's member count or nesting exceeds the ingress bounds, and null when it is inside them.
    /// </summary>
    /// <remarks>
    /// A BrokerageActivityEventDto carries an open-ended Metadata dictionary, so one activity - a single
    /// retained row as far as MaxRecords is concerned - can hold any number of key/value pairs, and
    /// Deserialize materializes every one of them before any row or diagnostic bound is consulted. The
    /// byte cap does not help: hundreds of thousands of compact members fit comfortably inside it. This
    /// is the JSON analogue of the streaming pre-scan IbFlexStatementConnector runs ahead of
    /// XDocument.LoadAsync, and exists for the same reason - a bound has to be checked before the
    /// allocation it exists to prevent, not after. Utf8JsonReader over a ReadOnlySpan&lt;byte&gt;
    /// allocates nothing, so the scan cannot itself become the exhaustion vector it guards against.
    /// </remarks>
    private StatementParseIssue? ScanForBoundBreach(ReadOnlySpan<byte> content)
    {
        var reader = new Utf8JsonReader(
            content,
            new JsonReaderOptions { MaxDepth = _jsonDepthCeiling });
        var tokens = 0;
        var hasProvider = false;

        try
        {
            while (reader.Read())
            {
                if (++tokens > _limits.MaxParseNodes)
                {
                    return _limits.TooManyNodes();
                }

                if (IsProviderProperty(ref reader))
                {
                    if (hasProvider)
                        return StatementParseIssue.Error("ALPACA_PROVIDER_DUPLICATE",
                            "A statement snapshot must identify its provider exactly once.");
                    hasProvider = true;
                }

                // Object count is not predicted here. AlpacaMaterializationBudget charges each object as
                // the deserializer builds it, so objects under skipped unknown properties cost nothing.
                if (reader.CurrentDepth > _limits.MaxNestingDepth)
                {
                    return _limits.NestingTooDeep();
                }
            }
        }
        catch (InvalidOperationException)
        {
            return StatementParseIssue.Error("INVALID_SNAPSHOT", "The snapshot has an invalid JSON property name.");
        }
        catch (JsonException)
        {
            // Malformed JSON is not this bound's business. Let the Deserialize below raise the
            // INVALID_SNAPSHOT diagnostic the operator already understands, rather than reporting a
            // scan failure that says nothing about what is wrong with the file.
            return null;
        }

        return null;
    }

    private static StatementParseResult EmptyResult(string? profileId, IReadOnlyList<StatementParseIssue> issues)
        => new(ConnectorId, profileId, [], [], [], issues, new StatementFormatFingerprint(string.Empty, [], "json"));
}
