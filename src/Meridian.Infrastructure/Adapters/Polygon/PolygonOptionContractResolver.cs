using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using static Meridian.Infrastructure.Adapters.Core.OptionContractValidation;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Admits only native identities whose reported terms can be represented without contractual
/// defaults. Security Master supplies current governed terms, never historical visibility proof.
/// </summary>
internal sealed class PolygonOptionContractResolver(ISecurityMasterQueryService? securityMaster, TimeProvider? timeProvider = null)
{
    private readonly OptionContractValidation _validation = new("polygon", securityMaster, timeProvider);

    public async Task<OptionContractSpec> ResolveAsync(
        string underlying, PolygonContractReference reference, PolygonContractDetails? details, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var identity = ParseIdentity(reference.Ticker);
        ValidateAdditionalUnderlyings(reference.AdditionalUnderlyings);
        if (reference.UnderlyingTicker is { } returnedUnderlying && !Same(returnedUnderlying, underlying))
            throw Unavailable("underlying_identity_mismatch");

        var expiry = ReadDate(reference.ExpirationDate);
        var right = ReadRight(reference.ContractType);
        var cfi = ReadCfi(reference.Cfi);
        var style = Agree(ReadStyle(reference.ExerciseStyle), cfi.Style);
        var strike = reference.StrikePrice;
        var multiplier = reference.SharesPerContract;
        var instrumentType = Agree(ReadInstrumentType(reference.UnderlyingType), cfi.InstrumentType);
        if (reference.Type is { } contractType && !Same(contractType, "standard"))
            throw Unavailable("unsupported_contract_classification");

        OptionMasteredTerms? mastered;
        try
        {
            mastered = await _validation.ReadMasteredTermsAsync(underlying, reference.Ticker!, reference.Ticker![2..], ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OptionsDataUnavailableException)
        {
            ct.ThrowIfCancellationRequested();
            throw Unavailable("security_master_unavailable");
        }
        if (mastered is { } terms)
        {
            expiry = Agree(expiry, terms.Expiry);
            right = Agree(right, terms.Right);
            style = Agree(style, terms.Style);
            strike = Agree(strike, terms.Strike);
            multiplier = Agree(multiplier, terms.Multiplier);
            instrumentType = Agree(instrumentType, terms.InstrumentType);
        }

        // Missing native type is not evidence of a standard contract. Only an explicitly
        // governed, unadjusted vanilla Option definition may complement that omission.
        if (reference.Type is null && mastered?.IsGovernedStandard != true)
            throw Unavailable("contract_classification_unavailable");
        if (reference.UnderlyingTicker is null && mastered?.UnderlyingBound != true)
            throw Unavailable("contract_underlying_unavailable");
        if (instrumentType is null || expiry is null || right is null || style is null || strike is null || multiplier is null)
            throw Unavailable("contract_terms_unavailable");
        ValidateMultiplier(multiplier.Value);
        if (strike <= 0 || expiry != identity.Expiry || right != identity.Right || strike != identity.Strike)
            throw Unavailable("contract_identity_mismatch");
        if (!Same(identity.Root, underlying) && mastered?.IsGovernedStandard != true)
            throw Unavailable("contract_root_unverified");

        ValidateCfi(reference.Cfi, right.Value, style.Value, instrumentType.Value);
        // This adapter admits documented US standard options only. It does not invent a
        // listing exchange: Polygon is a data vendor, not the contract's exchange.
        var resolved = new OptionContractSpec(underlying, strike.Value, expiry.Value, right.Value,
            style.Value, checked((ushort)multiplier.Value), Exchange: string.Empty, Currency: "USD",
            OccSymbol: reference.Ticker, InstrumentType: instrumentType.Value);
        if (details is not null)
            ValidateSnapshot(reference, details, resolved);
        ct.ThrowIfCancellationRequested();
        return resolved;
    }

    /// <summary>Compares a snapshot with the already resolved reference from the same acquisition.</summary>
    internal static void ValidateSnapshot(
        PolygonContractReference reference, PolygonContractDetails details, OptionContractSpec resolved)
    {
        if (details.Ticker is null || !string.Equals(reference.Ticker, details.Ticker, StringComparison.Ordinal))
            throw Unavailable("snapshot_contract_identity_mismatch");
        var identity = ParseIdentity(details.Ticker);
        if (identity.Expiry != resolved.Expiration || identity.Right != resolved.Right || identity.Strike != resolved.Strike)
            throw Unavailable("snapshot_contract_identity_mismatch");
        if (details.UnderlyingTicker is { } underlying && !Same(underlying, resolved.UnderlyingSymbol))
            throw Unavailable("underlying_identity_mismatch");
        Agree(ReadDate(details.ExpirationDate), resolved.Expiration);
        Agree(ReadRight(details.ContractType), resolved.Right);
        Agree(ReadStyle(details.ExerciseStyle), resolved.Style);
        Agree(details.StrikePrice, resolved.Strike);
        Agree(details.SharesPerContract, (decimal)resolved.Multiplier);
        Agree(ReadInstrumentType(details.UnderlyingType), resolved.InstrumentType);
        if (details.Type is { } type && !Same(type, "standard"))
            throw Unavailable("unsupported_contract_classification");
        ValidateAdditionalUnderlyings(details.AdditionalUnderlyings);
        ValidateCfi(details.Cfi, resolved.Right, resolved.Style, resolved.InstrumentType);
        if (reference.Cfi is not null && details.Cfi is not null && !Same(reference.Cfi, details.Cfi))
            throw Unavailable("contract_terms_conflict");
    }

    private static NativeIdentity ParseIdentity(string? ticker)
    {
        if (ticker is null || !ticker.StartsWith("O:", StringComparison.Ordinal) || ticker.Length is < 18 or > 23)
            throw Unavailable("invalid_contract_identity");
        var value = ticker.AsSpan(2);
        var root = value[..^15];
        foreach (var character in root)
        {
            if (char.IsAsciiDigit(character))
                throw Unavailable("adjusted_contract_unsupported");
            if (character is < 'A' or > 'Z')
                throw Unavailable("invalid_contract_identity");
        }
        foreach (var character in value[^15..^9])
            if (!char.IsAsciiDigit(character))
                throw Unavailable("invalid_contract_identity");
        foreach (var character in value[^8..])
            if (!char.IsAsciiDigit(character))
                throw Unavailable("invalid_contract_identity");
        var date = "20" + value[^15..^9].ToString();
        if (!DateOnly.TryParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry) ||
            !int.TryParse(value[^8..], NumberStyles.None, CultureInfo.InvariantCulture, out var strikeMillis) || strikeMillis <= 0)
            throw Unavailable("invalid_contract_identity");
        var right = value[^9] switch
        {
            'C' => OptionRight.Call,
            'P' => OptionRight.Put,
            _ => throw Unavailable("invalid_contract_identity")
        };
        return new(root.ToString(), expiry, right, strikeMillis / 1000m);
    }

