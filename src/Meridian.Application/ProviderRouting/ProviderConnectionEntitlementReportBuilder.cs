using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Sets each connection's capability report beside what the institution last reported about the
/// accounts reached through it. It is a pure join over two retained reads: the tenant's capability
/// reports and the broker-reported account states the caller is allowed to see. It contacts no
/// institution, changes no configuration, and is not consulted by order admission.
/// </summary>
/// <remarks>
/// Three statements are kept apart for every capability: the adapter declares it (this build has
/// code for it), configuration would route it (a binding, a policy and a mode allow it), and the
/// institution reported on it. An unreported flag stays unreported: it is never taken as
/// "allowed" or "not blocked". For the reported-only facts (settlement, margin, financing, stock borrow, collateral) the
/// report says whether the last read of each account carried them, and when.
/// </remarks>
public static class ProviderConnectionEntitlementReportBuilder
{
    public const string NotApplicable = "NotApplicable";
    public const string NoAccountObserved = "NoAccountObserved";
    public const string NotReported = "NotReported";
    public const string ReportedAllowed = "ReportedAllowed";
    public const string ReportedBlocked = "ReportedBlocked";
    public const string ReportedMixed = "ReportedMixed";

    /// <summary>A reported-only fact was in the last retained read of every linked account.</summary>
    public const string Reported = "Reported";

    /// <summary>A reported-only fact was in the last retained read of some linked accounts, not all.</summary>
    public const string ReportedForSome = "ReportedForSome";

    /// <summary>The provider's adapters do not read the fact, so nothing about it can be reported.</summary>
    public const string NotOffered = "NotOffered";

    /// <summary>The vendor's last word on every kind of historical request made with this connection's key was an answer.</summary>
    public const string VendorAnswered = "VendorAnswered";

    /// <summary>The vendor's last word on every kind of historical request made with this connection's key was a refusal.</summary>
    public const string VendorRefused = "VendorRefused";

    /// <summary>The vendor last refused some kinds of historical request and answered others.</summary>
    public const string VendorRefusedSome = "VendorRefusedSome";

    internal const string ScopeNote =
        "What the institution reported is read from the last retained account sync. It may have changed since, and nothing here contacts the institution.";

    internal const string AuthorityNote =
        "This report authorizes nothing. Order admission applies its own account checks when an order is placed and does not read this report.";

    internal const string NoAccountNote =
        "No linked account that you may see has sync evidence naming this connection, so there is nothing the institution reported to show. An account outside your access, or one linked before connections were recorded, is not included.";

