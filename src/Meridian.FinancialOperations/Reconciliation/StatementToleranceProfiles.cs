using System.Text.Json.Serialization;
using Meridian.FSharp.Ledger;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed record StatementToleranceProfile(
    string ProfileId,
    int Version,
    IReadOnlyList<CashToleranceRule> CashRules,
    IReadOnlyList<PositionToleranceRule> PositionRules,
    IReadOnlyList<TransactionToleranceRule> TransactionRules)
{
    public const string DefaultProfileId = "statement-default";
    public const int DefaultProfileVersion = 1;

    /// <summary>Business days either side of a trade date within which an unmatched pair is still offered for review.</summary>
    public const int DefaultCandidateDateWindowDays = 2;

    /// <summary>
    /// Business days either side of a trade date within which an unmatched transaction pair is still
    /// offered to an operator as a candidate. Widening it is a loosening.
    /// </summary>
    public int CandidateDateWindowDays { get; init; } = DefaultCandidateDateWindowDays;

    /// <summary>
    /// The most a run may accept inside tolerance in total, in base currency, summed over the absolute
    /// amount differences of its within-tolerance matches. Null sets no limit. A run whose total exceeds it
    /// raises one review break that cites every absorbed match.
    /// </summary>
    public decimal? AbsorbedVarianceCap { get; init; }

    public static StatementToleranceProfile Default { get; } = new(
        DefaultProfileId,
        DefaultProfileVersion,
        [new CashToleranceRule("cash-default-absolute-v1", 0.01m, null, TimeSpan.FromMinutes(5))],
        [new PositionToleranceRule("position-default-v1", 0.0001m, 0m, 0m)],
        [new TransactionToleranceRule("transaction-default-v1", 0.01m, TimeSpan.FromDays(0), 0m)]);
}

public sealed record CashToleranceRule(
    string RuleId,
    decimal AbsoluteCashTolerance,
    decimal? BasisPointCashTolerance,
    TimeSpan SettlementDateTolerance)
{
    internal CashTolerance Limits => new(AbsoluteCashTolerance, BasisPointCashTolerance, SettlementDateTolerance);

    public bool Allows(decimal expectedAmountBase, decimal actualAmountBase, TimeSpan settlementDateDelta, out decimal allowedTolerance)
    {
        var limits = Limits;
        allowedTolerance = limits.AllowedFor(expectedAmountBase);
        return limits.Allows(expectedAmountBase, actualAmountBase, settlementDateDelta);
    }
}

public sealed record PositionToleranceRule(
    string RuleId,
    decimal QuantityTolerance,
    decimal MarketValueTolerance,
    decimal PriceTolerance)
{
    /// <summary>
    /// Basis points of the expected market value. The larger of this and <see cref="MarketValueTolerance"/>
    /// applies. A stated price may then differ by the same basis points. Null or zero adds nothing.
    /// Omitted from JSON when null so fingerprints of runs retained before it existed still verify.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BasisPointMarketValueTolerance { get; init; }

    internal PositionTolerance Limits =>
        new(QuantityTolerance, MarketValueTolerance, PriceTolerance, BasisPointMarketValueTolerance);

    public bool Allows(decimal expectedQuantity, decimal actualQuantity, decimal expectedMarketValue, decimal actualMarketValue, decimal expectedPrice, decimal actualPrice) =>
        Limits.Allows(expectedQuantity, actualQuantity, expectedMarketValue, actualMarketValue, expectedPrice, actualPrice);
}

public sealed record TransactionToleranceRule(
    string RuleId,
    decimal AbsoluteCashTolerance,
    TimeSpan SettlementDateTolerance,
    decimal PriceTolerance)
{
    internal TransactionTolerance Limits => new(AbsoluteCashTolerance, SettlementDateTolerance, PriceTolerance);

    public bool Allows(decimal expectedAmount, decimal actualAmount, TimeSpan settlementDateDelta, decimal expectedPrice, decimal actualPrice) =>
        Limits.Allows(expectedAmount, actualAmount, settlementDateDelta, expectedPrice, actualPrice);
}

/// <summary>
/// Resolves the tolerance profile used by statement matching.
/// </summary>
public interface IStatementToleranceProfileProvider
{
    ValueTask<StatementToleranceProfile> GetProfileAsync(string profileId, CancellationToken ct = default);

    /// <summary>
    /// The version that applies to a statement period ending on <paramref name="periodEnd"/>. A provider
    /// without effective dates returns its current version.
    /// </summary>
    ValueTask<StatementToleranceProfile> GetProfileAsync(string profileId, DateOnly periodEnd, CancellationToken ct = default)
        => GetProfileAsync(profileId, ct);
}

/// <summary>
/// Resolves configured statement tolerance profiles from an in-process catalog.
/// </summary>
public sealed class InMemoryStatementToleranceProfileProvider : IStatementToleranceProfileProvider
{
    private readonly IReadOnlyDictionary<string, StatementToleranceProfile> _profiles;

    public InMemoryStatementToleranceProfileProvider(IEnumerable<StatementToleranceProfile>? profiles = null)
    {
        var registeredProfiles = profiles ?? new[] { StatementToleranceProfile.Default };
        _profiles = registeredProfiles
            .GroupBy(static profile => profile.ProfileId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.OrderByDescending(static profile => profile.Version).First(), StringComparer.OrdinalIgnoreCase);
    }

    public ValueTask<StatementToleranceProfile> GetProfileAsync(string profileId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ct.ThrowIfCancellationRequested();

        if (_profiles.TryGetValue(profileId, out var profile))
        {
            return ValueTask.FromResult(profile);
        }

        throw new KeyNotFoundException($"Statement tolerance profile '{profileId}' was not registered.");
    }
}
