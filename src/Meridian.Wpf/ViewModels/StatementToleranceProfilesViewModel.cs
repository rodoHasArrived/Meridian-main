using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>One profile in the desktop list, with the badges the browser shows beside it.</summary>
public sealed record StatementToleranceProfileListItem(
    string ProfileId,
    string VersionText,
    string Badges,
    bool HasPending);

/// <summary>One threshold rule of a version, pre-formatted per category.</summary>
public sealed record StatementToleranceRuleRow(
    string Category,
    string RuleId,
    string Thresholds);

/// <summary>One kept version of a profile, newest first.</summary>
public sealed record StatementToleranceVersionRow(
    int Version,
    string Origin,
    string Changed,
    string Reason,
    string Approval);

/// <summary>One threshold a pending loosening would change.</summary>
public sealed record StatementTolerancePendingChangeRow(
    string Category,
    string RuleId,
    string Setting,
    string Before,
    string After,
    string Direction);

/// <summary>
/// Settings → Statement tolerance profiles on the desktop. Reads the shared
/// <c>/api/reconciliation/tolerance-profiles</c> catalog the browser Settings screen consumes, so an
/// operator can see which thresholds statement matching applies and whether a loosening is waiting
/// for approval. Read-only: nothing here creates, revises, approves or withdraws a profile, and a failed
/// read shows as unavailable rather than as a default profile.
/// </summary>
public sealed class StatementToleranceProfilesViewModel : BindableBase
{
    internal const int DefaultCandidateDateWindowDays = 2;
    private const int MinutesPerDay = 24 * 60;

