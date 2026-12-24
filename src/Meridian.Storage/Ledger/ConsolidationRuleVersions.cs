namespace Meridian.Storage.Ledger;

/// <summary>
/// The reviewed consolidation rule versions and what each one does. Every caller that needs to know
/// whether a version is governed, translates, eliminates income or admits majority-owned members
/// asks here, so a new version is added in one place.
/// </summary>
public static class ConsolidationRuleVersions
{
    public const string V1 = "w10-v1";
    public const string V2 = "w10-v2";
    public const string V3 = "w10-v3";
    public const string V4 = "w10-v4";

    /// <summary>
    /// Majority-owned members consolidated in full: intercompany balances and income are eliminated at
    /// 100%, and each member's ownership share is retained so noncontrolling interest can be derived.
    /// </summary>
    public const string V5 = "w10-v5";

    /// <summary>Each dedicated consolidation policy id and the rule version it carries.</summary>
    public static IReadOnlyList<(string PolicyId, string Version)> DedicatedPolicies { get; } =
    [
        ("consolidation-v1", V1),
        ("consolidation-v2", V2),
        ("consolidation-v3", V3),
        ("consolidation-v4", V4),
        ("consolidation-v5", V5)
    ];

    public static bool IsKnown(string? version) => version is V1 or V2 or V3 or V4 or V5;

    /// <summary>Governed versions use stable account bindings and multi-entity perimeters.</summary>
    public static bool IsGoverned(string? version) => version is V2 or V3 or V4 or V5;

    public static bool Translates(string? version) => version is V3 or V4 or V5;

    public static bool EliminatesIncome(string? version) => version is V4 or V5;

    public static bool AdmitsMajorityOwnedMembers(string? version) => version is V5;

    public static bool IsDedicatedPolicy(string? policyId, string? version)
    {
        foreach (var pair in DedicatedPolicies)
        {
            if (string.Equals(pair.PolicyId, policyId, StringComparison.Ordinal)
                && string.Equals(pair.Version, version, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
