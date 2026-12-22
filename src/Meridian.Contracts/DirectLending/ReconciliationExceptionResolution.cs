namespace Meridian.Contracts.DirectLending;

/// <summary>Shared rule for repeating a loan reconciliation exception resolution.</summary>
public static class ReconciliationExceptionResolution
{
    /// <summary>
    /// A resolution is recorded once. Repeating the same resolution (for example after a lost response)
    /// returns the retained record; a different note or operator is refused rather than overwriting it.
    /// </summary>
    public static void EnsureSame(ReconciliationExceptionDto retained, string resolutionNote, string? assignedTo)
    {
        ArgumentNullException.ThrowIfNull(retained);
        if (!string.Equals(retained.ResolutionNote, resolutionNote, StringComparison.Ordinal)
            || !string.Equals(retained.AssignedTo, assignedTo, StringComparison.Ordinal))
        {
            throw new DirectLendingCommandException(new DirectLendingCommandError(DirectLendingErrorCode.Conflict,
                "This exception already has a recorded resolution. Reload it to see who resolved it and why."));
        }
    }
}