    private static InstrumentType? ReadInstrumentType(string? value) => value?.ToLowerInvariant() switch
    {
        null => null,
        "equity" => InstrumentType.EquityOption,
        "index" => InstrumentType.IndexOption,
        _ => throw Unavailable("unsupported_contract_classification")
    };

    private static void ValidateAdditionalUnderlyings(JsonElement? value)
    {
        if (value is null || value.Value.ValueKind == JsonValueKind.Null)
            return;
        if (value.Value.ValueKind != JsonValueKind.Array)
            throw Unavailable("malformed_additional_underlyings");
        if (value.Value.GetArrayLength() != 0)
            throw Unavailable("adjusted_contract_unsupported");
    }

    private static void ValidateCfi(string? value, OptionRight right, OptionStyle style, InstrumentType instrumentType)
    {
        if (value is null)
            return;
        if (value.Length != 6 || value.Any(character => character is < 'A' or > 'Z') || value[0] != 'O' ||
            value[1] != (right == OptionRight.Call ? 'C' : 'P') ||
            value[2] != 'X' && value[2] != (style == OptionStyle.American ? 'A' : 'E') ||
            value[3] != 'X' && value[3] != (instrumentType == InstrumentType.EquityOption ? 'S' : 'I') ||
            value[4] is not ('C' or 'P' or 'X') || value[5] is not ('S' or 'X'))
            throw Unavailable("contract_classification_conflict");
    }

    /// <summary>
    /// CFI can declare exercise style and underlying class. Its last S means standardized terms,
    /// not a vanilla payoff, so it cannot replace missing Polygon type=standard or governed terms.
    /// Sources: https://www.eurex.com/resource/blob/205142/05a8f1b13c3e5615505abb3af3696775/data/ec16132e.pdf
    /// and https://massive.com/docs/rest/options/contracts/all-contracts .
    /// </summary>
    private static (OptionStyle? Style, InstrumentType? InstrumentType) ReadCfi(string? value)
    {
        if (value is null)
            return (null, null);
        if (value.Length != 6 || value.Any(character => character is < 'A' or > 'Z') || value[0] != 'O')
            throw Unavailable("contract_classification_conflict");
        OptionStyle? style = value[2] switch
        {
            'A' => OptionStyle.American,
            'E' => OptionStyle.European,
            'X' => null,
            _ => throw Unavailable("unsupported_exercise_style")
        };
        InstrumentType? instrumentType = value[3] switch
        {
            'S' => InstrumentType.EquityOption,
            'I' => InstrumentType.IndexOption,
            'X' => null,
            _ => throw Unavailable("unsupported_contract_classification")
        };
        return (style, instrumentType);
    }

    private static OptionsDataUnavailableException Unavailable(string reason) =>
        new(OptionsDataOutcome.Unavailable, reason, pagesRead: 0);

    private sealed record NativeIdentity(string Root, DateOnly Expiry, OptionRight Right, decimal Strike);

}
