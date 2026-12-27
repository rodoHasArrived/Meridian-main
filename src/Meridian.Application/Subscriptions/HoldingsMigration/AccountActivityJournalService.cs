using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.Storage.Export;
using Meridian.Storage.SecurityMaster;
using Accounts = Meridian.Application.Subscriptions.HoldingsMigration.AccountActivityJournalAccounts;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// Turns retained account activity into manual-journal drafts, one per source transaction.
/// <para>The activity register supplies the identity and corrections of each transaction, and
/// <see cref="JournalFileImportService"/> supplies duplicate and correction detection against retained
/// drafts, workbench validation and fingerprint-bound acceptance. This service only converts, resolves
/// instruments, and proves that every retained observation and all of its cash is accounted for.</para>
/// <para>Draft identities are derived from the transaction, so an interrupted acceptance is resumed by
/// previewing again: drafts already created are reported as such and only the rest are new.
/// Nothing here approves or posts.</para>
/// </summary>
public sealed class AccountActivityJournalService(
    AccountActivityExchangeService activity,
    JournalFileImportService journals,
    IManualJournalEntryDraftStore drafts,
    ISecurityResolver? securities = null,
    ISecurityCorporateActionsQueryService? corporateActions = null,
    ICorporateActionOperationsStore? corporateActionCases = null)
{
    public const string ProfileId = "meridian.account-activity-journal.v1";

    private static readonly IReadOnlySet<string> SecurityAccounts = new HashSet<string>(StringComparer.Ordinal)
    {
        Accounts.Securities, Accounts.SaleProceedsClearing, Accounts.TradingCosts, Accounts.AccruedInterest,
        Accounts.DividendIncome, Accounts.InterestIncome, Accounts.IncomeCharges, Accounts.WithholdingTax
    };

    private sealed record State(
        AccountActivityJournalPreview Preview,
        PreviewJournalFileImportRequestDto ImportRequest,
        string ImportFingerprint,
        IReadOnlyDictionary<string, JournalFileDraftContext> Contexts);

    public async Task<AccountActivityJournalPreview> PreviewAsync(
        string tenantId, string companyId, string actor, AccountActivityJournalRequest request, CancellationToken ct = default)
        => (await BuildAsync(tenantId, companyId, actor, request, ct).ConfigureAwait(false)).Preview;

    public async Task<AccountActivityJournalReceipt> AcceptAsync(
        string tenantId, string companyId, string actor, AccountActivityJournalAcceptRequest request,
        IReadOnlyList<string>? reportGroupPrincipalIds = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedFingerprint);
        var state = await BuildAsync(tenantId, companyId, actor, request.Preview, ct).ConfigureAwait(false);
        var preview = state.Preview;
        if (!string.Equals(preview.Fingerprint, request.ExpectedFingerprint.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The activity register, instruments, corporate actions, accounts or retained drafts changed after the preview was reviewed. Preview again before accepting.");
        if (!preview.Control.IsBalanced)
            throw new InvalidOperationException(
                "The control totals do not account for every retained transaction and all of its cash, so no draft is created.");
        if (preview.Control.Excluded > 0 && !request.AcceptExclusions)
            throw new InvalidOperationException(
                $"{preview.Control.Excluded} transactions are held, invalid or corrected and would stay out of the ledger. Accept the others explicitly (acceptExclusions), or resolve them first.");
        var receipt = await journals.AcceptAsync(new(state.ImportRequest, state.ImportFingerprint), ct, reportGroupPrincipalIds, state.Contexts).ConfigureAwait(false);
        return new(preview.Fingerprint, preview.RegisterHeadHash, preview.Control, receipt);
    }

    private async Task<State> BuildAsync(
        string tenantId, string companyId, string actor, AccountActivityJournalRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.DateBasis is not { } dateBasis || !Enum.IsDefined(dateBasis))
            throw new ArgumentException("State the accounting date basis (TradeDate or SettlementDate); it is never assumed.");
        if (request.From > request.To)
            throw new ArgumentException("The window ends before it starts.");
        var paths = request.AccountPaths ?? throw new ArgumentException("State the chart path of each account role.");
        if (paths.Keys.FirstOrDefault(role => !Accounts.All.Contains(role, StringComparer.Ordinal)) is { } unknown)
            throw new ArgumentException($"'{unknown}' is not an account role. Use {string.Join(", ", Accounts.All)}.");

        var register = await activity.GetRegisterAsync(tenantId, companyId, request.SourceSystem, request.AccountId, ct).ConfigureAwait(false);
        if (register.Entries.Count == 0)
            throw new ArgumentException($"No activity of account '{request.AccountId}' from '{request.SourceSystem}' is retained.");
        var latest = register.Latest();
        var effective = register.Effective();

        DateOnly? AccountingDate(StagedActivityRow row) => dateBasis == ActivityCashDateBasis.TradeDate ? row.TradeDate : row.SettlementDate;
        // A row with no accounting date cannot be placed outside the window, so it stays in and is held.
        bool Outside(StagedActivityRow row) => AccountingDate(row) is { } date && (date < request.From || date > request.To);
        var outside = effective.Where(entry => Outside(entry.Row)).ToArray();
        var inside = effective.Where(entry => !Outside(entry.Row)).ToArray();

        var identities = await ExchangeIdentityResolver.ResolveAsync(securities, request.IdentityBasis,
            inside.Select(entry => (entry.Row.InstrumentIdType, entry.Row.InstrumentId, entry.Row.TradeDate!.Value)), ct).ConfigureAwait(false);
        var actions = new AccountActivityCorporateActions(corporateActions, corporateActionCases, tenantId, companyId, request.LedgerBookId);
        var sourceNamespace = Namespace(request.SourceSystem, request.AccountId);

        var rows = new Dictionary<string, ActivityJournalRow>(StringComparer.Ordinal);
        var contexts = new Dictionary<string, JournalFileDraftContext>(StringComparer.Ordinal);
        var csv = new StringBuilder("transaction_id,accounting_date,account,debit,credit,currency,memo\n");
        foreach (var entry in inside)
        {
            ct.ThrowIfCancellationRequested();
            var row = entry.Row;
            var security = identities.SecurityId(row.InstrumentIdType, row.InstrumentId, row.TradeDate!.Value);
            var (lines, actionId, held) = await InterpretAsync(row, AccountingDate(row), security, identities, actions, ct).ConfigureAwait(false);
            rows.Add(entry.SourceTransactionId, new ActivityJournalRow(entry.SourceTransactionId, entry.SourceRevision, row.ActivityType!.Value,
                row.TradeDate.Value, AccountingDate(row), row.Currency!, row.NetCashAmount, row.InstrumentIdType, row.InstrumentId, security, actionId,
                held is null ? ActivityJournalState.New : ActivityJournalState.Held, held is null ? [] : [held]));
            if (held is not null)
                continue;
            AppendJournal(csv, entry, AccountingDate(row)!.Value, lines);
            var evidence = new List<string> { EvidenceLink(sourceNamespace, entry) };
            if (actionId is { } id)
                evidence.Add($"corporate-action://{id:D}");
            contexts.Add(entry.SourceTransactionId, new(evidence, security, row.InstrumentId, SecurityAccounts));
        }
        if (contexts.Count > JournalFileStaging.MaxJournals)
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                $"The window holds {contexts.Count} transactions to journal; at most {JournalFileStaging.MaxJournals} are reviewed at once. Choose a shorter from/to window."));

        var importRequest = new PreviewJournalFileImportRequestDto(request.FundProfileId, request.LedgerBookId, request.EntityId, request.AccountingBasis,
            Profile(sourceNamespace, paths), "account-activity.csv", Convert.ToBase64String(Encoding.UTF8.GetBytes(csv.ToString())), actor, tenantId, companyId);
        var import = await journals.PreviewAsync(importRequest, ct, contexts).ConfigureAwait(false);
        var cash = new List<(string Currency, ActivityJournalState State, decimal Amount)>();
        foreach (var journal in import.Journals)
        {
            var state = journal.Disposition switch
            {
                JournalFileJournalDispositionDto.New => ActivityJournalState.New,
                JournalFileJournalDispositionDto.Duplicate => ActivityJournalState.AlreadyDrafted,
                JournalFileJournalDispositionDto.Correction => ActivityJournalState.Correction,
                _ => ActivityJournalState.Invalid
            };
            var row = rows[journal.ExternalJournalId];
            rows[journal.ExternalJournalId] = row with
            {
                State = state,
                Findings = journal.Issues.Select(issue => new ActivityJournalFinding(issue.Code, issue.Message)).DistinctBy(issue => issue.Code + issue.Message).ToArray()
            };
            // An invalid journal may have lost lines to a diagnostic, so its cash is taken from the source row.
            cash.Add((row.Currency, state, state == ActivityJournalState.Invalid ? row.NetCashAmount ?? 0m
                : journal.Lines.Where(line => line.ExternalAccount == Accounts.Cash)
                    .Sum(line => line.Side == AccountingTemplateLineSideDto.Debit ? line.Amount : -line.Amount)));
        }

        // Counted from the import's own journals, so a transaction lost between here and there is unaccounted.
        int Count(ActivityJournalState state) => cash.Count(item => item.State == state);
        var heldRows = rows.Values.Where(row => row.State == ActivityJournalState.Held).ToArray();
        var control = new ActivityJournalControl(register.Entries.Count, register.Entries.Count - latest.Count, latest.Count - effective.Count,
            outside.Length, heldRows.Length, Count(ActivityJournalState.New), Count(ActivityJournalState.AlreadyDrafted),
            Count(ActivityJournalState.Correction), Count(ActivityJournalState.Invalid),
            effective.GroupBy(entry => entry.Row.Currency!, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group =>
            {
                decimal Cash(ActivityJournalState state) => cash.Where(item => item.Currency == group.Key && item.State == state).Sum(item => item.Amount);
                return new ActivityJournalCurrencyControl(group.Key, group.Sum(entry => entry.Row.NetCashAmount ?? 0m),
                    outside.Where(entry => entry.Row.Currency == group.Key).Sum(entry => entry.Row.NetCashAmount ?? 0m),
                    heldRows.Where(row => row.Currency == group.Key).Sum(row => row.NetCashAmount ?? 0m),
                    Cash(ActivityJournalState.New), Cash(ActivityJournalState.AlreadyDrafted), Cash(ActivityJournalState.Correction), Cash(ActivityJournalState.Invalid));
            }).ToArray());

        var review = await DraftsToReviewAsync(request, tenantId, companyId, sourceNamespace, latest, heldRows, ct).ConfigureAwait(false);
        var ordered = rows.Values.OrderBy(row => row.AccountingDate ?? row.TradeDate).ThenBy(row => row.SourceTransactionId, StringComparer.Ordinal).ToArray();
        var fingerprint = Fingerprint(register.HeadHash, request, import.PreviewFingerprint, ordered, review);
        var preview = new AccountActivityJournalPreview(fingerprint, request.SourceSystem, request.AccountId, register.HeadHash, control, ordered, review,
            import.UnmappedAccounts, identities.Lines, import.Journals, ExclusionsCsv(ordered));
        return new(preview, importRequest, import.PreviewFingerprint, contexts);
    }

    private static async Task<(IReadOnlyList<ActivityJournalLine> Lines, Guid? CorporateActionId, ActivityJournalFinding? Held)> InterpretAsync(
        StagedActivityRow row, DateOnly? accountingDate, Guid? security, ExchangeIdentityMap identities, AccountActivityCorporateActions actions, CancellationToken ct)
    {
        if (row.ActivityType == AccountActivityType.CorporateAction)
        {
            var (id, reason) = await actions.CheckActionAsync(row, security, ct).ConfigureAwait(false);
            return ([], id, reason);
        }
        if (accountingDate is null)
            return ([], null, new("SettlementDateNotStated", "The source states no settlement date, so the journal has no accounting date on the chosen basis."));
        if (identities.UsesSecurityMaster && row.InstrumentId is not null && security is null)
        {
            var status = identities.Lines.FirstOrDefault(line => line.IdentifierType == row.InstrumentIdType && line.Identifier == row.InstrumentId
                && line.FirstDate <= row.TradeDate && line.LastDate >= row.TradeDate && line.SecurityId is null)?.Status;
            return ([], null, new("InstrumentNotResolved", status == ExchangeIdentityStatus.Ambiguous
                ? $"Several securities claim {row.InstrumentIdType} {row.InstrumentId} on {row.TradeDate:yyyy-MM-dd}; resolve the conflict in the Security Master."
                : $"The Security Master has no security for {row.InstrumentIdType} {row.InstrumentId} on {row.TradeDate:yyyy-MM-dd}. Add it, or preview again on a different identity basis."));
        }
        var (lines, held) = AccountActivityJournalRules.Convert(row);
        if (held is not null || row.ActivityType != AccountActivityType.Dividend)
            return (lines, null, held);
        var (actionId, owned) = await actions.CheckDividendAsync(row, security, ct).ConfigureAwait(false);
        return (lines, actionId, owned);
    }

    /// <summary>
    /// A draft outlives the reason it was created for: the source can cancel the transaction, or a
    /// corporate-action case can take it over. Such drafts are reported, never changed.
    /// </summary>
    private async Task<IReadOnlyList<ActivityJournalDraftToReview>> DraftsToReviewAsync(
        AccountActivityJournalRequest request, string tenantId, string companyId, string sourceNamespace,
        IReadOnlyDictionary<string, AccountActivityRegisterEntry> latest, IReadOnlyList<ActivityJournalRow> held, CancellationToken ct)
    {
        var reasons = latest.Values.Where(entry => entry.Cancellation is not null)
            .Select(entry => (Id: entry.SourceTransactionId, Reason: "The source has cancelled this transaction."))
            .Concat(held.Select(row => (Id: row.SourceTransactionId, Reason: row.Findings[0].Message)))
            .ToDictionary(item => JournalFileStaging.SourceIdentity(sourceNamespace, item.Id), item => item, StringComparer.OrdinalIgnoreCase);
        if (reasons.Count == 0)
            return [];
        return (await drafts.ListAsync(request.FundProfileId.Trim(), request.LedgerBookId, ct, tenantId, companyId).ConfigureAwait(false))
            .Where(draft => draft.Status != ManualJournalEntryStatusDto.Rejected && draft.TreasuryContext?.IdempotencyKey is { } key && reasons.ContainsKey(key))
            .Select(draft => (Draft: draft, Item: reasons[draft.TreasuryContext!.IdempotencyKey!]))
            .OrderBy(item => item.Item.Id, StringComparer.Ordinal)
            .Select(item => new ActivityJournalDraftToReview(item.Item.Id, item.Draft.JournalEntryId, item.Draft.Status.ToString(), item.Item.Reason))
            .ToArray();
    }

    /// <summary>
    /// One namespace per source account, because transaction ids are unique only inside it. Hashed, as
    /// source names may hold characters a journal namespace does not allow.
    /// </summary>
    private static string Namespace(string sourceSystem, string accountId)
        => "account-activity." + Sha256Digest.ComputeUtf8(sourceSystem + "\n" + accountId)[..32];

    private static JournalFileImportProfileDto Profile(string sourceNamespace, IReadOnlyDictionary<string, string> paths) => new(
        ProfileId, 1, sourceNamespace, "transaction_id", "accounting_date", "account", JournalFileAmountConventionDto.DebitCreditColumns,
        ["yyyy-MM-dd"], paths.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new JournalFileAccountMappingDto(pair.Key, pair.Value)).ToArray(),
        DebitColumn: "debit", CreditColumn: "credit", CurrencyColumn: "currency", JournalMemoColumn: "memo");

    private static void AppendJournal(StringBuilder csv, AccountActivityRegisterEntry entry, DateOnly date, IReadOnlyList<ActivityJournalLine> lines)
    {
        var row = entry.Row;
        var memo = AccountActivitySchema.Code(row.ActivityType!.Value)
            + (row.Quantity is { } quantity ? " " + JournalFileStaging.Format(quantity) : string.Empty)
            + (row.InstrumentId is { } instrument ? $" {row.InstrumentIdType}:{instrument}" : string.Empty)
            + $" ({row.AccountId} {entry.SourceTransactionId})";
        foreach (var line in lines)
        {
            var amount = JournalFileStaging.Format(line.Amount);
            csv.AppendJoin(',', Quote(entry.SourceTransactionId), date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), line.Account,
                line.IsDebit ? amount : string.Empty, line.IsDebit ? string.Empty : amount, row.Currency, Quote(memo)).Append('\n');
        }
        static string Quote(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static string EvidenceLink(string sourceNamespace, AccountActivityRegisterEntry entry)
        => $"account-activity://{sourceNamespace}/{Uri.EscapeDataString(entry.SourceTransactionId)}?revision={entry.SourceRevision.ToString(CultureInfo.InvariantCulture)}"
            + $"&content-sha256={entry.ContentHash}&entry-sha256={entry.EntryHash}&file-sha256={entry.SourceContentHash}&stage={entry.StageId}";

    private static string Fingerprint(string head, AccountActivityJournalRequest request, string importFingerprint,
        IReadOnlyList<ActivityJournalRow> rows, IReadOnlyList<ActivityJournalDraftToReview> review)
    {
        var text = new StringBuilder("account-activity-journal.v1\n").Append(head).Append('\n').Append(importFingerprint).Append('\n')
            .Append(CultureInfo.InvariantCulture, $"{request.DateBasis}|{request.IdentityBasis}|{request.From:yyyy-MM-dd}|{request.To:yyyy-MM-dd}\n");
        foreach (var row in rows)
            text.Append(CultureInfo.InvariantCulture, $"{row.SourceTransactionId}|{row.State}|{row.SecurityId}|{row.CorporateActionId}|")
                .AppendJoin(',', row.Findings.Select(finding => finding.Code)).Append('\n');
        foreach (var draft in review)
            text.Append(CultureInfo.InvariantCulture, $"review|{draft.JournalEntryId:D}|{draft.DraftStatus}\n");
        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    /// <summary>Every transaction left out, with its reasons, for correction at the source.</summary>
    private static string ExclusionsCsv(IReadOnlyList<ActivityJournalRow> rows)
    {
        var csv = new StringBuilder("source_transaction_id,source_revision,activity_type,trade_date,instrument_id,net_cash_amount,currency,state,codes,reasons\r\n");
        foreach (var row in rows.Where(row => row.State is ActivityJournalState.Held or ActivityJournalState.Invalid or ActivityJournalState.Correction))
            csv.AppendJoin(',', new[]
            {
                row.SourceTransactionId, row.SourceRevision.ToString(CultureInfo.InvariantCulture), AccountActivitySchema.Code(row.ActivityType),
                row.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), row.InstrumentId, row.NetCashAmount?.ToString(CultureInfo.InvariantCulture),
                row.Currency, row.State.ToString(), string.Join(' ', row.Findings.Select(finding => finding.Code)),
                string.Join(" | ", row.Findings.Select(finding => finding.Message))
            }.Select(SpreadsheetFormulaGuard.EscapeCsvCell)).Append("\r\n");
        return csv.ToString();
    }
}
