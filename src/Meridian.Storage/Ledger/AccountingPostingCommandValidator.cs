using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;
using Meridian.Contracts.Integrity;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Normalizes ledger posting commands and validates their required identities and accounting context.
/// </summary>
public static class AccountingPostingCommandValidator
{
    internal const string PostingCommandFingerprintTag = "postingCommandFingerprint";
    private const string PostingActorTag = "postingActor";
    private const string PostingActorAttributionTag = "postingActorAttribution";
    private const string PostingActorAttributionVersion = "command-v1";

    public static LedgerJournalEntryWrite NormalizeAndValidate(
        LedgerJournalEntryWrite write,
        bool requirePostingCommand = false,
        bool requireExpectedVersion = false,
        bool allowPreparerAttestation = false)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(write.Entry);
        ValidateAgreementTagTargets(write.Entry);
        // Per-line component lineage must describe this journal's lines exactly; a stale or re-pointed
        // record would misstate which measured component a posted amount is.
        write.Entry.Metadata.EconomicComponentLineage?.Validate(write.Entry.Lines);

        ConsolidationPostingEvidenceGuard.Validate(write);

        if (string.IsNullOrWhiteSpace(write.PostingCommand?.Actor) &&
            write.Entry.Metadata.Tags?.Keys.Any(key =>
                string.Equals(key, PostingActorTag, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, PostingActorAttributionTag, StringComparison.OrdinalIgnoreCase)) == true)
        {
            throw new LedgerValidationException("Reserved posting actor metadata requires an actor on the accounting posting command.");
        }

        if (write.PostingCommand is not { } command)
        {
            if (write.Entry.Metadata.PreparerAttestation is not null)
                throw new LedgerValidationException("Typed preparer journal metadata requires the native attested posting boundary.");
            if (requirePostingCommand)
            {
                throw new LedgerValidationException(
                    "A typed accounting posting command is required at the production ledger append boundary.");
            }

            if (write.Entry.Metadata.Tags?.Keys.Any(key => key.EndsWith(".intercompanyAgreementId", StringComparison.OrdinalIgnoreCase)
                    || key.EndsWith(".intercompanyAgreementVersion", StringComparison.OrdinalIgnoreCase)) == true)
            {
                var lines = NormalizeLineDimensions(write.Entry.Lines, write.Entry.Metadata.Tags, null, null, null);
                write = write with
                {
                    Entry = new JournalEntry(write.Entry.JournalEntryId, write.Entry.Timestamp,
                    write.Entry.Description, lines, write.Entry.Metadata)
                };
            }
            IntercompanyAgreementPostingGuard.ValidateShape(write.Entry);
            return write;
        }

        var preparerAttested = command.ApprovalState == AccountingPostingApprovalStateDto.PreparerAttested;
        if (PreparerAttestationApprovalBoundary.IsReservedReference(command.ApprovalId)
            || command.Evidence.Where(evidence => evidence.Kind == AccountingPostingEvidenceKindDto.Approval).Any(evidence =>
                PreparerAttestationApprovalBoundary.IsReservedReference(evidence.EvidenceId)
                || PreparerAttestationApprovalBoundary.IsReservedReference(evidence.Uri)
                || PreparerAttestationApprovalBoundary.IsReservedReference(evidence.SourceReference)
                || PreparerAttestationApprovalBoundary.IsReservedReference(evidence.SubjectId)))
            throw new LedgerValidationException("A preparer attestation cannot supply ordinary posting approval authority.");
        if (preparerAttested || command.CashDividendAttestation is not null || write.Entry.Metadata.PreparerAttestation is not null)
        {
            if (!allowPreparerAttestation || !preparerAttested || command.CashDividendAttestation is not { } binding
                || command.ApprovalId is not null || command.Intent != AccountingPostingIntentDto.Originating
                || command.SourceJournalEntryId is not null || write.SourceJournalEntryId is not null
                || command.LotAmortization is not null || command.LotCorporateAction is not null
                || command.LotCapitalReturn is not null || command.LotFactorPaydown is not null
                || command.SourceEventType != AssetAccountingEventTypeNames.For(AssetAccountingEventKindDto.CorporateAction)
                || command.Evidence.Any(item => item.Kind == AccountingPostingEvidenceKindDto.Approval)
                || command.EconomicEvent is null)
                throw new LedgerValidationException("Preparer-attested cash dividends require the native lease boundary without ordinary approval, correction or lot authority.");
            var attestedBookId = command.LedgerBookId ?? write.LedgerBookId
                ?? throw new LedgerValidationException("Accounting posting command ledger book id is required.");
            var bindingIssues = AssetAccountingPreparerAttestationDto.Validate(binding,
                attestedBookId, command.PeriodId,
                command.EconomicEvent.EventId, command.EconomicEvent.EventVersion,
                binding.TenantId, binding.CompanyId, command.Actor,
                command.BookContext?.BaseCurrency ?? string.Empty, write.Entry.Lines.Sum(line => line.Debit));
            if (bindingIssues.Count != 0 || write.Entry.Lines.Sum(line => line.Debit) != write.Entry.Lines.Sum(line => line.Credit)
                || binding.Receipt.AttestedAtUtc > command.PostingDate
                || binding.Receipt.ExDate != command.EffectiveDate
                || binding.Receipt.BudgetMonth != new DateOnly(command.EffectiveDate.Year, command.EffectiveDate.Month, 1)
                || write.Entry.Metadata.PreparerAttestation is { } supplied && !JsonElement.DeepEquals(
                    JsonSerializer.SerializeToElement(supplied), JsonSerializer.SerializeToElement(binding)))
                throw new LedgerValidationException("Native preparer posting scope, receipt, chronology or balanced journal amounts do not match.");
            var roles = binding.Receipt.AccountRoleBinding!;
            if (command.RulePackReference is not { } rules || rules.RulePackId != roles.RulePackId
                || rules.RulePackVersion != roles.RulePackVersion || rules.SelectedRuleId != roles.SelectedRuleId
                || rules.SelectedRuleVersion != roles.SelectedRuleVersion || write.Entry.Lines.Count != 2
                || write.Entry.Lines.Count(line => line.Account.Name == roles.DividendReceivableAccountName
                    && line.Account.AccountType == LedgerAccountType.Asset && line.Debit == binding.Receipt.GrossImpactUsd && line.Credit == 0m) != 1
                || write.Entry.Lines.Count(line => line.Account.Name == roles.DividendIncomeAccountName
                    && line.Account.AccountType == LedgerAccountType.Revenue && line.Credit == binding.Receipt.GrossImpactUsd && line.Debit == 0m) != 1)
                throw new LedgerValidationException("Native dividend accounts and rule must match the explicit book-owned receivable/income binding.");
        }

        if (command.CommandId == Guid.Empty)
        {
            throw new LedgerValidationException("Accounting posting command id is required.");
        }

