using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;
using Meridian.FinancialOperations.Reconciliation.Connectors.Camt;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Checks that statements imported as single files roll forward: each stated opening agrees with the
/// preceding close, and opening plus activity equals closing. <see cref="FinancialImportReader"/> already
/// checks one batch against the previous batch. This check covers files, and a file next to a batch.
/// Only a balance the statement itself states can block close. A file without one is reported as unverified.
/// </summary>
public sealed class StatementContinuityCheck(
    ICanonicalStatementStore canonical, IStatementRunMatchArtifactStore matches, IStatementRunRecoveryRepository recovery,
    StatementCanonicalEvidenceReader evidence, FinancialImportReader batches) : IFinancialCloseContributor
{
    internal const string UnverifiedPrefix = "unverified/";

    // A close and the next opening can be separated by a holiday weekend. Longer gaps belong to source coverage.
    private const int MaxGapDays = 5;

    public string ContributorId => "statement-continuity";
    public string Owner => "Statement operations";

    public async Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope, string? tenantId,
        string? companyId, CancellationToken ct)
    {
        if (scope.FundAccountId is not { } account)
            return null;
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId) ||
            scope.LedgerBookId is not { } book || !Guid.TryParse(scope.PeriodId, out var period))
            return new("Unavailable", DateTimeOffset.UtcNow, [], "Verify the company, account and period before checking statement balances.");

        var imports = (await canonical.ListImportsAsync(ct).ConfigureAwait(false))
            .Where(i => i.AccountingScope?.LedgerBookId == book && Guid.TryParse(i.FundAccountId, out var id) && id == account)
            .OrderBy(i => i.ImportId, StringComparer.Ordinal).ToArray();
        var accepted = (await batches.ListAcceptedAsync(tenantId, companyId, account, ct).ConfigureAwait(false))
            .Where(b => b.Subject.Scope.LedgerBookId == book).ToArray();
        var current = new List<Statement>();
        foreach (var import in imports.Where(i => i.AccountingScope!.AccountingPeriodId == period))
            if (await ReadAsync(import, ct).ConfigureAwait(false) is { } statement)
                current.Add(statement);
        foreach (var batch in accepted.Where(b => Guid.Parse(b.Subject.Scope.PeriodId!) == period))
            current.Add(Read(batch));

        var openings = current.SelectMany(s => s.Openings).ToArray();
        var population = current.ToList();
        if (openings.Length > 0)
        {
            // Later periods never enter this population, so their imports cannot change a reviewed close.
            var first = openings.Min(o => o.Date);
            var earliest = first.AddDays(-MaxGapDays);
            foreach (var import in imports.Where(i => i.AccountingScope!.AccountingPeriodId != period &&
                i.StatementPeriodEnd >= earliest && i.StatementPeriodEnd <= first))
                if (await ReadAsync(import, ct).ConfigureAwait(false) is { } statement)
                    population.Add(statement);
            foreach (var batch in accepted.Where(b => Guid.Parse(b.Subject.Scope.PeriodId!) != period &&
                b.Subject.End >= earliest && b.Subject.End <= first))
            {
                await batches.VerifyAcceptedAsync(batch, ct).ConfigureAwait(false);
                population.Add(Read(batch));
            }
        }

        var active = population.Where(s => !population.Any(other => Replaces(other, s))).ToArray();
        var records = new SortedSet<string>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var statement in current.Where(active.Contains))
        {
            var verified = statement.Openings.Length > 0 && !statement.Conflicting;
            foreach (var opening in statement.Conflicting ? [] : statement.Openings)
            {
                var prior = Preceding(active, statement, opening);
                if (prior is null || opening.Date.DayNumber - prior.Value.Close.Date.DayNumber > MaxGapDays)
                {
                    verified = false;
                    continue;
                }
                var (source, close) = prior.Value;
                if (source.IsBatch && statement.IsBatch)
                    continue;
                records.Add($"prior/{source.Id}");
                records.Add($"statement/{statement.Id}");
                // Some banks date an opening balance on the previous business day.
                if (close.Amount != opening.Amount && !(opening.MayBePriorDay && active.Where(s => s != statement && s.Source == statement.Source)
                        .SelectMany(s => s.Closings).Any(c => c == opening with { MayBePriorDay = false })))
                    problems.Add(FormattableString.Invariant($"{statement.Name} opens at {opening.Currency} {opening.Amount} on {opening.Date:yyyy-MM-dd}, but {source.Name} closed at {close.Amount} on {close.Date:yyyy-MM-dd}."));
            }
            if (statement.IsBatch)
                continue;
            records.Add($"statement/{statement.Id}");
            foreach (var opening in statement.Conflicting ? [] : statement.Openings.GroupBy(o => o.Currency).Select(g => g.MinBy(o => o.Date)!))
            {
                var close = statement.Closings.Where(c => c.Currency == opening.Currency).MaxBy(c => c.Date);
                var moved = statement.Movements.TryGetValue(opening.Currency, out var movement);
                if (close is null || !moved && close.Amount != opening.Amount)
                    verified = false; // A summary-only file states balances without the activity between them.
                else if (opening.Amount + movement != close.Amount)
                    problems.Add(FormattableString.Invariant($"{statement.Name} does not add up in {opening.Currency}: opening {opening.Amount} plus activity {movement} differs from closing {close.Amount}."));
            }
            if (!verified)
                records.Add(UnverifiedPrefix + statement.Id);
        }

        if (records.Count == 0)
            return null;
        if (problems.Count == 0)
            return new("Ready", DateTimeOffset.UtcNow, records.ToArray());
        var more = problems.Count > 1 ? FormattableString.Invariant($" {problems.Count - 1} more balance difference(s).") : string.Empty;
        return new("Blocked", DateTimeOffset.UtcNow, records.ToArray(),
            $"{problems[0]}{more} Import the missing or corrected statement, then refresh close.");
    }

    private async Task<Statement?> ReadAsync(CanonicalStatementImport import, CancellationToken ct)
    {
        var artifact = await evidence.ReadImportAsync(import, ct).ConfigureAwait(false);
        if (artifact?.ConnectorId == FinancialImportBatchService.ConnectorId)
            return null; // Its accepted batch is read instead.
        var name = string.IsNullOrWhiteSpace(import.OriginalFileName) ? import.ImportId : import.OriginalFileName;
        var statement = new Statement($"{import.ImportId}/{import.CanonicalArtifactHash}", name,
            Source(import.SourceInstitution, import.ExternalAccountId), false,
            import.StatementPeriodStart, import.StatementPeriodEnd, import.ImportedAtUtc, [], [], new Dictionary<string, decimal>());
        var retained = await canonical.GetImportAsync(import.ImportId, ct).ConfigureAwait(false);
        var match = await matches.GetAsync(import.ImportId, ct).ConfigureAwait(false);
        var checkpoint = await recovery.GetAsync(import.ImportId, ct).ConfigureAwait(false);
        if (artifact is null || retained?.Import != import || match is null || checkpoint?.VerifiesCompletion(retained, match) != true)
            return statement;

        var closings = Balances(artifact.Records, import);
        statement = statement with { Closings = closings, Conflicting = Conflicts(closings) };
        IStatementConnector? reader = artifact.ConnectorId switch
        {
            Camt053StatementConnector.ConnectorId => new Camt053StatementConnector(StatementIngressLimits.Default, StatementBalanceRole.Opening),
            Bai2StatementConnector.ConnectorId => new Bai2StatementConnector(StatementIngressLimits.Default, StatementBalanceRole.Opening),
            _ => null
        };
        // Imports retain the closing balance only. Read the opening from the original, hash-verified bytes.
        if (reader is null || await evidence.ReadSourceAsync(import, ct).ConfigureAwait(false) is not { } bytes)
            return statement;
        var parsed = await reader.ParseAsync(new(import.OriginalFileName, bytes, ExternalAccountId: import.ExternalAccountId)
        {
            StatementSelector = artifact.SelectedStatement?.Selector,
            RetainedReplay = true
        }, ct).ConfigureAwait(false);
        if (parsed.HasErrors)
            return statement;
        var openings = Balances(parsed.Records, import);
        if (reader is Camt053StatementConnector)
        {
            var start = artifact.SelectedStatement?.PeriodStart;
            openings = openings.Select(o => start is { } day ? o with { Date = day } : o with { MayBePriorDay = true }).ToArray();
        }
        return statement with
        {
            Openings = openings,
            Conflicting = statement.Conflicting || Conflicts(openings),
            // Use the source rows, not the reviewed selection. An excluded duplicate still moved the bank's balance.
            Movements = parsed.Records.Where(r => StatementTransactionLineage.IsActivity(r.Kind) && !string.IsNullOrWhiteSpace(r.Currency))
                .GroupBy(r => Currency(r.Currency!)).ToDictionary(g => g.Key, g => g.Sum(r => r.CashMovement))
        };
    }

    private static Statement Read(FinancialImportBatch batch)
    {
        var subject = batch.Subject;
        var cash = batch.Assessment!.Controls.Where(c => c.Symbol is null).ToArray();
        return new($"{batch.BatchId:D}/{batch.Assessment.PopulationId}",
            FormattableString.Invariant($"the statement batch for {subject.Start:yyyy-MM-dd} to {subject.End:yyyy-MM-dd}"),
            Source(subject.Institution, subject.ExternalAccountId), true, subject.Start, subject.End, batch.Receipt!.AcceptedAt,
            cash.Select(c => new Balance(Currency(c.Currency), subject.Start, c.Opening)).ToArray(),
            cash.Select(c => new Balance(Currency(c.Currency), subject.End, c.Closing)).ToArray(), new Dictionary<string, decimal>());
    }

    private static Balance[] Balances(IEnumerable<StatementCanonicalRecord> rows, CanonicalStatementImport import) =>
        rows.Where(r => r.Kind == StatementRecordKind.CashBalance && !string.IsNullOrWhiteSpace(r.Currency) &&
                // BAI2 falls back to the available balance, which excludes float and cannot continue a ledger balance.
                r.ProviderActivityCode != Bai2StatementConnector.ClosingAvailableStatusCode &&
                string.Equals(r.Account.Trim(), import.ExternalAccountId.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(r => new Balance(Currency(r.Currency!), r.TradeDate, r.CashAmount)).Distinct().ToArray();

    private static bool Conflicts(Balance[] balances) =>
        balances.GroupBy(b => (b.Currency, b.Date)).Any(g => g.Count() > 1);

    private static (Statement Source, Balance Close)? Preceding(Statement[] active, Statement statement, Balance opening)
    {
        var candidates = active.Where(s => s.Source == statement.Source && !s.Conflicting)
            .SelectMany(s => s.Closings.Select(c => (Source: s, Close: c)))
            .Where(c => c.Close.Currency == opening.Currency && c.Close.Date < opening.Date)
            .OrderByDescending(c => c.Close.Date).ThenByDescending(c => c.Source.IsBatch)
            .ThenByDescending(c => c.Source.RecordedAt).ThenBy(c => c.Source.Id, StringComparer.Ordinal).ToArray();
        if (candidates.Length > 0)
            return candidates[0];
        if (!opening.MayBePriorDay)
            return null;
        var sameDay = active.FirstOrDefault(s => s != statement && s.Source == statement.Source &&
            s.Closings.Contains(opening with { MayBePriorDay = false }));
        return sameDay is null ? null : (sameDay, opening);
    }

    /// <summary>An accepted batch, or a later file, stands in for a file whose dates and currencies it covers.</summary>
    private static bool Replaces(Statement other, Statement statement)
    {
        if (ReferenceEquals(other, statement) || statement.IsBatch || other.Source != statement.Source)
            return false;
        // The operator can enter a whole month for a daily file, so prefer the dates the balances carry.
        var dates = statement.Openings.Concat(statement.Closings).Select(b => b.Date).DefaultIfEmpty(statement.End).ToArray();
        if (other.IsBatch)
            return other.Start <= dates.Min().AddDays(statement.Openings.Any(o => o.MayBePriorDay) ? 1 : 0) && other.End >= dates.Max();
        if (other.Openings.Length == 0 || other.Closings.Length == 0 || other.Conflicting ||
            (other.RecordedAt, other.Id).CompareTo((statement.RecordedAt, statement.Id)) <= 0)
            return false;
        return statement.Closings.Length > 0 && other.Openings.Min(o => o.Date) <= dates.Min() && other.Closings.Max(c => c.Date) >= dates.Max() &&
            statement.Closings.All(c => other.Closings.Any(o => o.Currency == c.Currency));
    }

    private static string Currency(string value) => value.Trim().ToUpperInvariant();

    private static (string, string) Source(string institution, string account) =>
        (institution.Trim().ToUpperInvariant(), account.Trim().ToUpperInvariant());

    private sealed record Balance(string Currency, DateOnly Date, decimal Amount, bool MayBePriorDay = false);

    private sealed record Statement(string Id, string Name, (string Institution, string Account) Source, bool IsBatch,
        DateOnly Start, DateOnly End, DateTimeOffset RecordedAt, Balance[] Openings, Balance[] Closings,
        IReadOnlyDictionary<string, decimal> Movements, bool Conflicting = false);
}