    private static readonly IReadOnlyDictionary<string, string> OriginLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [StatementToleranceProfileOrigins.BuiltIn] = "Built in",
        [StatementToleranceProfileOrigins.ImportedFromLegacyFile] = "Imported from tolerance-profiles.json",
        [StatementToleranceProfileOrigins.Edited] = "Edited"
    };

    private static readonly IReadOnlyDictionary<string, string> SettingLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["absoluteCashTolerance"] = "Amount",
        ["basisPointCashTolerance"] = "Basis points",
        ["settlementDateToleranceDays"] = "Settlement window",
        ["quantityTolerance"] = "Quantity",
        ["marketValueTolerance"] = "Market value",
        ["basisPointMarketValueTolerance"] = "Market value basis points",
        ["priceTolerance"] = "Price",
        ["candidateDateWindowDays"] = "Candidate date window",
        ["absorbedVarianceCap"] = "Absorbed variance limit",
        ["rule"] = "Whole rule"
    };

    private readonly IStatementToleranceProfilesApiClient _client;
    private StatementToleranceProfileCatalogDto? _catalog;
    private WorkstationTableModel<StatementToleranceRuleRow>? _rulesTable;
    private WorkstationTableModel<StatementToleranceVersionRow>? _historyTable;
    private WorkstationTableModel<StatementTolerancePendingChangeRow>? _pendingTable;
    private StatementToleranceProfileListItem? _selectedProfile;
    private string _statusText = "Loading tolerance profiles.";
    private bool _isLoading;
    private bool _isUnavailable;
    private string _currentVersionText = string.Empty;
    private string _candidateWindowText = string.Empty;
    private string _absorbedLimitText = string.Empty;
    private string _pendingHeadline = string.Empty;
    private string _pendingDetail = string.Empty;

    public StatementToleranceProfilesViewModel(IStatementToleranceProfilesApiClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => !IsLoading);
    }

    public IAsyncRelayCommand RefreshCommand { get; }

    public ObservableCollection<StatementToleranceProfileListItem> Profiles { get; } = [];

    public ObservableCollection<StatementToleranceRuleRow> CurrentRules { get; } = [];

    public ObservableCollection<StatementToleranceVersionRow> History { get; } = [];

    public ObservableCollection<StatementTolerancePendingChangeRow> PendingChanges { get; } = [];

    public ObservableCollection<string> CompatibilityNotes { get; } = [];

    public WorkstationTableModel<StatementToleranceRuleRow> RulesTable => _rulesTable ??= new(
        CurrentRules,
        [
            new("Category", nameof(StatementToleranceRuleRow.Category), 110),
            new("Rule", nameof(StatementToleranceRuleRow.RuleId), 160),
            new("Thresholds", nameof(StatementToleranceRuleRow.Thresholds), 560)
        ],
        "Current thresholds",
        "No rules",
        "This version has no cash, position or transaction rules.");

    public WorkstationTableModel<StatementToleranceVersionRow> HistoryTable => _historyTable ??= new(
        History,
        [
            new("Version", nameof(StatementToleranceVersionRow.Version), 70),
            new("Origin", nameof(StatementToleranceVersionRow.Origin), 150),
            new("Changed", nameof(StatementToleranceVersionRow.Changed), 230),
            new("Reason", nameof(StatementToleranceVersionRow.Reason), 260),
            new("Approval", nameof(StatementToleranceVersionRow.Approval), 360)
        ],
        "Version history",
        "No history",
        "The host returned no kept versions for this profile.");

    public WorkstationTableModel<StatementTolerancePendingChangeRow> PendingTable => _pendingTable ??= new(
        PendingChanges,
        [
            new("Category", nameof(StatementTolerancePendingChangeRow.Category), 100),
            new("Rule", nameof(StatementTolerancePendingChangeRow.RuleId), 140),
            new("Setting", nameof(StatementTolerancePendingChangeRow.Setting), 170),
            new("Before", nameof(StatementTolerancePendingChangeRow.Before), 180),
            new("After", nameof(StatementTolerancePendingChangeRow.After), 220),
            new("Direction", nameof(StatementTolerancePendingChangeRow.Direction), 90)
        ],
        "Proposed changes",
        "No itemised changes",
        "The host returned no itemised changes for this proposal.");

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
                RefreshCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>True when the last read failed or was refused; no profile is shown then.</summary>
    public bool IsUnavailable
    {
        get => _isUnavailable;
        private set => SetProperty(ref _isUnavailable, value);
    }

    public bool HasCatalog => _catalog is not null;

    public bool HasSelection => _selectedProfile is not null && FindSelected() is not null;

    public bool HasPending => FindSelected()?.Pending is not null;

    public bool HasCompatibilityNotes => CompatibilityNotes.Count > 0;

    public StatementToleranceProfileListItem? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
                ApplySelection();
        }
    }

    /// <summary>"Version N (origin): changed … by …. reason", plus the approval line when one is recorded.</summary>
    public string CurrentVersionText
    {
        get => _currentVersionText;
        private set => SetProperty(ref _currentVersionText, value);
    }

    public string CandidateWindowText
    {
        get => _candidateWindowText;
        private set => SetProperty(ref _candidateWindowText, value);
    }

    public string AbsorbedLimitText
    {
        get => _absorbedLimitText;
        private set => SetProperty(ref _absorbedLimitText, value);
    }

    public string PendingHeadline
    {
        get => _pendingHeadline;
        private set => SetProperty(ref _pendingHeadline, value);
    }

    public string PendingDetail
    {
        get => _pendingDetail;
        private set => SetProperty(ref _pendingDetail, value);
    }

    public Task InitializeAsync(CancellationToken ct = default) => RefreshAsync(ct);

    internal async Task RefreshAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        StatusText = "Loading tolerance profiles.";
        try
        {
            var response = await _client.GetCatalogAsync(ct).ConfigureAwait(true);
            Apply(response);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Apply(ApiResponse<StatementToleranceProfileCatalogDto>.Fail("The tolerance profile read failed.", isConnectionError: true));
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal void Apply(ApiResponse<StatementToleranceProfileCatalogDto> response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var previousSelection = _selectedProfile?.ProfileId;

        if (!response.Success || response.Data is null)
        {
            // A failed or refused read is not "no profiles" and never the built-in default.
            _catalog = null;
            Profiles.Clear();
            CompatibilityNotes.Clear();
            IsUnavailable = true;
            StatusText = FailureMessage(response);
            SelectedProfile = null;
            ApplySelection();
            RaiseCatalogState();
            return;
        }

        var catalog = response.Data;
        _catalog = catalog;
        IsUnavailable = false;

        CompatibilityNotes.Clear();
        foreach (var note in catalog.CompatibilityNotes ?? [])
            CompatibilityNotes.Add(note);

        Profiles.Clear();
        foreach (var profile in catalog.Profiles ?? [])
            Profiles.Add(ToListItem(profile, catalog.DefaultProfileId));

        StatusText = BuildStatus(catalog);
        SelectedProfile = Profiles.FirstOrDefault(item => string.Equals(item.ProfileId, previousSelection, StringComparison.Ordinal))
            ?? Profiles.FirstOrDefault(item => string.Equals(item.ProfileId, catalog.DefaultProfileId, StringComparison.Ordinal))
            ?? Profiles.FirstOrDefault();
        ApplySelection();
        RaiseCatalogState();
    }

    private void RaiseCatalogState()
    {
        OnPropertyChanged(nameof(HasCatalog));
        OnPropertyChanged(nameof(HasCompatibilityNotes));
    }

    private StatementToleranceProfileDto? FindSelected()
        => _catalog is null || _selectedProfile is null
            ? null
            : _catalog.Profiles.FirstOrDefault(profile => string.Equals(profile.ProfileId, _selectedProfile.ProfileId, StringComparison.Ordinal));

    private void ApplySelection()
    {
        var profile = FindSelected();
        CurrentRules.Clear();
        History.Clear();
        PendingChanges.Clear();

        if (profile is null)
        {
            CurrentVersionText = string.Empty;
            CandidateWindowText = string.Empty;
            AbsorbedLimitText = string.Empty;
            PendingHeadline = string.Empty;
            PendingDetail = string.Empty;
        }
        else
        {
            CurrentVersionText = DescribeVersion(profile.Current);
            CandidateWindowText = DescribeCandidateWindow(profile.Current.Rules.CandidateDateWindowDays);
            AbsorbedLimitText = DescribeAbsorbedLimit(profile.Current.Rules.AbsorbedVarianceCap);
            foreach (var row in BuildRuleRows(profile.Current.Rules))
                CurrentRules.Add(row);
            foreach (var version in profile.History ?? [])
                History.Add(ToVersionRow(version));

            if (profile.Pending is { } pending)
            {
                PendingHeadline = string.Create(CultureInfo.InvariantCulture,
                    $"Version {pending.ProposedVersion} is waiting for approval");
                PendingDetail = DescribePending(pending, profile.Current.Version);
                foreach (var change in pending.Changes ?? [])
                    PendingChanges.Add(ToChangeRow(change));
            }
            else
            {
                PendingHeadline = string.Empty;
                PendingDetail = string.Empty;
            }
        }

        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasPending));
    }

    internal static string FailureMessage(ApiResponse<StatementToleranceProfileCatalogDto> response) => response.StatusCode switch
    {
        403 => "Tolerance profiles are unavailable: you do not have a permission that can read them.",
        401 => "Tolerance profiles are unavailable: sign in to the workstation host to read them.",
        503 => "Tolerance profiles are unavailable: this host has no tolerance profile store configured.",
        _ => "Tolerance profiles are unavailable: the catalog could not be loaded. Retry after the workstation API is reachable. No default thresholds are shown in its place."
    };

    internal static string BuildStatus(StatementToleranceProfileCatalogDto catalog)
    {
        var profiles = catalog.Profiles ?? [];
        if (profiles.Count == 0)
            return "This host returned no tolerance profiles.";
        var pending = profiles.Count(static profile => profile.Pending is not null);
        var count = string.Create(CultureInfo.InvariantCulture,
            $"{profiles.Count} {(profiles.Count == 1 ? "profile" : "profiles")}. Runs that name no profile use {catalog.DefaultProfileId}.");
        return pending == 0
            ? $"{count} No loosening is waiting for approval."
            : string.Create(CultureInfo.InvariantCulture,
                $"{count} {pending} {(pending == 1 ? "loosening is" : "loosenings are")} waiting for approval.");
    }

    internal static StatementToleranceProfileListItem ToListItem(StatementToleranceProfileDto profile, string defaultProfileId)
    {
        var badges = new List<string>(3);
        if (string.Equals(profile.ProfileId, defaultProfileId, StringComparison.Ordinal))
            badges.Add("Used when a run names none");
        if (profile.IsBuiltIn)
            badges.Add("Built in");
        if (profile.Pending is not null)
            badges.Add("Loosening waiting for approval");
        return new StatementToleranceProfileListItem(
            profile.ProfileId,
            string.Create(CultureInfo.InvariantCulture, $"Version {profile.Current.Version}"),
            string.Join(" · ", badges),
            profile.Pending is not null);
    }

    internal static IReadOnlyList<StatementToleranceRuleRow> BuildRuleRows(StatementToleranceRulesDto rules)
    {
        var rows = new List<StatementToleranceRuleRow>();
        foreach (var rule in rules.CashRules ?? [])
        {
            var bps = rule.BasisPointCashTolerance is { } basisPoints
                ? $" or {Number(basisPoints)} bps of the expected amount (the larger applies)"
                : string.Empty;
            rows.Add(new("Cash", rule.RuleId,
                $"Amount ±{Number(rule.AbsoluteCashTolerance)} run currency{bps}; settlement window {SettlementWindow(rule.SettlementDateToleranceDays)}"));
        }

        foreach (var rule in rules.PositionRules ?? [])
        {
            var bps = rule.BasisPointMarketValueTolerance is { } basisPoints and > 0m
                ? $" or {Number(basisPoints)} bps of the expected value (the larger applies)"
                : string.Empty;
            rows.Add(new("Position", rule.RuleId,
                $"Quantity ±{Number(rule.QuantityTolerance)} units; market value ±{Number(rule.MarketValueTolerance)} run currency{bps}; price ±{Number(rule.PriceTolerance)} per unit"));
        }

        foreach (var rule in rules.TransactionRules ?? [])
            rows.Add(new("Transaction", rule.RuleId,
                $"Amount ±{Number(rule.AbsoluteCashTolerance)} run currency; settlement window {SettlementWindow(rule.SettlementDateToleranceDays)}; price ±{Number(rule.PriceTolerance)} per unit"));

        return rows;
    }

    internal static string DescribeCandidateWindow(int? days) => days is { } value
        ? string.Create(CultureInfo.InvariantCulture, $"{value} business {(value == 1 ? "day" : "days")}")
        : string.Create(CultureInfo.InvariantCulture, $"{DefaultCandidateDateWindowDays} business days (default)");

    internal static string DescribeAbsorbedLimit(decimal? cap) => cap is { } value
        ? $"{Number(value)} base currency per run"
        : "No limit";

    internal static string DescribeVersion(StatementToleranceProfileVersionDto version)
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"Version {version.Version} ({OriginLabel(version.Origin)}): changed {Timestamp(version.ChangedAtUtc)} by {version.ChangedBy}. {version.Reason}");
        var approval = ApprovalLine(version);
        return approval.Length == 0 ? text : $"{text} {approval}";
    }

    internal static StatementToleranceVersionRow ToVersionRow(StatementToleranceProfileVersionDto version)
    {
        var approval = ApprovalLine(version);
        return new StatementToleranceVersionRow(
            version.Version,
            OriginLabel(version.Origin),
            $"{Timestamp(version.ChangedAtUtc)} by {version.ChangedBy}",
            version.Reason,
            approval.Length == 0 ? "No second approval needed" : approval);
    }

    /// <summary>
    /// "Approved by X on DATE, effective for statement periods ending on or after DATE." Empty when
    /// the version needed no second person.
    /// </summary>
    internal static string ApprovalLine(StatementToleranceProfileVersionDto version)
    {
        if (string.IsNullOrWhiteSpace(version.ApprovedBy))
            return string.Empty;
        var when = version.ApprovedAtUtc is { } approvedAt ? $" on {Timestamp(approvedAt)}" : string.Empty;
        var effective = version.EffectiveFrom is { } from
            ? $", effective for statement periods ending on or after {from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : string.Empty;
        return $"Approved by {version.ApprovedBy}{when}{effective}.";
    }

    internal static string DescribePending(StatementTolerancePendingRevisionDto pending, int currentVersion)
    {
        var runsUse = pending.InForceVersion is null
            ? string.Create(CultureInfo.InvariantCulture, $"version {currentVersion}")
            : "the version already in force for their period";
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"Proposed by {pending.ProposedBy} on {Timestamp(pending.ProposedAtUtc)}, from version {pending.BaseVersion}: {pending.Reason} Runs keep using {runsUse} until someone other than the proposer approves it. Approving or withdrawing is done from the browser Settings screen.");
        if (pending.DefaultEffectiveFrom is { } defaultFrom)
            detail = string.Create(CultureInfo.InvariantCulture,
                $"{detail} Approved without a date, it applies to statement periods ending on or after {defaultFrom:yyyy-MM-dd}; an earlier date must be confirmed.");
        if (pending.InForceVersion is { } inForce && pending.ChangesFromInForce is { Count: > 0 } fromInForce)
            detail = string.Create(CultureInfo.InvariantCulture,
                $"{detail} Version {inForce} is in force today; approved from today, today's limits would change from it: {DescribeChanges(fromInForce)}.");
        // An earlier start also replaces versions that governed other periods; name each one's changes too.
        var periods = pending.InForcePeriods ?? [];
        for (var index = 0; index < periods.Count - 1; index++)
        {
            var period = periods[index];
            if (period.Version != pending.BaseVersion && period.Version != pending.InForceVersion && period.Changes.Count > 0)
                detail = string.Create(CultureInfo.InvariantCulture,
                    $"{detail} Version {period.Version} is in force for periods ending before {periods[index + 1].From:yyyy-MM-dd}; approved from an earlier date, it would change: {DescribeChanges(period.Changes)}.");
        }

        return detail;
    }

    private static string DescribeChanges(IEnumerable<StatementToleranceChangeDto> changes) => string.Join("; ", changes.Select(ToChangeRow)
        .Select(static row => $"{row.Category} {row.RuleId} {row.Setting}: {row.Before} → {row.After}"));

    internal static StatementTolerancePendingChangeRow ToChangeRow(StatementToleranceChangeDto change)
    {
        var setting = SettingLabels.TryGetValue(change.Setting, out var label) ? label : change.Setting;
        var ruleId = string.Equals(change.RuleId, "profile", StringComparison.Ordinal) ? "Whole profile" : change.RuleId;
        return change.Direction switch
        {
            "Added" => new(change.Category, ruleId, setting, "Not in this profile", "Added (another way for rows to match)", change.Direction),
            "Removed" => new(change.Category, ruleId, setting, "In this profile", "Removed", change.Direction),
            _ => new(change.Category, ruleId, setting, ChangeValue(change.Setting, change.Before), ChangeValue(change.Setting, change.After), change.Direction)
        };
    }

    internal static string ChangeValue(string setting, decimal? value) => setting switch
    {
        "candidateDateWindowDays" => value is { } days
            ? string.Create(CultureInfo.InvariantCulture, $"{Number(days)} business {(days == 1m ? "day" : "days")}")
            : string.Create(CultureInfo.InvariantCulture, $"{DefaultCandidateDateWindowDays} business days (default)"),
        "absorbedVarianceCap" => DescribeAbsorbedLimit(value),
        "settlementDateToleranceDays" => value is { } window ? SettlementWindow(window) : "None",
        _ => value is { } number ? Number(number) : "None"
    };

    /// <summary>Days as the shortest exact unit, matching the browser: <c>5m</c>, <c>2h</c>, <c>1d</c>, <c>1.5d</c>.</summary>
    internal static string SettlementWindow(decimal days)
    {
        var minutes = Math.Round(days * MinutesPerDay, 3);
        if (minutes == 0m)
            return "0d";
        if (minutes == decimal.Truncate(minutes) && minutes < 60m)
            return $"{Number(minutes)}m";
        var hours = minutes / 60m;
        if (hours == decimal.Truncate(hours) && hours < 24m)
            return $"{Number(hours)}h";
        return $"{Number(days)}d";
    }

    private static string OriginLabel(string origin)
        => OriginLabels.TryGetValue(origin, out var label) ? label : origin;

    private static string Number(decimal value)
        => value.ToString("0.############", CultureInfo.InvariantCulture);

    private static string Timestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
