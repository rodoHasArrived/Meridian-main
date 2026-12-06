using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation.CashTransfers;

/// <summary>
/// Cash movements read from retained statement evidence, newest delivery first, with the latest
/// date each fund account's evidence speaks for.
/// </summary>
public sealed record StatementEvidenceCashMovements(
    IReadOnlyList<CashMovementObservation> Movements,
    IReadOnlyDictionary<Guid, DateOnly> ObservedThrough,
    int UnattributedEvents);

/// <summary>
/// Reads cash movements out of retained statement-connector evidence for transfer tracing.
/// <para>
/// A broker delivery contributes the events the broker typed as cash deposits, withdrawals,
/// transfers, ACATS cash and cash journals. A bank delivery contributes its cash transaction rows,
/// untyped. Trades, fees, interest and dividends are never read as transfers.
/// </para>
/// <para>
/// Evidence is attributed to the fund account its import was authorised for. A delivery that
/// names more than one external account, on its snapshots, events or rows, does not belong to one
/// fund account, so its movements are counted as unattributed and left out.
/// </para>
/// </summary>
public sealed class StatementEvidenceCashMovementReader(StatementCanonicalEvidenceReader evidenceReader)
{
    /// <param name="isVisible">
    /// Whether the caller may see evidence imported for a fund account. It receives the fund
    /// account and, for a broker delivery, the one external account id the delivery names;
    /// <c>null</c> for a bank delivery or a broker delivery that names no account.
    /// </param>
    public async Task<StatementEvidenceCashMovements> ReadAsync(
        Func<Guid, string?, bool> isVisible,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(isVisible);

        var movements = new List<CashMovementObservation>();
        var observedThrough = new Dictionary<Guid, DateOnly>();
        var unattributed = 0;

        // ListAsync returns the most recently retained evidence first.
        foreach (var envelope in await evidenceReader.ListAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var artifact = envelope.Artifact;
            if (!Guid.TryParse(artifact.FundAccountId, out var fundAccountId))
                continue;

            var snapshotAccounts = Distinct((artifact.AccountSnapshots ?? []).Select(static snapshot => snapshot.AccountId));
            var events = artifact.ActivityEvents ?? [];
            var transferEvents = events.Where(static activity => IsCashTransfer(activity.Subtype)).ToArray();

            // A delivery with broker events or an account snapshot is a broker delivery: its rows
            // repeat its typed events and are not read. Otherwise it is a bank delivery and its
            // pure cash transaction rows are read, untyped.
            var isBrokerDelivery = events.Count > 0 || snapshotAccounts.Length > 0;
            var cashRows = isBrokerDelivery
                ? []
                : (artifact.Records ?? [])
                    .Where(static record => record.Kind == StatementRecordKind.Transaction &&
                                            string.IsNullOrWhiteSpace(record.Symbol) &&
                                            record.Quantity == 0m &&
                                            record.CashAmount != 0m)
                    .ToArray();

            // Every external account the delivery names: on its snapshots, on its events, on its
            // rows. More than one, and the delivery does not belong to a single fund account.
            var namedAccounts = Distinct(snapshotAccounts
                .Concat(events.Select(static activity => NamedAccount(activity)))
                .Concat(isBrokerDelivery ? [] : (artifact.Records ?? []).Select(static record => record.Account)));
            if (namedAccounts.Length > 1)
            {
                if (isVisible(fundAccountId, null))
                    unattributed += transferEvents.Length + cashRows.Length;
                continue;
            }

            // A broker's external account id is checked against the fund account, as the margin
            // and financing reads do. A bank delivery is admitted on the fund account its import
            // was authorised for.
            if (!isVisible(fundAccountId, isBrokerDelivery && namedAccounts.Length == 1 ? namedAccounts[0] : null))
                continue;

            foreach (var activity in transferEvents)
            {
                movements.Add(new CashMovementObservation(
                    fundAccountId,
                    CashMovementSource.StatementEvidence,
                    envelope.RelativePath,
                    ReportedDate(activity.EffectiveAt),
                    ValueDate: null,
                    activity.NetAmount,
                    activity.Currency,
                    DeclaredTransfer: true,
                    ExternalId: string.IsNullOrWhiteSpace(activity.EventId) ? null : activity.EventId.Trim(),
                    TypeLabel: activity.Subtype.ToString(),
                    Reference: null,
                    Description: string.IsNullOrWhiteSpace(activity.Description) ? null : activity.Description.Trim()));
            }

            // Coverage is what the delivery's own events and rows are dated, not when it was
            // fetched: a snapshot taken on the 10th says nothing about activity after the 5th.
            foreach (var activity in events)
                Observe(observedThrough, fundAccountId, ReportedDate(activity.EffectiveAt));
            foreach (var record in artifact.Records ?? [])
                Observe(observedThrough, fundAccountId, record.TradeDate);

            foreach (var record in cashRows)
            {
                var reference = string.IsNullOrWhiteSpace(record.ExternalTransactionId) ? null : record.ExternalTransactionId.Trim();
                movements.Add(new CashMovementObservation(
                    fundAccountId,
                    CashMovementSource.StatementEvidence,
                    envelope.RelativePath,
                    record.TradeDate,
                    record.SettlementDate,
                    record.CashAmount,
                    record.Currency,
                    DeclaredTransfer: false,
                    ExternalId: reference,
                    TypeLabel: null,
                    Reference: reference,
                    Description: string.IsNullOrWhiteSpace(record.Description) ? null : record.Description.Trim()));
            }
        }

        return new StatementEvidenceCashMovements(movements, observedThrough, unattributed);
    }

    private static bool IsCashTransfer(BrokerageActivitySubtype subtype)
        => subtype is BrokerageActivitySubtype.CashDeposit
            or BrokerageActivitySubtype.CashWithdrawal
            or BrokerageActivitySubtype.CashTransfer
            or BrokerageActivitySubtype.AcatsCash
            or BrokerageActivitySubtype.CashJournal;

    /// <summary>The calendar date of the timestamp as the provider reported it, in its own offset.</summary>
    private static DateOnly ReportedDate(DateTimeOffset reportedAt) => DateOnly.FromDateTime(reportedAt.DateTime);

    private static string? NamedAccount(BrokerageActivityEventDto activity)
        => activity.Metadata is not null && activity.Metadata.TryGetValue(BrokerageActivityMetadataKeys.AccountId, out var named) ? named : null;

    private static string[] Distinct(IEnumerable<string?> accountIds)
        => accountIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static void Observe(Dictionary<Guid, DateOnly> observedThrough, Guid fundAccountId, DateOnly date)
    {
        if (!observedThrough.TryGetValue(fundAccountId, out var seen) || date > seen)
            observedThrough[fundAccountId] = date;
    }
}
