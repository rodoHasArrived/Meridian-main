namespace Meridian.Connectivity.Fix;

/// <summary>
/// Configuration for one read-only FIX 4.4 drop-copy session. Bound from
/// <c>Connectivity:FixDropCopy</c>. The session is an initiator that receives execution reports
/// and never sends application messages.
/// </summary>
public sealed class FixDropCopyOptions
{
    public const string SectionKey = "Connectivity:FixDropCopy";
    public const string SupportedBeginString = "FIX.4.4";

    /// <summary>Nothing is registered or started unless this is true.</summary>
    public bool Enabled { get; set; }

    /// <summary>Provider id reported to the brokerage activity seam.</summary>
    public string ProviderId { get; set; } = "fix-drop-copy";

    public string DisplayName { get; set; } = "FIX drop copy (read-only)";

    public string BeginString { get; set; } = SupportedBeginString;

    public string SenderCompId { get; set; } = string.Empty;

    public string TargetCompId { get; set; } = string.Empty;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; }

    public int HeartbeatSeconds { get; set; } = 30;

    public int ReconnectSeconds { get; set; } = 15;

    /// <summary>
    /// The account (FIX tag 1) this session is authorized to observe. Reports naming another
    /// account, or no account, are quarantined rather than attributed.
    /// </summary>
    public string AccountId { get; set; } = string.Empty;

    /// <summary>
    /// ISO 4217 currency of the account. Fills in any other currency are quarantined; this source
    /// performs no FX conversion.
    /// </summary>
    public string AccountCurrency { get; set; } = string.Empty;

    /// <summary>
    /// Directory for QuickFIX/n sequence-number and message stores plus Meridian's admission
    /// journal. Must be durable across restarts for gap recovery to work.
    /// </summary>
    public string StateDirectory { get; set; } = string.Empty;

    /// <summary>Optional FIX Username (553) sent on Logon.</summary>
    public string? Username { get; set; }

    /// <summary>Optional FIX Password (554) sent on Logon. Never logged or reported.</summary>
    public string? Password { get; set; }

    /// <summary>
    /// When true, sequence numbers reset on every logon. Defaults to false so a reconnect asks the
    /// counterparty to resend anything missed while disconnected.
    /// </summary>
    public bool ResetSequenceOnLogon { get; set; }

    /// <summary>Largest tolerated amount by which TransactTime (60) may lie in the future.</summary>
    public TimeSpan MaximumFutureClockSkew { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Returns every configuration problem; an empty list means the session can start.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!string.Equals(BeginString, SupportedBeginString, StringComparison.Ordinal))
            errors.Add($"BeginString '{BeginString}' is not supported; only {SupportedBeginString} is.");
        if (string.IsNullOrWhiteSpace(ProviderId))
            errors.Add("ProviderId is required.");
        if (string.IsNullOrWhiteSpace(SenderCompId))
            errors.Add("SenderCompId is required.");
        if (string.IsNullOrWhiteSpace(TargetCompId))
            errors.Add("TargetCompId is required.");
        if (string.IsNullOrWhiteSpace(Host))
            errors.Add("Host is required.");
        if (Port is < 1 or > 65535)
            errors.Add("Port must be between 1 and 65535.");
        if (HeartbeatSeconds is < 1 or > 300)
            errors.Add("HeartbeatSeconds must be between 1 and 300.");
        if (ReconnectSeconds is < 1 or > 3600)
            errors.Add("ReconnectSeconds must be between 1 and 3600.");
        if (string.IsNullOrWhiteSpace(AccountId))
            errors.Add("AccountId is required; reports are attributed only to the configured account.");
        if (AccountCurrency.Length != 3 || !AccountCurrency.All(char.IsAsciiLetterUpper))
            errors.Add("AccountCurrency must be a three-letter upper-case ISO 4217 code.");
        if (string.IsNullOrWhiteSpace(StateDirectory))
            errors.Add("StateDirectory is required for sequence recovery and the admission journal.");
        if (MaximumFutureClockSkew < TimeSpan.Zero)
            errors.Add("MaximumFutureClockSkew cannot be negative.");
        return errors;
    }
}
