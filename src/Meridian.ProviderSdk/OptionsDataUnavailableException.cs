namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>Why an options read cannot establish a complete, usable result.</summary>
public enum OptionsDataOutcome
{
    Unavailable,
    Incomplete
}

/// <summary>
/// An explicit failed options read, distinct from a successful empty listing. Existing options
/// routing treats this as unavailable evidence and tries its next configured provider.
/// Messages contain fixed reason codes, never request URLs, response bodies or credentials.
/// </summary>
public sealed class OptionsDataUnavailableException : Exception
{
    public OptionsDataUnavailableException(OptionsDataOutcome outcome, string reasonCode, int pagesRead = 0)
        : base($"Options data is {outcome}: {reasonCode}.")
    {
        Outcome = outcome;
        ReasonCode = reasonCode;
        PagesRead = pagesRead;
    }

    public OptionsDataOutcome Outcome { get; }
    public string ReasonCode { get; }
    public int PagesRead { get; }
}
