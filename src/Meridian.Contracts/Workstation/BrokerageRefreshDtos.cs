namespace Meridian.Contracts.Workstation;

/// <summary>Null time disables the schedule. Link and revision come from the last operator review.</summary>
public sealed record BrokerageRefreshChange(Guid LinkId, Guid? ExpectedRevision, string? UtcTime);

public sealed record BrokerageRefreshStatus(Guid? Revision, string? UtcTime, bool MatchesLink, string? Owner,
    DateTimeOffset? NextAt, DateTimeOffset? AttemptedAt, string? Outcome);

/// <summary>Only the caller's retained account links. A schedule never grants trading permission.</summary>
public sealed record BrokerageRefreshAccount(Guid AccountId, string Name, Guid LinkId, string ProviderId,
    string? ConnectionId, string? Environment, string ExternalAccountSuffix, bool CanSchedule,
    bool CanDisable, BrokerageRefreshStatus Schedule, IReadOnlyList<string> Dependencies, BrokerOrderComparison Order);

/// <summary>Evidence comparison only. No account selection, reservation, order or grant is created.</summary>
public sealed record BrokerOrderComparison(string Intent, string State, string? Declared, string? Configured,
    string? Reported, DateTimeOffset? ReportedAt, IReadOnlyList<string> Reasons);
