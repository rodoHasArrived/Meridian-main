using System.Text.RegularExpressions;

namespace Meridian.Infrastructure.Adapters.NasdaqTrader;

/// <summary>The instrument kind a listed security's name indicates.</summary>
public enum ListedInstrumentKind
{
    Unknown = 0,
    CommonEquity,
    PreferredEquity,

    /// <summary>Depositary shares each representing a fraction of a preferred share.</summary>
    PreferredDepositaryShare,

    /// <summary>Trust preferred or capital securities issued by a capital trust.</summary>
    TrustPreferred,

    /// <summary>American depositary shares or receipts over common shares.</summary>
    DepositaryReceipt,
    Fund,
    ExchangeTradedNote,

    /// <summary>Exchange-listed notes or debentures ("baby bonds").</summary>
    ExchangeTradedDebt,
    Warrant,
    Right,
    Unit
}

/// <summary>How strongly the name supports the classification.</summary>
public enum ListedClassificationConfidence
{
    None = 0,
    Medium,
    High
}

/// <summary>A name-based classification and the phrase that decided it.</summary>
public sealed record ListedSecurityClassification(
    ListedInstrumentKind Kind,
    ListedClassificationConfidence Confidence,
    string Reason)
{
    /// <summary>Whether the instrument is a preferred-like listed equity.</summary>
    public bool IsPreferredLike => Kind is
        ListedInstrumentKind.PreferredEquity or
        ListedInstrumentKind.PreferredDepositaryShare or
        ListedInstrumentKind.TrustPreferred;
}

/// <summary>
/// Classifies a listed security from its Nasdaq Trader directory name and ETF flag. This is a
/// discovery aid that proposes a kind for Security Master review. It is not an authoritative
/// terms source.
/// </summary>
/// <remarks>
/// Rule order matters. ETNs are checked before preferred wording so that a note tracking a
/// preferred-stock index is not read as preferred equity. Depositary shares count as preferred
/// only when the name also mentions preferred stock, because ADRs are also "American
/// Depositary Shares".
/// </remarks>
public static partial class ListedSecurityNameClassifier
{
    public static ListedSecurityClassification Classify(string securityName, bool isEtf)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(securityName);

        if (isEtf)
            return High(ListedInstrumentKind.Fund, "The directory ETF flag is Y.");

        if (ExchangeTradedNote().IsMatch(securityName))
            return High(ListedInstrumentKind.ExchangeTradedNote, "The name identifies an exchange-traded note.");

        if (TrustPreferred().IsMatch(securityName))
            return High(ListedInstrumentKind.TrustPreferred, "The name identifies trust preferred or capital-trust securities.");

        if (ClosedEndFund().IsMatch(securityName))
            return High(ListedInstrumentKind.Fund, "The name identifies a closed-end fund or business development company.");

        // "Preferred securities" alone also names preferred-income funds, so it only counts
        // when the issuer is not a fund.
        var mentionsPreferred = Preferred().IsMatch(securityName) ||
            (PreferredSecurities().IsMatch(securityName) && !FundName().IsMatch(securityName));
        if (DepositaryShares().IsMatch(securityName))
        {
            return mentionsPreferred
                ? High(ListedInstrumentKind.PreferredDepositaryShare, "The name identifies depositary shares over preferred stock.")
                : High(ListedInstrumentKind.DepositaryReceipt, "The name identifies depositary shares that do not represent preferred stock.");
        }

        if (DepositaryReceipt().IsMatch(securityName))
            return High(ListedInstrumentKind.DepositaryReceipt, "The name identifies a depositary receipt.");

        if (mentionsPreferred)
            return High(ListedInstrumentKind.PreferredEquity, "The name identifies preferred or preference shares.");

        if (Unit().IsMatch(securityName))
            return High(ListedInstrumentKind.Unit, "The name identifies units.");

        if (Warrant().IsMatch(securityName))
            return High(ListedInstrumentKind.Warrant, "The name identifies warrants.");

        if (Right().IsMatch(securityName))
            return High(ListedInstrumentKind.Right, "The name identifies rights.");

        if (ExchangeTradedDebt().IsMatch(securityName))
            return High(ListedInstrumentKind.ExchangeTradedDebt, "The name identifies listed notes or debentures.");

        if (CommonStock().IsMatch(securityName))
            return High(ListedInstrumentKind.CommonEquity, "The name identifies common stock or ordinary shares.");

        if (PreferredAbbreviation().IsMatch(securityName))
            return new(ListedInstrumentKind.PreferredEquity, ListedClassificationConfidence.Medium, "The name abbreviates preferred (Pfd/Pref) and needs confirmation.");

        return new(ListedInstrumentKind.Unknown, ListedClassificationConfidence.None, "The name contains no decisive instrument phrase.");
    }

    private static ListedSecurityClassification High(ListedInstrumentKind kind, string reason)
        => new(kind, ListedClassificationConfidence.High, reason);

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\b(ETNs?|exchange[- ]traded\s+notes?)\b", Options)]
    private static partial Regex ExchangeTradedNote();

    // A REIT is often "... Realty Trust" followed by "Preferred Series X", so "trust preferred"
    // only counts when it names the securities.
    [GeneratedRegex(@"\b(trust\s+preferred\s+securit(y|ies)|capital\s+trust|trust\s+originated\s+preferred|TruPS)\b", Options)]
    private static partial Regex TrustPreferred();

    // Nasdaq's own directory spells it both ways ("Depositary" and "Depository").
    [GeneratedRegex(@"\bdeposit[ao]ry\s+shares?\b", Options)]
    private static partial Regex DepositaryShares();

    [GeneratedRegex(@"\b(depositary\s+receipts?|ADRs?|ADSs?)\b", Options)]
    private static partial Regex DepositaryReceipt();

    [GeneratedRegex(@"\b((preferred|preference)\s+(stock|shares?|class|series|(limited\s+partnership\s+)?units?)|perpetual\s+preferred)\b", Options)]
    private static partial Regex Preferred();

    [GeneratedRegex(@"\bpreferred\s+securit(y|ies)\b", Options)]
    private static partial Regex PreferredSecurities();

    [GeneratedRegex(@"\b(fund|ETF)\b", Options)]
    private static partial Regex FundName();

    [GeneratedRegex(@"\b(closed[- ]end\s+fund|business\s+development\s+company)\b", Options)]
    private static partial Regex ClosedEndFund();

    [GeneratedRegex(@"\b(pfd|pref)\b\.?", Options)]
    private static partial Regex PreferredAbbreviation();

    // "Common Units" of a partnership are common equity, not SPAC-style units.
    [GeneratedRegex(@"(?<!\bcommon\s+)\bunits?\b", Options)]
    private static partial Regex Unit();

    [GeneratedRegex(@"\bwarrants?\b", Options)]
    private static partial Regex Warrant();

    [GeneratedRegex(@"\brights?\b", Options)]
    private static partial Regex Right();

    [GeneratedRegex(@"\b(notes?\s+due|senior\s+notes?|subordinated\s+notes?|debentures?)\b", Options)]
    private static partial Regex ExchangeTradedDebt();

    [GeneratedRegex(@"\b(common|ord(inary)?\.?\s+shares?|capital\s+stock|(registered|registry|voting)\s+shares|shares\s+of\s+beneficial\s+interest)\b", Options)]
    private static partial Regex CommonStock();
}
