namespace Meridian.Strategies.Promotions;

/// <summary>
/// Reads a promotion evidence reference of the form <c>CHECKLIST_ITEM:retained-evidence</c>.
/// The promotion gate and the operator readiness view both read these references; they share
/// this one reading so a reference the gate accepts is never one the readiness view cannot find.
/// </summary>
/// <remarks>
/// This is the format only. Which items a promotion requires stays with
/// <see cref="PromotionApprovalChecklist"/>, and what counts as valid evidence stays with each
/// caller: the gate enforces more than the readiness view reports.
/// </remarks>
public static class PromotionEvidenceReference
{
    private static readonly char[] TokenSeparators =
        ['/', '\\', '#', '?', '&', '=', ',', ';', ' ', '\t', '\r', '\n'];

    /// <summary>
    /// The checklist item a reference is filed under: the text before the first <c>:</c> (or the
    /// whole reference when there is none), normalized like a checklist item. Empty when blank.
    /// </summary>
    public static string GetRequirementKey(string? evidenceReference)
    {
        if (string.IsNullOrWhiteSpace(evidenceReference))
        {
            return string.Empty;
        }

        var separatorIndex = evidenceReference.IndexOf(':', StringComparison.Ordinal);
        return PromotionApprovalChecklist.NormalizeItem(
            separatorIndex >= 0 ? evidenceReference[..separatorIndex] : evidenceReference);
    }

    /// <summary>
    /// The retained evidence a reference cites: the trimmed text after the first <c>:</c>. Empty
    /// when the reference has no <c>:</c> or nothing after it.
    /// </summary>
    public static string GetValue(string? evidenceReference)
    {
        if (string.IsNullOrWhiteSpace(evidenceReference))
        {
            return string.Empty;
        }

        var separatorIndex = evidenceReference.IndexOf(':', StringComparison.Ordinal);
        return separatorIndex < 0 || separatorIndex == evidenceReference.Length - 1
            ? string.Empty
            : evidenceReference[(separatorIndex + 1)..].Trim();
    }

    /// <summary>
    /// Whether <paramref name="evidenceReferenceValue"/> names <paramref name="token"/> as a whole
    /// path, query or list segment (case-insensitive). A token that only appears inside a longer
    /// segment does not count, so override <c>OVR-1</c> is not satisfied by <c>OVR-12</c>.
    /// </summary>
    public static bool ContainsToken(string evidenceReferenceValue, string token)
    {
        if (string.Equals(evidenceReferenceValue, token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var segments = evidenceReferenceValue.Split(
            TokenSeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return segments.Any(segment => string.Equals(segment, token, StringComparison.OrdinalIgnoreCase));
    }
}
