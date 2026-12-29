using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    private async Task<IAsyncDisposable?> AcquireConsolidationAuthorityAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, LedgerJournalEntryWrite entry, CancellationToken ct)
    {
        var evidence = ConsolidationPostingEvidenceGuard.Validate(entry);
        if (evidence is null)
            return null;
        var authority = _consolidationAuthority?.Invoke()
            ?? throw new LedgerValidationException("Authoritative consolidation ownership and policy validation is unavailable; posting is blocked.");

        // Protect both retained books and absent competing book mappings. The independently
        // configured ownership store and policy provider retain their own locks in the lease.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"lock table {Qualified("ledger_books")} in share mode;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        try
        {
            return await authority.AcquireValidatedLeaseAsync(evidence, ct).ConfigureAwait(false)
                ?? throw new LedgerValidationException("Consolidation authority did not retain its validation lease.");
        }
        catch (InvalidOperationException exception)
        {
            throw new LedgerValidationException(exception.Message);
        }
    }

    private async Task ValidateCurrentConsolidationSourcesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, LedgerJournalEntryWrite entry,
        CancellationToken ct)
    {
        var evidence = ConsolidationPostingEvidenceGuard.Validate(entry);
        if (evidence is null)
            return;

        await ValidateConsolidationReportingRouteUnderAuditAsync(connection, transaction, evidence, ct).ConfigureAwait(false);

        // The ledger audit head is already locked. All supported journal append paths take that
        // lock, so a source/correction cannot commit between this check and the elimination.
        // READ COMMITTED sees the preceding writer; SERIALIZABLE retries the whole transaction
        // if its snapshot predates a concurrent audit-head change.
        await using (var future = connection.CreateCommand())
        {
            future.Transaction = transaction;
            future.CommandText = $"""
                select exists(
                    select 1 from {Qualified("journal_entries")} je
                    join {Qualified("accounting_periods")} p on p.period_id = je.period_id
                    where p.ledger_book_id = @book
                      and coalesce(nullif(btrim(je.metadata ->> 'effectiveDate'), ''),
                          to_char(je.occurred_at at time zone 'UTC', 'YYYY-MM-DD')) > @as_of);
                """;
            future.Parameters.AddWithValue("book", evidence.Request.EliminationBookId);
            future.Parameters.AddWithValue("as_of", evidence.Request.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if ((bool)(await future.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
                throw new LedgerValidationException(
                    "A later-dated elimination is already posted; backdated consolidation would change an established cumulative overlay. Rerun at the latest elimination date and obtain renewed review.");
        }

        foreach (var version in evidence.BookVersions.OrderBy(item => item.LedgerBookId))
        {
            await EnsureTenantRowAsync(connection, transaction, "ledger_books", "ledger_book_id",
                version.LedgerBookId, false, ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                select count(je.journal_entry_id)::integer, coalesce(max(je.global_sequence), 0),
                       exists(select 1 from {Qualified("ledger_books")} b where b.ledger_book_id = @book)
                from {Qualified("journal_entries")} je
                join {Qualified("accounting_periods")} p on p.period_id = je.period_id
                where p.ledger_book_id = @book
                  and coalesce(nullif(btrim(je.metadata ->> 'effectiveDate'), ''),
                      to_char(je.occurred_at at time zone 'UTC', 'YYYY-MM-DD')) <= @as_of;
                """;
            command.Parameters.AddWithValue("book", version.LedgerBookId);
            command.Parameters.AddWithValue("as_of", evidence.Request.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || !reader.GetBoolean(2)
                || reader.GetInt32(0) != version.JournalCount || reader.GetInt64(1) != version.MaxSequence)
                throw new LedgerValidationException(
                    "Consolidation source balances or posted eliminations changed after review; rerun consolidation and obtain renewed review.");
        }
    }
    private async Task ValidateConsolidationReportingRouteUnderAuditAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, ConsolidationEvidenceDto evidence, CancellationToken ct)
    {
        // Two empty replacement books can be previewed concurrently. Recheck the complete root
        // under the append audit head so only the first untransitioned book can acquire history.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            select exists(
                select 1 from {Qualified("ledger_books")} current_book
                join {Qualified("ledger_books")} other on other.fund_profile_id=current_book.fund_profile_id
                    and other.fund_structure_node_id=current_book.fund_structure_node_id
                    and other.fund_structure_node_kind='Fund' and other.accounting_basis='Primary'
                    and other.ledger_book_id<>current_book.ledger_book_id
                    and other.tenant_id is not distinct from current_book.tenant_id
                where current_book.ledger_book_id=@book
                  and exists(select 1 from {Qualified("journal_entries")} je
                    join {Qualified("accounting_periods")} p on p.period_id=je.period_id
                    where p.ledger_book_id=other.ledger_book_id
                      and ((je.metadata->'tags') ? 'consolidation.evidence'
                        or coalesce(je.metadata->>'idempotencyKey','') like 'consolidation:%'))
                  and not exists(select 1 from {Qualified("consolidation_transition_receipts")} future_route
                    where future_route.new_book_id=other.ledger_book_id and future_route.organization_id=@organization
                      and future_route.ownership_root_id=@root and future_route.cutover_date>@as_of
                      and lower(future_route.tenant_id)=lower(coalesce(current_book.tenant_id,@tenant)))
                  and not exists(select 1 from {Qualified("consolidation_transition_receipts")} r
                    where r.previous_book_id=other.ledger_book_id and r.organization_id=@organization
                      and r.ownership_root_id=@root and r.cutover_date<=@as_of
                      and lower(r.tenant_id)=lower(coalesce(current_book.tenant_id,@tenant))));
            """;
        command.Parameters.AddWithValue("book", evidence.Request.EliminationBookId);
        command.Parameters.AddWithValue("organization", evidence.Request.OrganizationId);
        command.Parameters.AddWithValue("root", evidence.Request.OwnershipRootId);
        command.Parameters.AddWithValue("as_of", evidence.Request.AsOf);
        command.Parameters.AddWithValue("tenant", ResolveCallerTenant() ?? string.Empty);
        if ((bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            throw new LedgerValidationException("Another established reporting book is active for this root; approve an explicit reporting cutover before posting a replacement overlay.");
    }

}

/// <summary>Reserved evidence is checked even when a caller bypasses the workbench.</summary>
public static class ConsolidationPostingEvidenceGuard
{
    private static readonly JsonSerializerOptions EvidenceJsonOptions = new(JsonSerializerDefaults.Web);

    public static ConsolidationEvidenceDto? Validate(LedgerJournalEntryWrite write)
    {
        var tags = write.Entry.Metadata.Tags;
        var hasEvidence = tags?.TryGetValue("consolidation.evidence", out _) == true;
        var hasDigest = tags?.TryGetValue("consolidation.digest", out _) == true;
        var isReserved = write.PostingCommand?.IdempotencyKey?.Trim()
            .StartsWith("consolidation:", StringComparison.OrdinalIgnoreCase) == true
            || write.Entry.Metadata.IdempotencyKey?.Trim()
                .StartsWith("consolidation:", StringComparison.OrdinalIgnoreCase) == true;
        if (!hasEvidence && !hasDigest && !isReserved)
            return null;

        if (write.PostingCommand is not { ApprovalState: AccountingPostingApprovalStateDto.Approved } command
            || string.IsNullOrWhiteSpace(command.ApprovalId))
            throw new LedgerValidationException("Consolidation eliminations require explicit accounting approval before append.");

        if (!hasEvidence || !hasDigest
            || string.IsNullOrWhiteSpace(tags!["consolidation.evidence"])
            || string.IsNullOrWhiteSpace(tags["consolidation.digest"]))
            throw new LedgerValidationException("Consolidation eliminations require retained reviewed source evidence and its digest.");

        var json = tags["consolidation.evidence"];
        var digest = Sha256Digest.ComputeUtf8(json);
        if (!Sha256Digest.FixedEquals(digest, tags["consolidation.digest"]))
            throw new LedgerValidationException("Consolidation source evidence digest does not match the reviewed payload.");

        ConsolidationEvidenceDto evidence;
        try
        {
            evidence = JsonSerializer.Deserialize<ConsolidationEvidenceDto>(json, EvidenceJsonOptions)
                ?? throw new JsonException("Consolidation evidence is null.");
        }
        catch (JsonException)
        {
            throw new LedgerValidationException("Consolidation reviewed source evidence is invalid.");
        }

        if (evidence.Request is null || evidence.Request.OrganizationId == Guid.Empty
            || evidence.Request.OwnershipRootId == Guid.Empty
            || evidence.Request.EliminationBookId != (write.LedgerBookId ?? command.LedgerBookId)
            || evidence.Request.PeriodId != write.PeriodId || evidence.Request.AsOf != command.EffectiveDate
            || (write.Entry.Metadata.EffectiveDate.HasValue && write.Entry.Metadata.EffectiveDate != evidence.Request.AsOf)
            || (command.TreasuryContext?.EffectiveDate is { } treasuryDate && treasuryDate != evidence.Request.AsOf)
            || string.IsNullOrWhiteSpace(evidence.ScopeKey) || string.IsNullOrWhiteSpace(evidence.SourceFingerprint)
            || string.IsNullOrWhiteSpace(evidence.PerimeterFingerprint) || string.IsNullOrWhiteSpace(evidence.RuleVersion))
            throw new LedgerValidationException("Consolidation reviewed evidence must match the posting book, period and effective date.");

        if (!string.Equals(write.RuleId, "consolidation.receivable-payable", StringComparison.Ordinal)
            || !ConsolidationRuleVersions.IsKnown(evidence.RuleVersion)
            || !string.Equals(write.RuleVersion, evidence.RuleVersion, StringComparison.Ordinal)
            || (command.RulePackReference?.SelectedRuleId is { } selectedRuleId
                && !string.Equals(selectedRuleId, write.RuleId, StringComparison.Ordinal))
            || (command.RulePackReference?.SelectedRuleVersion is { } selectedRuleVersion
                && !string.Equals(selectedRuleVersion, evidence.RuleVersion, StringComparison.Ordinal)))
            throw new LedgerValidationException("Consolidation posting rule lineage must match the reviewed receivable/payable rule w10-v1.");

        var expectedBooks = evidence.RuleVersion == "w10-v1" ? 3 :
            evidence.EntityIds is { Count: >= 2 } entities && entities.Distinct(StringComparer.Ordinal).Count() == entities.Count
                ? entities.Count + 1 : 0;
        if (expectedBooks < 3 || evidence.BookVersions is null || evidence.BookVersions.Count != expectedBooks
            || evidence.BookVersions.Any(item => item is null || item.LedgerBookId == Guid.Empty
                || item.JournalCount < 0 || item.MaxSequence < 0 || (item.JournalCount == 0) != (item.MaxSequence == 0))
            || evidence.BookVersions.Select(item => item.LedgerBookId).Distinct().Count() != expectedBooks
            || !evidence.BookVersions.Any(item => item.LedgerBookId == evidence.Request.EliminationBookId))
            throw new LedgerValidationException("Consolidation requires reviewed versions for both source books and the elimination book.");

        if (evidence.PriorPostedJournalIds is null
            || evidence.PriorPostedJournalIds.Any(id => id == Guid.Empty)
            || evidence.PriorPostedJournalIds.Distinct().Count() != evidence.PriorPostedJournalIds.Count
            || (evidence.PriorPostedJournalIds.Count > 0
                && (!command.SourceJournalEntryId.HasValue
                    || !evidence.PriorPostedJournalIds.Contains(command.SourceJournalEntryId.Value))))
            throw new LedgerValidationException("Consolidation corrections require linked prior posted elimination evidence.");

        if (evidence.PriorPostedJournalIds.Count > 0)
        {
            // The shared normalizer promotes Adjustment intent to Adjustment posting kind.
            // Workbench corrections use Rebook intent and explicitly retain that posting kind.
            var postingKind = command.Intent == AccountingPostingIntentDto.Adjustment
                ? LedgerPostingKindDto.Adjustment : write.PostingKind;
            if (command.Intent is not (AccountingPostingIntentDto.Rebook or AccountingPostingIntentDto.Adjustment)
                || postingKind != LedgerPostingKindDto.Adjustment
                || write.AdjustmentApproval is not { Status: LedgerAdjustmentApprovalStatusDto.Approved } approval
                || !string.Equals(approval.ApprovalId?.Trim(), command.ApprovalId.Trim(), StringComparison.Ordinal))
                throw new LedgerValidationException(
                    "Consolidation corrections require adjustment posting semantics and approved correction metadata matching the command approval.");
        }
        else if (command.Intent != AccountingPostingIntentDto.Originating
            || write.PostingKind != LedgerPostingKindDto.Originating
            || command.SourceJournalEntryId.HasValue || write.SourceJournalEntryId.HasValue
            || write.AdjustmentApproval is not null)
            throw new LedgerValidationException(
                "Initial consolidation eliminations require originating posting semantics without correction lineage or adjustment approval metadata.");

        if (tags.Any(tag => string.Equals(tag.Key, "sourceJournalEntryId", StringComparison.OrdinalIgnoreCase)
            && (!command.SourceJournalEntryId.HasValue || !Guid.TryParse(tag.Value, out var sourceId)
                || sourceId != command.SourceJournalEntryId.Value)))
            throw new LedgerValidationException("Consolidation source journal metadata must match the reviewed correction lineage.");

        if (evidence.RuleVersion != "w10-v1")
        {
            var expectedRules = ConsolidationRuleVersions.EliminatesIncome(evidence.RuleVersion)
                ? new[] { "consolidation.receivable-payable", "consolidation.revenue-expense" }
                : new[] { "consolidation.receivable-payable" };
            if (evidence.RulePackReference is null || command.RulePackReference != evidence.RulePackReference ||
                evidence.RulePackReference.SelectedRuleId != write.RuleId || evidence.RulePackReference.SelectedRuleVersion != evidence.RuleVersion)
                throw new LedgerValidationException("Governed consolidation requires its exact reviewed accounting rule-pack reference.");
            if (evidence.ParticipatingRules is null || evidence.ParticipatingRules.Count != expectedRules.Length ||
                evidence.ParticipatingRules.Any(x => x.RuleVersion != evidence.RuleVersion) ||
                !expectedRules.Order(StringComparer.Ordinal).SequenceEqual(evidence.ParticipatingRules.Select(x => x.RuleId).Order(StringComparer.Ordinal)) ||
                evidence.AccountBindings is not { Count: > 0 })
                throw new LedgerValidationException("Governed consolidation requires exact participating policy rules and stable account binding evidence.");
            if (ConsolidationRuleVersions.Translates(evidence.RuleVersion) &&
                (string.IsNullOrWhiteSpace(evidence.TranslationFingerprint) || string.IsNullOrWhiteSpace(evidence.TranslationEvidenceJson)))
                throw new LedgerValidationException("Translated consolidation requires retained governed FX evidence.");
        }
        ValidateLines(write, evidence);
        return evidence;
    }

    private static void ValidateLines(LedgerJournalEntryWrite write, ConsolidationEvidenceDto evidence)
    {
        if (evidence.ExpectedLines is null || evidence.ExpectedLines.Count != write.Entry.Lines.Count)
            throw new LedgerValidationException("Consolidation journal lines differ from the reviewed elimination.");
        for (var index = 0; index < evidence.ExpectedLines.Count; index++)
        {
            var expected = evidence.ExpectedLines[index];
            var actual = write.Entry.Lines[index];
            if (expected is null || expected.Amount <= 0m || !Enum.IsDefined(expected.Side)
                || (evidence.RuleVersion == "w10-v1" && actual.Account.Name != expected.AccountPath)
                || !IsSupportedAccount(actual.Account, expected, evidence)
                || actual.Debit != (expected.Side == AccountingTemplateLineSideDto.Debit ? expected.Amount : 0m)
                || actual.Credit != (expected.Side == AccountingTemplateLineSideDto.Credit ? expected.Amount : 0m)
                || actual.Account.Symbol != expected.LedgerAccountSymbol
                || actual.Account.FinancialAccountId != expected.LedgerAccountFinancialAccountId
                || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(actual.Dimensions, EvidenceJsonOptions),
                    JsonSerializer.SerializeToElement(expected.Dimensions, EvidenceJsonOptions))
                || !string.Equals(expected.Currency, write.PostingCommand?.BookContext?.BaseCurrency, StringComparison.OrdinalIgnoreCase)
                || (actual.Currency is { } currency && (currency.FxRateToFunctional != 1m
                    || currency.TransactionDebit != actual.Debit || currency.TransactionCredit != actual.Credit
                    || !string.Equals(currency.TransactionCurrency, expected.Currency, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(currency.FunctionalCurrency, expected.Currency, StringComparison.OrdinalIgnoreCase))))
                throw new LedgerValidationException("Consolidation journal lines differ from the reviewed elimination.");
        }
    }

    private static bool IsSupportedAccount(LedgerAccount account, ManualJournalEntryLineDto line, ConsolidationEvidenceDto evidence)
    {
        if (evidence.RuleVersion == "w10-v1")
            return (account.Name, account.AccountType) is
                ("Assets:Intercompany Receivable", LedgerAccountType.Asset) or
                ("Liabilities:Intercompany Payable", LedgerAccountType.Liability);
        var matches = evidence.AccountBindings!.Where(binding =>
            binding.LedgerBookId == evidence.Request.EliminationBookId && !binding.IsArchived &&
            binding.ChartAccountNodeId == line.Dimensions?.ChartAccountNodeId &&
            binding.RevisionId.ToString("D") == line.Dimensions?.AccountBindingRevisionId &&
            binding.AccountPath == line.AccountPath && binding.AccountName == account.Name &&
            string.Equals(binding.AccountType, account.AccountType.ToString(), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || account.Symbol is not null || account.FinancialAccountId is not null)
            return false;
        return (matches[0].Role, account.AccountType) switch
        {
            (IntercompanyAccountRoleDto.Receivable, LedgerAccountType.Asset) => true,
            (IntercompanyAccountRoleDto.Payable, LedgerAccountType.Liability) => true,
            (IntercompanyAccountRoleDto.TranslationReserve, LedgerAccountType.Equity) => ConsolidationRuleVersions.Translates(evidence.RuleVersion),
            (IntercompanyAccountRoleDto.Revenue, LedgerAccountType.Revenue) => ConsolidationRuleVersions.EliminatesIncome(evidence.RuleVersion),
            (IntercompanyAccountRoleDto.Expense, LedgerAccountType.Expense) => ConsolidationRuleVersions.EliminatesIncome(evidence.RuleVersion),
            _ => false
        };
    }
}