        if (command.AggregateId != write.AggregateId)
        {
            throw new LedgerValidationException("Accounting posting command aggregate id must match the ledger write aggregate id.");
        }

        if (command.PeriodId != write.PeriodId)
        {
            throw new LedgerValidationException("Accounting posting command period id must match the ledger write period id.");
        }

        if (write.LedgerBookId.HasValue && command.LedgerBookId.HasValue && write.LedgerBookId.Value != command.LedgerBookId.Value)
        {
            throw new LedgerValidationException("Ledger write ledger book id conflicts with the accounting posting command ledger book id.");
        }

        if (!write.LedgerBookId.HasValue && !command.LedgerBookId.HasValue)
        {
            throw new LedgerValidationException("Accounting posting command ledger book id is required.");
        }

        if (write.CommandId.HasValue && write.CommandId.Value != command.CommandId)
        {
            throw new LedgerValidationException("Ledger write command id conflicts with the accounting posting command id.");
        }

        if (write.SourceEventId.HasValue && command.SourceEventId.HasValue && write.SourceEventId.Value != command.SourceEventId.Value)
        {
            throw new LedgerValidationException("Ledger write source event id conflicts with the accounting posting command source event id.");
        }

        if (write.SourceJournalEntryId.HasValue && command.SourceJournalEntryId.HasValue && write.SourceJournalEntryId.Value != command.SourceJournalEntryId.Value)
        {
            throw new LedgerValidationException("Ledger write source journal entry id conflicts with the accounting posting command source journal entry id.");
        }

        if (command.CorrelationId == Guid.Empty || command.CausationId == Guid.Empty)
        {
            throw new LedgerValidationException("Accounting posting command correlation and causation ids must be non-empty when supplied.");
        }

        if (command.ExpectedVersion is < 0)
        {
            throw new LedgerValidationException("Accounting posting command expected version cannot be negative.");
        }

        if (requireExpectedVersion && !command.ExpectedVersion.HasValue)
        {
            throw new LedgerValidationException(
                "Accounting posting command expected version is required at the production ledger append boundary.");
        }

        if (command.ActionOrigin == OperationsActionOriginDto.AuthorizedSystem)
        {
            ValidateAutomatedFillAuthority(write, command);
        }
        else if (!OperationsOriginGuard.IsHumanOperator(command.ActionOrigin))
        {
            throw new LedgerValidationException(
                "Material accounting posting commands require a human-operator action origin.",
                OperationsOriginGuard.Refusal("append material accounting posting commands"));
        }

        else if (command.AutomationGrant is not null)
            throw new LedgerValidationException("Human posting commands cannot claim automated grant authority.");

        if (string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            throw new LedgerValidationException("Accounting posting command idempotency key is required.");
        }

        if (AssetAccountingEventTypeNames.TryParse(command.SourceEventType, out _))
        {
            ValidateAssetAccountingEvidence(command);
        }
        else if (command.Evidence.Count == 0 && string.IsNullOrWhiteSpace(command.OperatorRationale))
        {
            throw new LedgerValidationException("Accounting posting command requires retained evidence or an operator rationale.");
        }

        ValidateDataProvenance(command);
        ValidateThreeWayFeeCorrection(write, command);

        if (command.Intent is AccountingPostingIntentDto.Reversal or AccountingPostingIntentDto.Rebook or AccountingPostingIntentDto.Restatement)
        {
            if (!command.SourceJournalEntryId.HasValue && !write.SourceJournalEntryId.HasValue)
            {
                throw new LedgerValidationException("Correction posting commands require source journal entry lineage.");
            }
        }

        if (RequiresApproval(command.Intent) && !preparerAttested && command.ApprovalState is not AccountingPostingApprovalStateDto.Approved and not AccountingPostingApprovalStateDto.NotRequired)
        {
            throw new LedgerValidationException("Accounting posting command requires approved or not-required reviewer state before append.");
        }

        ValidateBookContext(write, command);
        ValidateTypedAssertions(command);

