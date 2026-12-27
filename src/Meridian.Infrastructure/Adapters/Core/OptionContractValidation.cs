using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>Shared native-to-governed option term agreement used by Polygon and Alpaca.
/// Current Security Master terms establish no historical visibility assertion.</summary>
internal sealed class OptionContractValidation(string providerId, ISecurityMasterQueryService? securityMaster, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    internal async Task<OptionMasteredTerms?> ReadMasteredTermsAsync(string underlying, string nativeTicker, string occSymbol, CancellationToken ct)
    {
        if (securityMaster is null)
            return null;
        var provider = await securityMaster.GetByIdentifierAsync(
            SecurityIdentifierKind.ProviderSymbol, nativeTicker, providerId, ct).ConfigureAwait(false);
        var occ = await securityMaster.GetByIdentifierAsync(
            SecurityIdentifierKind.OccOptionSymbol, occSymbol, null, ct).ConfigureAwait(false);
        if (provider is not null && occ is not null && provider.SecurityId != occ.SecurityId)
            throw Unavailable("security_master_identity_conflict");
        if (provider is not null && occ is not null && provider.Version != occ.Version)
            throw Unavailable("security_master_revision_conflict");
        if ((provider ?? occ) is not { } security)
            return null;
        if (security.AssetClass != SecurityAssetClassNames.Option || !IsCurrentSecurity(security))
            throw Unavailable("security_master_contract_unavailable");
        if (!Same(security.Currency, "USD"))
            throw Unavailable("unsupported_contract_currency");

        var json = security.AssetSpecificTerms;
        if (json.ValueKind != JsonValueKind.Object)
            throw Unavailable("security_master_terms_malformed");
        var adjusted = ReadBoolean(json, "isAdjusted");
        if (adjusted == true)
            throw Unavailable("adjusted_contract_unsupported");
        var expiry = ReadDate(ReadString(json, "expiry"));
        var right = ReadRight(ReadString(json, "putCall"));
        var style = ReadStyle(ReadString(json, "exerciseStyle"));
        var strike = ReadDecimal(json, "strike");
        var multiplier = ReadDecimal(json, "multiplier");
        InstrumentType? instrumentType = null;
        var underlyingBound = false;
        if (ReadString(json, "underlyingId") is { } underlyingIdText)
        {
            if (!Guid.TryParse(underlyingIdText, out var underlyingId) || underlyingId == Guid.Empty)
                throw Unavailable("security_master_terms_malformed");
            var linked = await securityMaster.GetByIdAsync(underlyingId, ct).ConfigureAwait(false);
            if (linked is null || !IsCurrentSecurity(linked) || !HasUnderlyingIdentifier(linked, underlying))
                throw Unavailable("security_master_underlying_unverified");
            instrumentType = linked.AssetClass switch
            {
                SecurityAssetClassNames.Equity => InstrumentType.EquityOption,
                SecurityAssetClassNames.InvestmentFund when Same(ReadString(linked.AssetSpecificTerms, "fundType"), "ETF")
                    => InstrumentType.EquityOption,
                SecurityAssetClassNames.OtherSecurity when Same(ReadString(linked.AssetSpecificTerms, "category"), "Index")
                    => InstrumentType.IndexOption,
                _ => throw Unavailable("unsupported_contract_classification")
            };
            underlyingBound = true;
        }
        var governedStandard = adjusted == false && underlyingBound && expiry.HasValue && right.HasValue &&
            style.HasValue && strike is > 0 && multiplier is > 0;
        return new(expiry, right, style, strike, multiplier, instrumentType, underlyingBound, governedStandard);
    }

    private bool IsCurrentSecurity(SecurityDetailDto security)
    {
        var now = _timeProvider.GetUtcNow();
        return security.Status == SecurityStatusDto.Active && security.EffectiveFrom <= now &&
            (security.EffectiveTo is null || now < security.EffectiveTo);
    }

    private bool HasUnderlyingIdentifier(SecurityDetailDto security, string underlying)
    {
        // GetById returns current terms. Validate the linked identifier's current validity;
        // no as-of or transaction-visibility assertion is made by this adapter.
        var now = _timeProvider.GetUtcNow();
        return security.Identifiers.Any(identifier =>
            (identifier.Kind == SecurityIdentifierKind.Ticker ||
             identifier.Kind == SecurityIdentifierKind.ProviderSymbol && Same(identifier.Provider, providerId)) &&
            Same(identifier.Value, underlying) && identifier.ValidFrom <= now &&
            (identifier.ValidTo is null || now < identifier.ValidTo));
    }

    internal static DateOnly? ReadDate(string? value)
    {
        if (value is null)
            return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        throw Unavailable("invalid_contract_expiration");
    }

    internal static OptionRight? ReadRight(string? value) => value?.ToLowerInvariant() switch
    {
        null => null,
        "call" => OptionRight.Call,
        "put" => OptionRight.Put,
        _ => throw Unavailable("unsupported_contract_right")
    };

    internal static OptionStyle? ReadStyle(string? value) => value?.ToLowerInvariant() switch
    {
        null => null,
        "american" => OptionStyle.American,
        "european" => OptionStyle.European,
        _ => throw Unavailable("unsupported_exercise_style")
    };

    internal static void ValidateMultiplier(decimal value)
    {
        if (value <= 0 || value > ushort.MaxValue || value != decimal.Truncate(value))
            throw Unavailable("unsupported_contract_multiplier");
    }

    internal static T? Agree<T>(T? source, T? mastered) where T : struct
    {
        if (source.HasValue && mastered.HasValue && !EqualityComparer<T>.Default.Equals(source.Value, mastered.Value))
            throw Unavailable("contract_terms_conflict");
        return source ?? mastered;
    }

    internal static string? ReadString(JsonElement terms, string key)
    {
        if (!TryRead(terms, key, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
            throw Unavailable("security_master_terms_malformed");
        return text;
    }

    internal static decimal? ReadDecimal(JsonElement terms, string key)
    {
        if (!TryRead(terms, key, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
            throw Unavailable("security_master_terms_malformed");
        return number;
    }

    internal static bool? ReadBoolean(JsonElement terms, string key)
    {
        if (!TryRead(terms, key, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Unavailable("security_master_terms_malformed")
        };
    }

    internal static bool TryRead(JsonElement terms, string key, out JsonElement value)
    {
        if (terms.ValueKind != JsonValueKind.Object)
            throw Unavailable("security_master_terms_malformed");
        return terms.TryGetProperty(key, out value) && value.ValueKind != JsonValueKind.Null;
    }

    internal static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static OptionsDataUnavailableException Unavailable(string reason) =>
        new(OptionsDataOutcome.Unavailable, reason);
}

internal sealed record OptionMasteredTerms(DateOnly? Expiry, OptionRight? Right, OptionStyle? Style, decimal? Strike,
    decimal? Multiplier, InstrumentType? InstrumentType, bool UnderlyingBound, bool IsGovernedStandard);