    /// <summary>
    /// Builds one entitlement report per capability report. <paramref name="accountStates"/> must
    /// already be limited to the fund accounts the caller may see. A state that names no connection,
    /// or a connection outside <paramref name="capabilityReports"/>, is ignored.
    /// <paramref name="historicalAccess"/> gives what the vendor last said to historical requests made
    /// with a connection's own key; leave it out where the host keeps no such evidence.
    /// </summary>
    public static IReadOnlyList<ProviderConnectionEntitlementReportDto> Build(
        IReadOnlyList<ProviderConnectionCapabilityReportDto> capabilityReports,
        IReadOnlyList<BrokerReportedAccountStateDto> accountStates,
        DateTimeOffset generatedAt,
        TimeSpan staleAfter,
        Func<ProviderConnectionCapabilityReportDto, IReadOnlyList<HistoricalAccessObservation>>? historicalAccess = null)
    {
        ArgumentNullException.ThrowIfNull(capabilityReports);
        ArgumentNullException.ThrowIfNull(accountStates);
        if (staleAfter <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(staleAfter), "The staleness limit must be positive.");

        // Evidence is taken for a connection only when the sync named it. A link made before
        // connections were recorded names none; guessing one from the account number could attach
        // an account to a connection that does not own it, so such a link is left out.
        var statesByConnection = accountStates
            .Where(static state => !string.IsNullOrWhiteSpace(state.ConnectionId))
            .GroupBy(static state => state.ConnectionId!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        return capabilityReports
            .Select(report => BuildOne(
                report,
                // Account sync names routed connections. A manifest connection with the same identifier is another connection.
                report.Source is null && statesByConnection.TryGetValue(report.ConnectionId, out var states) ? states : [],
                generatedAt,
                staleAfter,
                report.Source is null ? historicalAccess?.Invoke(report) : null))
            .ToArray();
    }

    private static ProviderConnectionEntitlementReportDto BuildOne(
        ProviderConnectionCapabilityReportDto report,
        IReadOnlyList<BrokerReportedAccountStateDto> states,
        DateTimeOffset generatedAt,
        TimeSpan staleAfter,
        IReadOnlyList<HistoricalAccessObservation>? historicalAccess)
    {
        var accounts = new List<ProviderConnectionAccountEntitlementDto>();
        var unmatched = new List<ProviderConnectionUnmatchedAccountDto>();
        foreach (var state in states
                     .OrderBy(static state => state.ExternalAccountId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static state => state.FundAccountId))
        {
            if (MismatchReason(report, state) is { } reason)
            {
                unmatched.Add(new(state.FundAccountId, state.ProviderId, state.ExternalAccountId, reason));
                continue;
            }

            var freshness = BrokerObservationFreshness.Classify(state.ReportedAt, generatedAt, staleAfter);
            accounts.Add(new ProviderConnectionAccountEntitlementDto(
                state.FundAccountId,
                state.ExternalAccountId,
                state.SyncedAt,
                state.ReportedAt,
                state.Status,
                state.MarginRegime,
                state.TradingBlocked,
                state.AccountBlocked,
                state.TransfersBlocked,
                state.ShortingEnabled,
                state.OptionsApprovedLevel,
                state.OptionsTradingLevel,
                state.Restrictions ?? [],
                ReadComplete: state.IsComplete)
            {
                Freshness = freshness,
                Capabilities = AccountEvidence(report.Capabilities, state, freshness)
            });
        }

        var capabilities = report.Capabilities
            .Select(row => BuildCapability(row, accounts, historicalAccess, generatedAt))
            .ToArray();

        var notes = new List<string> { ScopeNote, AuthorityNote };
        // The other notes describe configuration; this one says connections are missing from the list itself.
        if (report.Notes.Contains(ManifestConnectionReports.UnreadableNote))
            notes.Add(ManifestConnectionReports.UnreadableNote);
        if (accounts.Count == 0)
            notes.Add(NoAccountNote);
        var limitMinutes = Math.Max(1, (int)Math.Ceiling(staleAfter.TotalMinutes));
        var stale = accounts.Count(static account => account.Freshness == BrokerObservationFreshnessDto.Stale);
        if (stale > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{stale} of {accounts.Count} account {(accounts.Count == 1 ? "report" : "reports")} {(stale == 1 ? "is" : "are")} older than {limitMinutes} minutes, or dated in the future. What the institution reports now may differ; sync the account to find out."));
        }

        return new ProviderConnectionEntitlementReportDto(
            report.ConnectionId,
            report.DisplayName,
            report.ProviderFamilyId,
            report.ConnectionType,
            report.ConnectionMode,
            report.Enabled,
            report.ExternalAccountId,
            generatedAt,
            accounts,
            unmatched,
            capabilities,
            notes)
        {
            StaleAfterMinutes = limitMinutes,
            Source = report.Source
        };
    }

    /// <summary>
    /// Evidence is used for a connection only when the linked account's provider is the connection's
    /// family and, where the connection names accounts, it is one of them.
    /// </summary>
    private static string? MismatchReason(ProviderConnectionCapabilityReportDto report, BrokerReportedAccountStateDto state)
    {
        // The sync records the adapter's canonical ID (ibkr); a connection may be saved under an
        // accepted alias of it (ib). They name the same provider.
        if (!string.Equals(state.ProviderId?.Trim(), report.ProviderFamilyId, StringComparison.OrdinalIgnoreCase)
            && !ProviderIdentity.EqualsId(state.ProviderId, report.ProviderFamilyId))
        {
            return $"The linked account was synced through provider '{state.ProviderId}', but this connection belongs to provider family '{report.ProviderFamilyId}'.";
        }

        // A connection identifier may survive a change of environment. ReadOnly describes
        // authority, so it tells us nothing about whether the account is live or paper.
        var environment = state.Environment?.Trim();
        if ((report.ConnectionMode == "Live" && string.Equals(environment, "paper", StringComparison.OrdinalIgnoreCase))
            || (report.ConnectionMode == "Paper" && string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase)))
        {
            return $"The linked account's {environment} environment differs from this connection's {report.ConnectionMode} mode.";
        }

        if (report.Accounts is { Count: > 0 } listed)
        {
            // Listed accounts are compared exactly, as account sync compares them.
            return listed.Any(account => string.Equals(account.ExternalAccountId, state.ExternalAccountId?.Trim(), StringComparison.Ordinal))
                ? null
                : $"The linked account is '{state.ExternalAccountId}', which is not one of the {listed.Count} accounts listed on this connection.";
        }

        if (!string.IsNullOrWhiteSpace(report.ExternalAccountId) &&
            !string.Equals(report.ExternalAccountId.Trim(), state.ExternalAccountId?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return $"The linked account is '{state.ExternalAccountId}', but this connection is configured for account '{report.ExternalAccountId}'.";
        }

        return null;
    }

    // Describe only the account that survived the connection and account scope checks above.
    // Keep routing state alongside the evidence, even when a read-only connection has trading flags.
    private static IReadOnlyList<ProviderAccountCapabilityEvidenceDto> AccountEvidence(
        IReadOnlyList<ProviderConnectionCapabilityRowDto> rows,
        BrokerReportedAccountStateDto account,
        BrokerObservationFreshnessDto freshness)
    {
        var result = new List<ProviderAccountCapabilityEvidenceDto>();
        foreach (var row in rows)
        {
            if (!Enum.TryParse<ProviderCapabilityKind>(row.Capability, out var kind)
                || !ProviderAccountCapabilityCatalog.Covers(kind))
                continue;

            var modeRefusal = row.Support == nameof(ProviderCapabilitySupportBasis.RefusedByConnectionMode);
            var declared = row.Support == nameof(ProviderCapabilitySupportBasis.DeclaredByAdapter)
                || (modeRefusal && row.DeclaredBy is not null);
            var facts = declared && account.ReportedAt.HasValue ? ReportedFigures(kind, account) : [];
            var assumed = row.Support == nameof(ProviderCapabilitySupportBasis.AssumedFromConnectionType)
                || (modeRefusal && !declared);
            var state = assumed ? "Unverified"
                : !declared ? "Unavailable"
                : facts.Count == 0 ? "Declared"
                : freshness == BrokerObservationFreshnessDto.Stale ? "Stale"
                : Reported;

            result.Add(new(row.Capability, row.DeclaredBy, row.State, state, facts));
        }
        return result;
    }

    private static ProviderConnectionCapabilityEntitlementDto BuildCapability(
        ProviderConnectionCapabilityRowDto row,
        IReadOnlyList<ProviderConnectionAccountEntitlementDto> accounts,
        IReadOnlyList<HistoricalAccessObservation>? historicalAccess,
        DateTimeOffset now)
    {
        string entitlement;
        string reason;
        DateTimeOffset? lastAnswered = null;
        var staleEvidence = false;

        if (row.Capability == nameof(ProviderCapabilityKind.OrderExecution))
        {
            (entitlement, reason) = DescribeTrading(accounts);
            // Every linked account's flags enter the verdict, so one old report is enough to age it.
            var stale = accounts
                .Where(static account => account.Freshness == BrokerObservationFreshnessDto.Stale)
                .Select(static account => $"'{account.ExternalAccountId}'")
                .ToArray();
            staleEvidence = stale.Length > 0;
            reason += DescribeStale(stale);
        }
        else if (historicalAccess is not null
            && Enum.TryParse<ProviderCapabilityKind>(row.Capability, out var history) && ProviderHistoricalAccessVerdict.Covers(history))
        {
            (entitlement, reason, lastAnswered, staleEvidence) = ProviderHistoricalAccessVerdict.Describe(history, historicalAccess, now);
        }
        else if (Enum.TryParse<ProviderCapabilityKind>(row.Capability, out var kind) && ProviderSafetyModes.IsReportedOnly(kind))
        {
            (entitlement, reason, lastAnswered, var stale) = DescribeReportedFact(row, accounts);
            staleEvidence = stale.Count > 0;
            reason += DescribeStale(stale);
        }
        else if (IsAccountRead(row.Capability))
        {
            entitlement = NotApplicable;
            lastAnswered = accounts
                .Where(static account => account.ReportedAt is not null)
                .Select(static account => account.ReportedAt)
                .Max();
            reason = lastAnswered is { } answered
                ? $"Institutions report no permission flag for this capability. An account read through this connection was last answered at {Format(answered)}."
                : "Institutions report no permission flag for this capability, and no answered account read through this connection is retained.";
        }
        else
        {
            entitlement = NotApplicable;
            reason = "Institutions report no account permission for this capability.";
        }

        return new ProviderConnectionCapabilityEntitlementDto(
            row.Capability,
            row.Support,
            row.DeclaredBy,
            row.State,
            row.SendsInstructions,
            entitlement,
            reason,
            lastAnswered,
            Conflict: row.State == "Configured" && entitlement is ReportedBlocked or ReportedMixed or VendorRefused or VendorRefusedSome)
        {
            StaleEvidence = staleEvidence
        };
    }

    private static string DescribeStale(IReadOnlyCollection<string> stale)
        => stale.Count == 0
            ? string.Empty
            : $" The {(stale.Count == 1 ? "report for account" : "reports for accounts")} {string.Join(", ", stale)} {(stale.Count == 1 ? "is" : "are")} older than the sync's staleness limit or dated in the future, so this is what the institution last said and not what it says now.";

    /// <summary>
    /// Whether the last retained read of each linked account carried the fact. It says only that the
    /// institution reported figures, never that there is a loan, a borrow or a right to one, and an
    /// unreported figure is never described as zero.
    /// </summary>
    private static (string Entitlement, string Reason, DateTimeOffset? LastReported, IReadOnlyCollection<string> Stale) DescribeReportedFact(
        ProviderConnectionCapabilityRowDto row,
        IReadOnlyList<ProviderConnectionAccountEntitlementDto> accounts)
    {
        if (row.Support is not (nameof(ProviderCapabilitySupportBasis.DeclaredByAdapter)
            or nameof(ProviderCapabilitySupportBasis.AssumedFromConnectionType)))
        {
            return (NotOffered,
                "This connection does not read it, so Meridian does not know what the institution holds. That is not a statement that there is none.",
                null, []);
        }

        if (accounts.Count == 0)
            return (NoAccountObserved, "No linked account that you may see has sync evidence naming this connection.", null, []);

        var reported = new List<string>();
        var unreported = new List<string>();
        var stale = new List<string>();
        DateTimeOffset? last = null;
        foreach (var account in accounts)
        {
            var figures = account.Capabilities.First(item => item.Capability == row.Capability).ReportedFacts;
            if (figures.Count == 0)
            {
                unreported.Add($"account '{account.ExternalAccountId}' ({(account.ReportedAt is null ? "no account evidence retained" : ReportedDetail(account))})");
                continue;
            }

            reported.Add($"{string.Join(", ", figures)} on account '{account.ExternalAccountId}' ({ReportedDetail(account)})");
            if (last is null || account.ReportedAt > last)
                last = account.ReportedAt;
            if (account.Freshness == BrokerObservationFreshnessDto.Stale)
                stale.Add($"'{account.ExternalAccountId}'");
        }

        var missing = unreported.Count == 0
            ? null
            : $"The institution did not report it for {string.Join(", ", unreported)}; that is unknown, not zero.";
        if (reported.Count == 0)
            return (NotReported, missing!, null, []);

        var known = $"The institution reported {string.Join("; ", reported)}.";
        return missing is null
            ? (Reported, known, last, stale)
            : (ReportedForSome, $"{known} {missing}", last, stale);
    }

    private static IReadOnlyList<string> ReportedFigures(ProviderCapabilityKind kind, BrokerReportedAccountStateDto state)
    {
        var figures = new List<string>();
        void Add(bool isReported, string name)
        {
            if (isReported)
                figures.Add(name);
        }

        switch (kind)
        {
            case ProviderCapabilityKind.OrderExecution:
                Add(state.TradingBlocked == true, "trading blocked");
                Add(state.AccountBlocked == true, "account blocked");
                Add(state.IsComplete && state.TradingBlocked == false && state.AccountBlocked == false,
                    "trading and account blocks reported clear");
                break;
            case ProviderCapabilityKind.AccountBalances:
                Add(state.Cash is not null, "cash");
                Add(state.Equity is not null, "equity");
                Add(state.BuyingPower is not null, "buying power");
                break;
            case ProviderCapabilityKind.SettlementStatus:
                Add(state.SettledCash is not null, "settled cash");
                Add(state.UnsettledCash is not null, "unsettled cash");
                break;
            case ProviderCapabilityKind.MarginAndFinancing:
                // An adapter can conclude "no loan" from the cash balance alone, so a zero loan by
                // itself does not show that the institution reported on margin.
                Add(state.MarginDebit is not null and not 0m, "a margin loan");
                break;
            case ProviderCapabilityKind.MarginRequirements:
                Add(state.InitialMargin is not null, "initial margin");
                Add(state.MaintenanceMargin is not null, "maintenance margin");
                Add(state.ExcessLiquidity is not null, "excess liquidity");
                break;
            case ProviderCapabilityKind.SecuritiesBorrow:
                Add(state.BorrowTermsReported, "stock-borrow terms");
                break;
            case ProviderCapabilityKind.BorrowAvailability:
                Add(state.BorrowAvailabilityReported, "a quantity available to borrow");
                break;
            case ProviderCapabilityKind.CollateralHoldings:
                Add(state.CollateralReported, "collateral against securities borrowed or lent");
                break;
        }

        return figures;
    }

    private static bool IsAccountRead(string capability)
        => capability is nameof(ProviderCapabilityKind.AccountBalances)
            or nameof(ProviderCapabilityKind.AccountPositions)
            or nameof(ProviderCapabilityKind.ReconciliationFeed);

    private static (string Entitlement, string Reason) DescribeTrading(
        IReadOnlyList<ProviderConnectionAccountEntitlementDto> accounts)
    {
        if (accounts.Count == 0)
            return (NoAccountObserved, "No linked account that you may see has sync evidence naming this connection.");

        var blocked = new List<ProviderConnectionAccountEntitlementDto>();
        var allowed = new List<ProviderConnectionAccountEntitlementDto>();
        var unreported = new List<ProviderConnectionAccountEntitlementDto>();
        foreach (var account in accounts)
        {
            // Either block stops orders. "Not blocked" needs the institution to have said so for both,
            // in a read it certified complete: an adapter may fill a flag the institution omitted,
            // and records the omission only as an incomplete read.
            if (account.TradingBlocked == true || account.AccountBlocked == true)
                blocked.Add(account);
            else if (account.TradingBlocked == false && account.AccountBlocked == false && account.ReadComplete && account.ReportedAt.HasValue)
                allowed.Add(account);
            else
                unreported.Add(account);
        }

        if (blocked.Count > 0 && allowed.Count == 0 && unreported.Count == 0)
            return (ReportedBlocked, $"The institution reported trading blocked on {Describe(blocked, BlockedDetail)}.");

        if (blocked.Count > 0)
        {
            var rest = new List<string>();
            if (allowed.Count > 0)
                rest.Add($"not blocked on {Describe(allowed, ReportedDetail)}");
            if (unreported.Count > 0)
                rest.Add($"did not say for {Describe(unreported, UnreportedDetail)}");
            return (ReportedMixed,
                $"The institution reported trading blocked on {Describe(blocked, BlockedDetail)}; it reported {string.Join(" and ", rest)}.");
        }

        if (unreported.Count > 0)
        {
            var known = allowed.Count > 0 ? $" It reported trading not blocked on {Describe(allowed, ReportedDetail)}." : string.Empty;
            return (NotReported,
                $"The institution did not report whether trading is blocked on {Describe(unreported, UnreportedDetail)}.{known}");
        }

        return (ReportedAllowed, $"The institution reported trading and the account not blocked on {Describe(allowed, ReportedDetail)}.");
    }

    private static string Describe(
        IEnumerable<ProviderConnectionAccountEntitlementDto> accounts,
        Func<ProviderConnectionAccountEntitlementDto, string> detail)
        => string.Join(", ", accounts.Select(account => $"account '{account.ExternalAccountId}' ({detail(account)})"));

    private static string BlockedDetail(ProviderConnectionAccountEntitlementDto account)
    {
        var what = (account.TradingBlocked == true, account.AccountBlocked == true) switch
        {
            (true, true) => "trading and account blocked",
            (true, false) => "trading blocked",
            _ => "account blocked"
        };
        return $"{what}, {ReportedDetail(account)}";
    }

    private static string ReportedDetail(ProviderConnectionAccountEntitlementDto account)
        => account.ReportedAt is { } reported ? $"as of {Format(reported)}" : "time not retained";

    private static string UnreportedDetail(ProviderConnectionAccountEntitlementDto account)
    {
        if (account.ReportedAt is null)
            return "no account evidence retained";

        var missing = (account.TradingBlocked is null, account.AccountBlocked is null) switch
        {
            (true, true) => "neither the trading block nor the account block was reported",
            (true, false) => "the trading block was not reported",
            (false, true) => "the account block was not reported",
            _ => "the read was not complete, so its \"not blocked\" flags are not relied on"
        };
        return $"{missing}, {ReportedDetail(account)}";
    }

    private static string Format(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