        var entry = NormalizeFeeEconomicIdentity(NormalizeEntryMetadata(write.Entry, command), command);
        IntercompanyAgreementPostingGuard.ValidateShape(entry);
        if (preparerAttested && IntercompanyAgreementPostingGuard.HasReferences(entry))
            throw new LedgerValidationException("Intercompany agreement references require the standalone append transaction so authoritative agreement leases remain held through commit.");
        var normalizedWrite = write with
        {
            Entry = entry,
            CommandId = command.CommandId,
            CorrelationId = command.CorrelationId ?? write.CorrelationId,
            SourceEventId = command.SourceEventId ?? write.SourceEventId,
            SourceJournalEntryId = command.SourceJournalEntryId ?? write.SourceJournalEntryId,
            LedgerBookId = command.LedgerBookId ?? write.LedgerBookId,
            PostingKind = command.Intent == AccountingPostingIntentDto.Adjustment
                ? LedgerPostingKindDto.Adjustment
                : write.PostingKind
        };
        IntercompanyAgreementPostingGuard.ValidateAccountingDate(normalizedWrite);
        return normalizedWrite;
    }

    private static void ValidateThreeWayFeeCorrection(LedgerJournalEntryWrite write, AccountingPostingCommandDto command)
    {
        if (command.ThreeWayFeeCorrection is not { } correction)
        {
            if (command.SourceEventType == "reconciliation.missing-broker-fee")
                throw new LedgerValidationException("A reconciliation fee correction requires retained typed source evidence.");
            return;
        }
        var expectedKey = ThreeWayFeeCorrectionIdentity.Compute(correction);
        if (correction.EconomicKey != expectedKey || correction.Amount <= 0m || correction.Currency != "USD"
            || correction.FinancialAccountId == Guid.Empty || correction.LedgerBookId != command.LedgerBookId
            || command.AggregateId != correction.LedgerBookId
            || command.SourceEventId != ThreeWayFeeCorrectionIdentity.SourceEventId(correction)
            || command.IdempotencyKey != "three-way-correction:" + expectedKey
            || command.SourceEventType != "reconciliation.missing-broker-fee"
            || command.Intent != AccountingPostingIntentDto.Adjustment
            || command.ActionOrigin != OperationsActionOriginDto.HumanOperator
            || command.ApprovalState != AccountingPostingApprovalStateDto.Approved
            || string.IsNullOrWhiteSpace(correction.SourceRunId) || string.IsNullOrWhiteSpace(correction.SourceEvidenceHash)
            || command.EffectiveDate != (correction.LaterPeriodPostingDate ?? DateOnly.FromDateTime(correction.FeePostedAtUtc.UtcDateTime))
            || correction.LaterPeriodPostingDate <= DateOnly.FromDateTime(correction.FeePostedAtUtc.UtcDateTime))
            throw new LedgerValidationException("Reconciliation fee correction must retain its approved economic identity and source scope.");
        var accountId = correction.FinancialAccountId.ToString("D");
        var cash = write.Entry.Lines.Where(line => line.Account.AccountType == LedgerAccountType.Asset
            && line.Account.Name.StartsWith("Cash", StringComparison.OrdinalIgnoreCase)).ToArray();
        var expense = write.Entry.Lines.Where(line => line.Account.AccountType == LedgerAccountType.Expense).ToArray();
        if (write.Entry.Lines.Count != 2 || cash.Length != 1 || expense.Length != 1
            || cash[0].Credit != correction.Amount || expense[0].Debit != correction.Amount
            || write.Entry.Lines.Any(line => !string.Equals(line.Account.FinancialAccountId, accountId, StringComparison.OrdinalIgnoreCase)
                || line.Currency is not { TransactionCurrency: "USD", FunctionalCurrency: "USD", FxRateToFunctional: 1m }
                || line.Currency.TransactionDebit != line.Debit || line.Currency.TransactionCredit != line.Credit))
            throw new LedgerValidationException("Reconciliation fee correction requires exact same-account typed USD expense/cash legs.");
    }

    private static JournalEntry NormalizeFeeEconomicIdentity(JournalEntry entry, AccountingPostingCommandDto command)
    {
        if (command.Intent is AccountingPostingIntentDto.Reversal or AccountingPostingIntentDto.Rebook or AccountingPostingIntentDto.Restatement)
        {
            if (entry.Metadata.Tags is not { } originalTags)
                return entry;
            var retainedTags = originalTags.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var changed = retainedTags.Remove("fee.economicBookId");
            changed |= retainedTags.Remove("fee.economicAccountId");
            changed |= retainedTags.Remove("fee.externalTransactionId");
            return changed ? new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
                entry.Metadata with { Tags = retainedTags }) : entry;
        }
        if (command.SourceEventType is not ("execution.trade-fee" or "reconciliation.missing-broker-fee"))
            return entry;
        var feeId = command.ThreeWayFeeCorrection?.FeeTransactionId;
        if (feeId is null && entry.Metadata.Tags is { } original)
            original.TryGetValue("externalTransactionId", out feeId);
        var accountIds = entry.Lines.Select(line => line.Account.FinancialAccountId)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (string.IsNullOrWhiteSpace(feeId) || command.LedgerBookId is not { } bookId || bookId == Guid.Empty
            || accountIds.Length != 1 || string.IsNullOrWhiteSpace(accountIds[0]))
            throw new LedgerValidationException("A broker fee requires an exact book, financial account and stable external fee identity.");
        var tags = entry.Metadata.Tags?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in new Dictionary<string, string>
        {
            ["fee.economicBookId"] = bookId.ToString("D"),
            ["fee.economicAccountId"] = accountIds[0]!.Trim().ToUpperInvariant(),
            ["fee.externalTransactionId"] = feeId,
            ["externalTransactionId"] = feeId
        })
        {
            tags.Remove(pair.Key);
            tags.Add(pair.Key, pair.Value);
        }
        return new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
            entry.Metadata with { Tags = tags });
    }

    private static bool RequiresApproval(AccountingPostingIntentDto intent)
        => intent is not AccountingPostingIntentDto.AutomatedDraft;

    private static void ValidateAgreementTagTargets(JournalEntry entry)
    {
        if (entry.Metadata.Tags is not { } tags)
            return;
        var validKeys = entry.Lines.SelectMany(line => new[]
        {
            $"lineDimensions.{line.EntryId:N}.intercompanyAgreementId",
            $"lineDimensions.{line.EntryId:N}.intercompanyAgreementVersion",
            $"lineDimensions.{line.EntryId:N}.accountingArrangementId",
            $"lineDimensions.{line.EntryId:N}.accountingArrangementRevisionId",
            $"lineDimensions.{line.EntryId:N}.chartAccountNodeId",
            $"lineDimensions.{line.EntryId:N}.accountBindingRevisionId",
            $"lineDimensions.{line.EntryId:N}.intercompanyTransactionId"
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in tags.Keys)
            if (key.StartsWith("lineDimensions.", StringComparison.OrdinalIgnoreCase) &&
                (key.EndsWith(".intercompanyAgreementId", StringComparison.OrdinalIgnoreCase) ||
                 key.EndsWith(".intercompanyAgreementVersion", StringComparison.OrdinalIgnoreCase) ||
                 key.EndsWith(".accountingArrangementId", StringComparison.OrdinalIgnoreCase) ||
                 key.EndsWith(".accountingArrangementRevisionId", StringComparison.OrdinalIgnoreCase) ||
                 key.EndsWith(".chartAccountNodeId", StringComparison.OrdinalIgnoreCase) ||
                 key.EndsWith(".accountBindingRevisionId", StringComparison.OrdinalIgnoreCase) ||
                 key.EndsWith(".intercompanyTransactionId", StringComparison.OrdinalIgnoreCase)) && !validKeys.Contains(key))
                throw new LedgerValidationException("Agreement line-dimension tags must identify an existing journal line using its canonical line identity.");
    }

    private static void ValidateAutomatedFillAuthority(LedgerJournalEntryWrite write, AccountingPostingCommandDto command)
    {
        var grant = command.AutomationGrant
            ?? throw new LedgerValidationException("System posting requires a typed automated posting grant.");
        if (grant.GrantId == Guid.Empty || grant.Version <= 0 || string.IsNullOrWhiteSpace(grant.TenantId)
            || string.IsNullOrWhiteSpace(grant.FinancialAccountId) || string.IsNullOrWhiteSpace(grant.MappingRevision)
            || string.IsNullOrWhiteSpace(grant.PolicyId) || string.IsNullOrWhiteSpace(grant.PolicyVersion)
            || grant.SourceMode != "Synthetic" || !command.Provenance.IsNonReal()
            || command.Intent != AccountingPostingIntentDto.Originating
            || command.ApprovalState != AccountingPostingApprovalStateDto.NotRequired
            || command.ApprovalId is not null || string.IsNullOrWhiteSpace(command.Actor)
            || command.ControlledCloseAuthorizationId is not null || command.CashDividendAttestation is not null
            || command.IntercompanyFx is not null || command.BondCouponRecognition is not null
            || command.LotAmortization is not null || command.LotCorporateAction is not null
            || command.LotCapitalReturn is not null || command.LotFactorPaydown is not null
            || command.SourceEventType is not ("execution.trade-fill" or "execution.trade-commission" or "execution.trade-fee")
            || command.LedgerBookId != grant.LedgerBookId || write.LedgerBookId != grant.LedgerBookId
            || grant.LedgerBookId == Guid.Empty || command.PeriodId != grant.PeriodId || grant.PeriodId == Guid.Empty
            || write.PeriodId != grant.PeriodId || write.AccountingPolicyId != grant.PolicyId
            || write.AccountingPolicyVersion != grant.PolicyVersion
            || write.PostingKind != LedgerPostingKindDto.Originating
            || !string.Equals(write.Entry.Metadata.FinancialAccountId, grant.FinancialAccountId, StringComparison.OrdinalIgnoreCase))
            throw new LedgerValidationException("System posting exceeds its synthetic fill grant scope.");

        if (write.Entry.Lines.Any(line => !string.Equals(line.Account.FinancialAccountId, grant.FinancialAccountId, StringComparison.OrdinalIgnoreCase)
            || line.Account.AccountType is LedgerAccountType.Liability or LedgerAccountType.Equity
            || line.Currency is not { TransactionCurrency: "USD", FunctionalCurrency: "USD", FxRateToFunctional: 1m }
            || line.Currency.TransactionDebit != line.Debit || line.Currency.TransactionCredit != line.Credit))
            throw new LedgerValidationException("System fill posting requires account-scoped USD long cash-equity lines at FX 1.");

        if (command.SourceEventType is "execution.trade-commission" or "execution.trade-fee")
        {
            var expense = write.Entry.Lines.Where(line => line.Account.AccountType == LedgerAccountType.Expense && line.Debit > 0m).ToArray();
            var cash = write.Entry.Lines.Where(line => line.Account.AccountType == LedgerAccountType.Asset
                && line.Account.Symbol is null && line.Account.Name.StartsWith("Cash", StringComparison.OrdinalIgnoreCase)
                && line.Credit > 0m).ToArray();
            if (write.Entry.Lines.Count != 2 || expense.Length != 1 || cash.Length != 1 || expense[0].Debit != cash[0].Credit)
                throw new LedgerValidationException("Automatic fees must expense one exact amount against account cash.");
        }
    }

    /// <summary>
    /// Data-provenance evidence gate (fail closed): a figure whose evidence declares a simulated,
    /// seeded, or sample origin may only cross the authoritative append boundary when the posting
    /// carries the retained simulated mark (<see cref="AccountingPostingCommandDto.Provenance"/> set
    /// to a non-real value). An unmarked simulated figure is refused rather than silently posted as
    /// if it were real; a marked one is allowed and the mark is retained onto the journal metadata.
    /// </summary>
    private static void ValidateDataProvenance(AccountingPostingCommandDto command)
    {
        var declaredProvenance = command.Provenance;
        if (!Enum.IsDefined(declaredProvenance))
        {
            throw new LedgerValidationException(
                $"Accounting posting command provenance '{declaredProvenance}' is not a defined DataProvenance value.");
        }

        if (declaredProvenance.IsNonReal())
        {
            // The mark is retained via the "dataProvenance" journal tag in BuildCommandTags.
            return;
        }

        if (DeclaresSimulatedOrigin(command))
        {
            throw new LedgerValidationException(
                "Accounting posting command evidence declares a simulated, seeded, or sample origin but the " +
                "posting is marked as real. Refusing to post an unmarked simulated figure; set the command's " +
                "DataProvenance mark so the simulated origin is retained on the journal.");
        }
    }

    // The shared structured token table in DataProvenanceExtensions is the single source of
    // truth for simulated-origin markers. The explicit command Provenance mark is the primary
    // gate; this is a narrow safety net for evidence that declares a fabricated origin while
    // the posting forgot to carry the mark.

    private static bool DeclaresSimulatedOrigin(AccountingPostingCommandDto command)
    {
        foreach (var evidence in command.Evidence)
        {
            // Structured references carry the origin as a colon-delimited segment — a mark
            // priced off a synthetic random walk retains evidence like
            // "daily-close:AAPL:2026-08-18:synthetic" — so every structured evidence field is
            // scanned by segment, not just SourceSystem by whole value. Without this, a NAV
            // built entirely on fabricated closes derives provenance "real" and posts clean.
            if (CarriesSimulatedOriginToken(evidence.SourceSystem)
                || CarriesSimulatedOriginToken(evidence.EvidenceId)
                || CarriesSimulatedOriginToken(evidence.Uri)
                || CarriesSimulatedOriginToken(evidence.SourceReference))
            {
                return true;
            }
        }

        return CarriesSimulatedOriginToken(command.EconomicEvent?.SourceDomain);
    }

    private static bool CarriesSimulatedOriginToken(string? value) =>
        DataProvenanceExtensions.CarriesSimulatedOriginToken(value);

    private static void ValidateAssetAccountingEvidence(AccountingPostingCommandDto command)
    {
        if (command.EconomicEvent is null ||
            command.ProjectionLineage is null ||
            command.BookPositionId is null ||
            command.BookContext is null ||
            command.RulePackReference is null)
        {
            throw new LedgerValidationException(
                "Asset accounting postings require authoritative book, position, economic-event, projection-lineage, and rule-pack context.");
        }

        if (command.Evidence.Count == 0)
        {
            throw new LedgerValidationException(
                "Asset accounting postings require verified retained evidence; operator rationale cannot substitute for evidence.");
        }

        var invalidEvidence = new List<string>();
        foreach (var item in command.Evidence)
        {
            var evidence = new RetainedEvidenceIdentityDto(
                item.EvidenceId,
                item.Uri,
                item.ContentHash ?? string.Empty,
                item.SourceSystem,
                item.SourceReference ?? string.Empty,
                item.ReviewStatus ?? string.Empty,
                item.Reviewer ?? string.Empty,
                item.ReviewedAtUtc ?? default,
                item.EffectiveDate ?? default,
                item.EvidenceVersion ?? 0,
                item.RetainedAtUtc,
                item.RetainedBy,
                item.SubjectType ?? string.Empty,
                item.SubjectId ?? string.Empty);
            invalidEvidence.AddRange(RetainedEvidenceIdentityValidator.Validate(evidence));
        }

        if (invalidEvidence.Count > 0)
        {
            throw new LedgerValidationException(
                $"Asset accounting posting evidence is incomplete: {string.Join(" ", invalidEvidence.Distinct(StringComparer.Ordinal))}");
        }

        var eventHash = command.EconomicEvent.SourceContentHash?.Trim();
        if (string.IsNullOrWhiteSpace(eventHash) ||
            !command.Evidence.Any(item => HashesMatch(item.ContentHash, eventHash)))
        {
            throw new LedgerValidationException(
                "Asset accounting posting evidence must include the economic event source content hash.");
        }

        AssetAccountingEventTypeNames.TryParse(command.SourceEventType, out var eventKind);
        if (command.LotAmortization is { } amortization)
        {
            try
            { _ = Meridian.Contracts.Accounting.Lots.OpenLotAmortization.Project(amortization); }
            catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message); }
            if (eventKind != AssetAccountingEventKindDto.DepreciationAmortization
                || amortization.AsOfDate != command.EffectiveDate
                || amortization.ExpectedLot.SecurityId != command.EconomicEvent.SecurityId
                || amortization.ExpectedLot.BookPositionId != command.BookPositionId
                || amortization.ExpectedLot.LedgerBookId != command.LedgerBookId)
                throw new LedgerValidationException("Canonical lot amortization inputs must match the governed posting scope and date.");
        }

        if (command.LotCorporateAction is { } corporateAction)
        {
            try
            { Meridian.Contracts.Accounting.Lots.OpenLotSuccessors.Validate(corporateAction); }
            catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message); }
            if (eventKind != AssetAccountingEventKindDto.CorporateAction || command.LotAmortization is not null
                || corporateAction.Projection.EconomicEvent?.EffectiveDate != command.EffectiveDate
                || corporateAction.ExpectedLot.SecurityId != command.EconomicEvent.SecurityId
                || corporateAction.ExpectedLot.BookPositionId != command.BookPositionId
                || corporateAction.ExpectedLot.LedgerBookId != command.LedgerBookId)
                throw new LedgerValidationException("Canonical successor inputs must match the governed posting scope and date.");
        }

        if (command.LotCapitalReturn is { } capitalReturn)
        {
            try
            { _ = Meridian.Contracts.Accounting.Lots.OpenLotCapitalReturn.Project(capitalReturn); }
            catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message); }
            if (eventKind != AssetAccountingEventKindDto.CorporateAction
                || command.LotAmortization is not null || command.LotCorporateAction is not null
                || capitalReturn.Projection.EconomicEvent?.EffectiveDate != command.EffectiveDate
                || capitalReturn.ExpectedLot.SecurityId != command.EconomicEvent.SecurityId
                || capitalReturn.ExpectedLot.BookPositionId != command.BookPositionId
                || capitalReturn.ExpectedLot.LedgerBookId != command.LedgerBookId)
                throw new LedgerValidationException("Canonical capital-return inputs must match the governed posting scope and date.");
        }

        if (command.LotFactorPaydown is { } factorPaydown)
        {
            try
            { _ = Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydown.Project(factorPaydown); }
            catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message); }
            if (eventKind != AssetAccountingEventKindDto.CorporateAction
                || command.LotAmortization is not null || command.LotCorporateAction is not null || command.LotCapitalReturn is not null
                || factorPaydown.EconomicEvent.EffectiveDate != command.EffectiveDate
                || factorPaydown.Scope.SecurityId != command.EconomicEvent.SecurityId
                || factorPaydown.Scope.BookPositionId != command.BookPositionId
                || factorPaydown.Scope.LedgerBookId != command.LedgerBookId)
                throw new LedgerValidationException("Canonical factor-paydown inputs must match the governed posting scope and date.");
        }

        if (command.Evidence.Any(item => item.EffectiveDate != command.EffectiveDate
            && (item.Kind != AccountingPostingEvidenceKindDto.Source || !AssetAccountingEvidenceSubjects.MatchesEventEvidenceDate(
            eventKind, command.EffectiveDate, command.EconomicEvent.SecurityId ?? Guid.Empty,
            command.LotAmortization?.Security.Version ?? 0,
            new RetainedEvidenceIdentityDto(item.EvidenceId, item.Uri, item.ContentHash!, item.SourceSystem,
                item.SourceReference!, item.ReviewStatus!, item.Reviewer!, item.ReviewedAtUtc!.Value,
                item.EffectiveDate!.Value, item.EvidenceVersion!.Value, item.RetainedAtUtc, item.RetainedBy,
                item.SubjectType!, item.SubjectId!),
            command.LotAmortization, requireInstruction: true, corporateAction: command.LotCorporateAction,
            capitalReturn: command.LotCapitalReturn, factorPaydown: command.LotFactorPaydown,
            couponRecognition: command.BondCouponRecognition))))
        {
            throw new LedgerValidationException(
                "Asset accounting posting evidence effective date must match the economic event effective date.");
        }
    }

    private static bool HashesMatch(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) &&
           !string.IsNullOrWhiteSpace(right) &&
           string.Equals(
               NormalizeSha256(left),
               NormalizeSha256(right),
               StringComparison.OrdinalIgnoreCase);

    private static string NormalizeSha256(string value)
        => value.Trim().StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? value.Trim()["sha256:".Length..]
            : value.Trim();

    private static void ValidateBookContext(
        LedgerJournalEntryWrite write,
        AccountingPostingCommandDto command)
    {
        if (command.BookContext is not { } context)
        {
            if (RequiresAuthoritativeBookContext(command))
            {
                throw new LedgerValidationException(
                    "Typed accounting posting commands require authoritative book context before append.");
            }

            return;
        }

        var writeBookId = command.LedgerBookId ?? write.LedgerBookId;
        if (writeBookId != context.LedgerBookId)
        {
            throw new LedgerValidationException(
                "Accounting posting command book context ledger book must match the ledger write book.");
        }

        if (context.PeriodId != write.PeriodId)
        {
            throw new LedgerValidationException(
                "Accounting posting command book context period must match the ledger write period.");
        }

        if (context.AccountingBasis != write.AccountingBasis)
        {
            throw new LedgerValidationException(
                "Accounting posting command book context basis must match the ledger write accounting basis.");
        }

        if (!string.Equals(
                context.AccountingPolicyId?.Trim(),
                write.AccountingPolicyId?.Trim(),
                StringComparison.Ordinal) ||
            !string.Equals(
                context.AccountingPolicyVersion?.Trim(),
                write.AccountingPolicyVersion?.Trim(),
                StringComparison.Ordinal))
        {
            throw new LedgerValidationException(
                "Accounting posting command book context policy must match the ledger write accounting policy and version.");
        }
    }

    private static bool RequiresAuthoritativeBookContext(AccountingPostingCommandDto command)
        => command.BookPositionId.HasValue ||
           command.EconomicEvent is not null ||
           command.ProjectionLineage is not null ||
           command.RulePackReference is not null;

    private static void ValidateTypedAssertions(AccountingPostingCommandDto command)
    {
        if (command.EconomicEvent is { } economicEvent)
        {
            if (command.SourceEventId != economicEvent.EventId ||
                !string.Equals(command.SourceEventType?.Trim(), economicEvent.EventType.Trim(), StringComparison.OrdinalIgnoreCase) ||
                command.EffectiveDate != economicEvent.EffectiveDate)
            {
                throw new LedgerValidationException("Typed economic-event identity must match the accounting posting command source event.");
            }

            if (command.BookPositionId.HasValue && economicEvent.BookPositionId != command.BookPositionId)
            {
                throw new LedgerValidationException("Typed economic-event book position must match the accounting posting command book position.");
            }
        }

        if (command.ProjectionLineage is { } lineage)
        {
            if (command.EconomicEvent is null || lineage.TriggerEvent.EventId != command.EconomicEvent.EventId)
            {
                throw new LedgerValidationException("Projection lineage trigger must match the typed economic event.");
            }

            if (command.BookPositionId.HasValue &&
                (lineage.BookPositionId != command.BookPositionId ||
                 lineage.TriggerEvent.BookPositionId != command.BookPositionId))
            {
                throw new LedgerValidationException("Projection lineage book position must match the accounting posting command book position.");
            }
        }
    }

    private static JournalEntry NormalizeEntryMetadata(JournalEntry entry, AccountingPostingCommandDto command)
    {
        var metadata = entry.Metadata;
        var treasury = command.TreasuryContext;
        var evidence = command.Evidence
            .Select(static item => new JournalEvidenceReference(
                item.EvidenceId,
                item.Uri,
                item.Kind.ToString(),
                item.SourceSystem,
                item.RetainedAtUtc,
                item.RetainedBy,
                item.SubjectId,
                item.ContentHash,
                item.Description,
                item.SourceReference,
                item.ReviewStatus,
                item.Reviewer,
                item.ReviewedAtUtc,
                item.EffectiveDate,
                item.EvidenceVersion,
                item.SubjectType))
            .ToArray();
        var typedSecurityId = command.EconomicEvent?.SecurityId;
        if (metadata.SecurityId.HasValue && typedSecurityId.HasValue && metadata.SecurityId != typedSecurityId)
        {
            throw new LedgerValidationException("Journal metadata Security Master identity conflicts with the accounting posting command economic event.");
        }

        var sourceTags = metadata.Tags?.Where(pair => !pair.Key.Equals("automation.actionOrigin", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var tags = MergeCommandTags(sourceTags, BuildCommandTags(command));

        var normalizedMetadata = metadata with
        {
            PreparerAttestation = command.CashDividendAttestation,
            SecurityId = metadata.SecurityId ?? typedSecurityId,
            EffectiveDate = metadata.EffectiveDate ?? treasury?.EffectiveDate ?? command.EffectiveDate,
            LedgerBook = FirstText(metadata.LedgerBook, command.LedgerBookId?.ToString("D")),
            IdempotencyKey = FirstText(metadata.IdempotencyKey, treasury?.IdempotencyKey, command.IdempotencyKey),
            FundEventId = FirstText(metadata.FundEventId, treasury?.FundEventId),
            FundEventType = FirstText(metadata.FundEventType, treasury?.FundEventType),
            CapitalAccountId = FirstText(metadata.CapitalAccountId, treasury?.CapitalAccountId),
            InvestorId = FirstText(metadata.InvestorId, treasury?.InvestorId),
            PaymentIntentId = FirstText(metadata.PaymentIntentId, treasury?.PaymentIntentId),
            SettlementReference = FirstText(metadata.SettlementReference, treasury?.SettlementReference),
            EvidenceReferences = MergeEvidence(metadata.EvidenceReferences, evidence),
            Tags = tags
        };

        return NormalizePostingLines(new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description,
            entry.Lines, normalizedMetadata), command);
    }

    /// <summary>Resolves typed journal dimensions for a pending preview or an approved append, without granting posting authority.</summary>
    public static JournalEntry NormalizePostingLines(JournalEntry entry, AccountingPostingCommandDto command)
    {
        var lines = NormalizeLineDimensions(entry.Lines, entry.Metadata.Tags, command.EconomicEvent?.SecurityId,
            command.BookPositionId ?? command.EconomicEvent?.BookPositionId, command.LotCorporateAction);
        return ReferenceEquals(lines, entry.Lines)
            ? entry
            : new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, lines, entry.Metadata);
    }

    private static IReadOnlyDictionary<string, string> BuildCommandTags(AccountingPostingCommandDto command)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["postingCommandId"] = command.CommandId.ToString("D"),
            ["approvalState"] = command.ApprovalState.ToString(),
            [PostingCommandFingerprintTag] = ComputePostingCommandFingerprint(command)
        };

        if (command.ActionOrigin == OperationsActionOriginDto.AuthorizedSystem)
            tags["automation.actionOrigin"] = command.ActionOrigin.ToString();
        AddTag(tags, "approvalId", command.ApprovalId);
        if (command.CashDividendAttestation is { } preparer)
        {
            tags["decisionKind"] = preparer.Receipt.DecisionKind;
            tags["attestationReceiptRef"] = PreparerAttestationApprovalBoundary.ReceiptReference(preparer.Receipt.AttestationId);
            tags["attestationId"] = preparer.Receipt.AttestationId.ToString("D");
            tags["attestedBy"] = preparer.Receipt.AttestedBy;
            tags["declarationId"] = preparer.Receipt.DeclarationId.ToString("D");
            tags["declarationRevision"] = preparer.Receipt.DeclarationRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tags["policyVersion"] = preparer.Receipt.PolicyVersion;
            tags["policyHash"] = preparer.Receipt.PolicyHash;
        }
        AddTag(tags, PostingActorTag, command.Actor);
        if (!string.IsNullOrWhiteSpace(command.Actor))
            tags[PostingActorAttributionTag] = PostingActorAttributionVersion;
        AddTag(tags, "dataProvenance", command.Provenance.Label());
        AddTag(tags, "sourceEventId", (command.EconomicEvent?.EventId ?? command.SourceEventId)?.ToString("D"));
        AddTag(tags, "sourceEventType", command.EconomicEvent?.EventType ?? command.SourceEventType);
        AddTag(tags, "sourceEventVersion", command.EconomicEvent?.EventVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddTag(tags, "sourceEventDomain", command.EconomicEvent?.SourceDomain);
        AddTag(tags, "sourceEventEntityId", command.EconomicEvent?.SourceEntityId);
        AddTag(tags, "sourceEventContentHash", command.EconomicEvent?.SourceContentHash);
        AddTag(tags, "securityId", command.EconomicEvent?.SecurityId?.ToString("D"));
        AddTag(tags, "bookPositionId", (command.BookPositionId ?? command.EconomicEvent?.BookPositionId)?.ToString("D"));
        AddTag(tags, "projectionRunId", command.ProjectionLineage?.ProjectionRunId.ToString("D"));
        AddTag(tags, "projectionEventId", command.ProjectionLineage?.ProjectionEventId?.ToString("D"));
        AddTag(tags, "projectionModelKey", command.ProjectionLineage?.ModelKey);
        AddTag(tags, "projectionModelVersion", command.ProjectionLineage?.ModelVersion);
        AddTag(tags, "projectionEngineVersion", command.ProjectionLineage?.EngineVersion);
        AddTag(tags, "projectionScenario", command.ProjectionLineage?.Scenario);
        AddTag(tags, "rulePackId", command.RulePackReference?.RulePackId);
        AddTag(tags, "rulePackVersion", command.RulePackReference?.RulePackVersion);
        AddTag(tags, "selectedRuleId", command.RulePackReference?.SelectedRuleId);
        AddTag(tags, "selectedRuleVersion", command.RulePackReference?.SelectedRuleVersion);
        return tags;
    }

    internal static string ComputePostingCommandFingerprint(AccountingPostingCommandDto command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var element = JsonSerializer.SerializeToElement(
            command,
            AccountingPostingCommandFingerprintJsonContext.Default.AccountingPostingCommandDto);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonicalJson(writer, element);
        }

        return $"sha256:{Sha256Digest.Compute(stream.ToArray())}";
    }

    private static void WriteCanonicalJson(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element
                             .EnumerateObject()
                             .OrderBy(static property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalJson(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJson(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new LedgerValidationException(
                    $"Accounting posting command contains unsupported JSON value kind '{element.ValueKind}'.");
        }
    }

    private static void AddTag(IDictionary<string, string> tags, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            tags[key] = value.Trim();
        }
    }

    /// <summary>Unversioned legacy metadata never supplies command actor attribution.</summary>
    public static string? ReadRetainedPostingActor(JournalEntryMetadata metadata)
    {
        var tags = new Dictionary<string, string>(metadata.Tags ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        if (!tags.TryGetValue(PostingActorAttributionTag, out var version))
            return null;
        if (!string.Equals(version, PostingActorAttributionVersion, StringComparison.Ordinal) ||
            !tags.TryGetValue(PostingActorTag, out var actor) || string.IsNullOrWhiteSpace(actor))
            throw new LedgerValidationException("Retained posting actor attribution is incomplete or unsupported.");
        return actor.Trim();
    }

    private static IReadOnlyDictionary<string, string> MergeCommandTags(
        IReadOnlyDictionary<string, string>? existing,
        IReadOnlyDictionary<string, string> commandOwned)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (existing is not null)
        {
            foreach (var pair in existing)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        foreach (var pair in commandOwned)
        {
            if (merged.TryGetValue(pair.Key, out var current) &&
                !string.Equals(current?.Trim(), pair.Value, StringComparison.OrdinalIgnoreCase))
            {
                throw new LedgerValidationException(
                    $"Journal metadata tag '{pair.Key}' conflicts with the accounting posting command.");
            }

            merged[pair.Key] = pair.Value;
        }

        return merged;
    }

    private static IReadOnlyList<LedgerEntry> NormalizeLineDimensions(
        IReadOnlyList<LedgerEntry> lines,
        IReadOnlyDictionary<string, string>? tags,
        Guid? typedInstrumentId,
        Guid? typedPositionId,
        Meridian.Contracts.Accounting.Lots.OpenLotSuccessorInstructionDto? corporateAction)
    {
        if ((tags is null || tags.Count == 0) &&
            !typedInstrumentId.HasValue &&
            !typedPositionId.HasValue)
        {
            return lines;
        }

        LedgerEntry[]? normalized = null;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var dimensions = line.Dimensions ??
                (tags is null ? null : BuildLineDimensions(line.EntryId, tags));
            if (tags is not null)
            {
                var prefix = $"lineDimensions.{line.EntryId:N}.";
                var agreementId = ReadAgreementId(tags, prefix);
                var agreementVersion = ReadAgreementVersion(tags, prefix);
                if ((agreementId.HasValue && dimensions?.IntercompanyAgreementId is { } retainedId && retainedId != agreementId) ||
                    (agreementVersion.HasValue && dimensions?.IntercompanyAgreementVersion is { } retainedVersion && retainedVersion != agreementVersion))
                    throw new LedgerValidationException("Agreement line-dimension tags conflict with the explicit journal dimensions.");
                if (agreementId.HasValue || agreementVersion.HasValue)
                    dimensions = (dimensions ?? new LedgerLineDimensionSet()) with
                    {
                        IntercompanyAgreementId = agreementId ?? dimensions?.IntercompanyAgreementId,
                        IntercompanyAgreementVersion = agreementVersion ?? dimensions?.IntercompanyAgreementVersion
                    };
                var arrangementId = OperationalDimension(tags, prefix, "accountingArrangementId", dimensions?.AccountingArrangementId);
                var arrangementRevisionId = OperationalDimension(tags, prefix, "accountingArrangementRevisionId", dimensions?.AccountingArrangementRevisionId);
                var nodeId = OperationalDimension(tags, prefix, "chartAccountNodeId", dimensions?.ChartAccountNodeId);
                var bindingRevisionId = OperationalDimension(tags, prefix, "accountBindingRevisionId", dimensions?.AccountBindingRevisionId);
                var transactionId = OperationalDimension(tags, prefix, "intercompanyTransactionId", dimensions?.IntercompanyTransactionId);
                if (arrangementId is not null || arrangementRevisionId is not null || nodeId is not null || bindingRevisionId is not null || transactionId is not null)
                    dimensions = (dimensions ?? new LedgerLineDimensionSet()) with
                    {
                        AccountingArrangementId = arrangementId,
                        AccountingArrangementRevisionId = arrangementRevisionId,
                        ChartAccountNodeId = nodeId,
                        AccountBindingRevisionId = bindingRevisionId,
                        IntercompanyTransactionId = transactionId
                    };
            }

            var isReviewedSuccessor = corporateAction is not null && corporateAction.Successors.Any(target =>
                target.Lot.SecurityId == dimensions?.InstrumentId && target.Lot.BookPositionId == dimensions?.PositionId);
            if (dimensions?.InstrumentId is Guid instrumentId &&
                typedInstrumentId.HasValue &&
                instrumentId != typedInstrumentId.Value && !isReviewedSuccessor)
            {
                throw new LedgerValidationException(
                    $"Ledger line '{line.EntryId:D}' instrument dimension conflicts with the typed economic event.");
            }

            if (dimensions?.PositionId is Guid positionId &&
                typedPositionId.HasValue &&
                positionId != typedPositionId.Value && !isReviewedSuccessor)
            {
                throw new LedgerValidationException(
                    $"Ledger line '{line.EntryId:D}' position dimension conflicts with the typed book position.");
            }

            var normalizedDimensions = dimensions;
            if (typedInstrumentId.HasValue || typedPositionId.HasValue)
            {
                normalizedDimensions = (dimensions ?? new LedgerLineDimensionSet()) with
                {
                    InstrumentId = dimensions?.InstrumentId ?? typedInstrumentId,
                    PositionId = dimensions?.PositionId ?? typedPositionId
                };
            }

            if (normalizedDimensions is null)
            {
                continue;
            }

            normalized ??= [.. lines];
            normalized[index] = new LedgerEntry(
                line.EntryId,
                line.JournalEntryId,
                line.Timestamp,
                line.Account,
                line.Debit,
                line.Credit,
                line.Description,
                normalizedDimensions,
                // Carried, not defaulted. This rebuild exists to normalize dimensions; dropping
                // the leg's currency here discarded the transaction currency, both
                // transaction-side amounts, and the FX rate on the way to the store, because
                // every posting that reaches this path has dimensions and therefore gets rebuilt.
                line.Currency)
            {
                Memo = line.Memo,
                ChartAccount = line.ChartAccount
            };
        }

        return normalized ?? lines;
    }

    private static LedgerLineDimensionSet? BuildLineDimensions(
        Guid lineEntryId,
        IReadOnlyDictionary<string, string> tags)
    {
        var prefix = $"lineDimensions.{lineEntryId:N}.";
        var externalGlDimensions = tags
            .Where(pair => pair.Key.StartsWith(prefix + "externalGl.", StringComparison.OrdinalIgnoreCase))
            .Select(pair => new
            {
                Key = NormalizeOptional(pair.Key[(prefix.Length + "externalGl.".Length)..]),
                Value = NormalizeOptional(pair.Value)
            })
            .Where(pair => pair.Key is not null && pair.Value is not null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(pair => pair.Key!, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);

        var dimensions = new LedgerLineDimensionSet(
            FundId: GetLineDimensionTag(tags, prefix, "fundId"),
            EntityId: GetLineDimensionTag(tags, prefix, "entityId"),
            SleeveId: GetLineDimensionTag(tags, prefix, "sleeveId"),
            StrategyId: GetLineDimensionTag(tags, prefix, "strategyId"),
            InvestorId: GetLineDimensionTag(tags, prefix, "investorId"),
            CapitalAccountId: GetLineDimensionTag(tags, prefix, "capitalAccountId"),
            InstrumentId: GetLineDimensionGuidTag(tags, prefix, "instrumentId"),
            TaxLotId: GetLineDimensionTag(tags, prefix, "taxLotId"),
            CostCenterId: GetLineDimensionTag(tags, prefix, "costCenterId"),
            CounterpartyId: GetLineDimensionTag(tags, prefix, "counterpartyId"),
            ExternalGlDimensions: externalGlDimensions,
            OrganizationId: GetLineDimensionTag(tags, prefix, "organizationId"),
            PortfolioId: GetLineDimensionTag(tags, prefix, "portfolioId"),
            BookId: GetLineDimensionTag(tags, prefix, "bookId"),
            AccountId: GetLineDimensionTag(tags, prefix, "accountId"),
            CustomerId: GetLineDimensionTag(tags, prefix, "customerId"),
            VendorId: GetLineDimensionTag(tags, prefix, "vendorId"),
            ProjectId: GetLineDimensionTag(tags, prefix, "projectId"))
        {
            PositionId = GetLineDimensionGuidTag(tags, prefix, "positionId"),
            AccountingArrangementId = GetLineDimensionTag(tags, prefix, "accountingArrangementId"),
            AccountingArrangementRevisionId = GetLineDimensionTag(tags, prefix, "accountingArrangementRevisionId"),
            ChartAccountNodeId = GetLineDimensionTag(tags, prefix, "chartAccountNodeId"),
            AccountBindingRevisionId = GetLineDimensionTag(tags, prefix, "accountBindingRevisionId"),
            IntercompanyTransactionId = GetLineDimensionTag(tags, prefix, "intercompanyTransactionId"),
            IntercompanyAgreementId = ReadAgreementId(tags, prefix),
            IntercompanyAgreementVersion = ReadAgreementVersion(tags, prefix)
        };

        return HasAnyLineDimension(dimensions) ? dimensions : null;
    }

    private static string? GetLineDimensionTag(
        IReadOnlyDictionary<string, string> tags,
        string prefix,
        string field)
        => tags.TryGetValue(prefix + field, out var value) ? NormalizeOptional(value) : null;

    private static string? OperationalDimension(IReadOnlyDictionary<string, string> tags, string prefix, string field, string? retained)
    {
        var supplied = GetLineDimensionTag(tags, prefix, field);
        if (supplied is not null && retained is not null && !string.Equals(supplied, retained, StringComparison.Ordinal))
            throw new LedgerValidationException("Accounting profile line-dimension tags conflict with the explicit journal dimensions.");
        return supplied ?? retained;
    }

    private static Guid? GetLineDimensionGuidTag(
        IReadOnlyDictionary<string, string> tags,
        string prefix,
        string field)
    {
        var value = GetLineDimensionTag(tags, prefix, field);
        if (value is null)
        {
            return null;
        }

        if (Guid.TryParse(value, out var parsed))
        {
            return parsed;
        }

        throw new LedgerValidationException($"Line dimension '{field}' must be a valid GUID.");
    }

    private static bool HasAnyLineDimension(LedgerLineDimensionSet dimensions)
        => !string.IsNullOrWhiteSpace(dimensions.FundId)
           || !string.IsNullOrWhiteSpace(dimensions.EntityId)
           || !string.IsNullOrWhiteSpace(dimensions.SleeveId)
           || !string.IsNullOrWhiteSpace(dimensions.StrategyId)
           || !string.IsNullOrWhiteSpace(dimensions.InvestorId)
           || !string.IsNullOrWhiteSpace(dimensions.CapitalAccountId)
           || dimensions.InstrumentId.HasValue
           || dimensions.PositionId.HasValue
           || !string.IsNullOrWhiteSpace(dimensions.AccountingArrangementId)
           || !string.IsNullOrWhiteSpace(dimensions.AccountingArrangementRevisionId)
           || !string.IsNullOrWhiteSpace(dimensions.ChartAccountNodeId)
           || !string.IsNullOrWhiteSpace(dimensions.AccountBindingRevisionId)
           || !string.IsNullOrWhiteSpace(dimensions.IntercompanyTransactionId)
           || dimensions.IntercompanyAgreementId.HasValue
           || dimensions.IntercompanyAgreementVersion.HasValue
           || !string.IsNullOrWhiteSpace(dimensions.TaxLotId)
           || !string.IsNullOrWhiteSpace(dimensions.CostCenterId)
           || !string.IsNullOrWhiteSpace(dimensions.CounterpartyId)
           || dimensions.ExternalGlDimensions.Count > 0
           || !string.IsNullOrWhiteSpace(dimensions.OrganizationId)
           || !string.IsNullOrWhiteSpace(dimensions.PortfolioId)
           || !string.IsNullOrWhiteSpace(dimensions.BookId)
           || !string.IsNullOrWhiteSpace(dimensions.AccountId)
           || !string.IsNullOrWhiteSpace(dimensions.CustomerId)
           || !string.IsNullOrWhiteSpace(dimensions.VendorId)
           || !string.IsNullOrWhiteSpace(dimensions.ProjectId);

    private static Guid? ReadAgreementId(IReadOnlyDictionary<string, string> tags, string prefix)
    {
        try
        { return LedgerAgreementDimensions.ReadId(tags, prefix); }
        catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message, exception); }
    }

    private static int? ReadAgreementVersion(IReadOnlyDictionary<string, string> tags, string prefix)
    {
        try
        { return LedgerAgreementDimensions.ReadVersion(tags, prefix); }
        catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message, exception); }
    }

    private static IReadOnlyList<JournalEvidenceReference> MergeEvidence(
        IReadOnlyList<JournalEvidenceReference> existing,
        IReadOnlyList<JournalEvidenceReference> additional)
    {
        if (additional.Count == 0)
        {
            return existing;
        }

        return existing
            .Concat(additional)
            .GroupBy(static item => item.EvidenceId, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();
    }

    private static string? FirstText(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
