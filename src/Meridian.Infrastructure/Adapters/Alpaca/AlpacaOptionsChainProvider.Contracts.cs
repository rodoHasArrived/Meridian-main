using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using static Meridian.Infrastructure.Adapters.Core.OptionContractValidation;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaOptionsChainProvider
{
    private async Task<Dictionary<string, AlpacaResolvedContract>> ResolveReferencesAsync(
        string underlying, DateOnly? expiration, AlpacaPageSet<AlpacaContractInfo> references, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = new Dictionary<string, AlpacaResolvedContract>(StringComparer.Ordinal);
        if (references.Items.Count == 0)
            return result;
        var asset = (await ReadPageAsync($"{_tradingApiBaseUrl}/v2/assets/{Uri.EscapeDataString(underlying)}",
            AlpacaOptionsJsonContext.Default.AlpacaOptionUnderlyingAsset, 0, ct).ConfigureAwait(false)).Value;
        if (!Same(asset.Symbol, underlying) || !Guid.TryParse(asset.Id, out var assetId) || assetId == Guid.Empty
            || asset.Status != "active")
            throw Failure(0, "underlying-identity-unverified");
        var instrumentType = asset.AssetClass switch
        {
            AlpacaAssetClassCodes.UsEquity => InstrumentType.EquityOption,
            "us_index" => InstrumentType.IndexOption,
            _ => throw Failure(0, "unsupported-contract-classification")
        };
        var payloads = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new Dictionary<Guid, string>();
        foreach (var row in references.Items)
        {
            ct.ThrowIfCancellationRequested();
            var native = row.Value;
            var identity = ParseIdentity(native.Symbol);
            if (!Guid.TryParse(native.Id, out var id) || id == Guid.Empty || native.Status != "active")
                throw Failure(0, "contract-identity-unverified");
            if ((native.RootSymbol is not null && !Same(native.RootSymbol, identity.Root)) || !Same(native.UnderlyingSymbol, underlying)
                || !Guid.TryParse(native.UnderlyingAssetId, out var linkedId) || linkedId != assetId)
                throw Failure(0, "underlying-identity-mismatch");
            var expiry = ReadDate(native.ExpirationDate);
            var right = ReadRight(native.Type);
            var style = ReadStyle(native.Style);
            if (expiry is null || right is null || style is null || native.StrikePrice is not > 0m || native.Multiplier is null)
                throw Failure(0, "contract-terms-unavailable");
            if (expiry != identity.Expiry || right != identity.Right || native.StrikePrice != identity.Strike)
                throw Failure(0, "contract-identity-mismatch");
            if (expiration is { } expected && expiry != expected)
                throw Failure(0, "returned-expiration-mismatch");
            var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
            if (expiration is null && (expiry < today || expiry > today.AddYears(ExpirationHorizonYears)))
                throw Failure(0, "returned-expiration-outside-window");
            ValidateMultiplier(native.Multiplier.Value);
            ValidateDeliverables(native, assetId, instrumentType, identity.Root);
            if (native.OpenInterest is < 0)
                throw Failure(0, "invalid-open-interest");
            if (native.OpenInterestDate is { } oiDate &&
                (!DateOnly.TryParseExact(oiDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    || day > DateOnly.FromDateTime(row.ReceivedAt.UtcDateTime)))
                throw Failure(0, "invalid-open-interest-date");

            OptionMasteredTerms? mastered;
            try
            {
                mastered = await _validation.ReadMasteredTermsAsync(underlying, native.Symbol!, native.Symbol!, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OptionsDataUnavailableException) { throw; }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                throw Failure(0, "security-master-unavailable");
            }
            if (mastered is { } terms)
            {
                Agree(expiry, terms.Expiry);
                Agree(right, terms.Right);
                Agree(style, terms.Style);
                Agree(native.StrikePrice, terms.Strike);
                Agree(native.Multiplier, terms.Multiplier);
                Agree<InstrumentType>(instrumentType, terms.InstrumentType);
            }
            if (!Same(identity.Root, underlying) && mastered?.IsGovernedStandard != true)
                throw Failure(0, "contract-root-unverified");
            var serialized = JsonSerializer.Serialize(native, AlpacaOptionsJsonContext.Default.AlpacaContractInfo);
            if (payloads.TryGetValue(native.Symbol!, out var previous) && previous != serialized)
                throw Failure(references.PagesRead, "conflicting-contract-duplicate");
            if (ids.TryGetValue(id, out var previousSymbol) && previousSymbol != native.Symbol)
                throw Failure(references.PagesRead, "conflicting-native-contract-id");
            payloads[native.Symbol!] = serialized;
            ids[id] = native.Symbol!;
            result[native.Symbol!] = new(new OptionContractSpec(underlying, identity.Strike, expiry.Value, right.Value,
                style.Value, checked((ushort)native.Multiplier.Value), Exchange: string.Empty, Currency: "USD",
                OccSymbol: native.Symbol, InstrumentType: instrumentType), row);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static void ValidateDeliverables(AlpacaContractInfo native, Guid assetId, InstrumentType type, string root)
    {
        // Index classification is verified, never relabelled as equity. Spot index observations
        // and settlement conventions cannot be represented by this equity-chain workflow yet.
        if (type == InstrumentType.IndexOption)
            throw Failure(0, "index-options-unsupported");
        if (root.Any(char.IsAsciiDigit))
            throw Failure(0, "adjusted-contract-unsupported");
        if (native.Deliverables is not { Count: 1 } deliverables || deliverables[0] is not { } value)
            throw Failure(0, "deliverables-unavailable-or-unsupported");
        if (value.DelayedSettlement != false)
            throw Failure(0, "deliverable-settlement-unresolved");
        if (value.Type != "equity" || !Same(value.Symbol, native.UnderlyingSymbol)
            || !Guid.TryParse(value.AssetId, out var deliverableId) || deliverableId != assetId
            || value.Amount is not > 0m || value.Amount != native.Size || value.Amount != native.Multiplier
            || value.AllocationPercentage != 100m)
            throw Failure(0, "adjusted-deliverables-unsupported");
        if (value.SettlementType is not ("T+0" or "T+1" or "T+2" or "T+3" or "T+4" or "T+5")
            || value.SettlementMethod != "CCC")
            throw Failure(0, "deliverable-settlement-unsupported");
    }

    private static AlpacaNativeIdentity ParseIdentity(string? symbol)
    {
        if (symbol is null || symbol.Length is < 16 or > 21 || !TryParseOccRightAndStrike(symbol, out var right, out var strike))
            throw Failure(0, "invalid-contract-identity");
        var root = symbol[..^15];
        if (root.Any(value => !char.IsAsciiLetterUpper(value) && !char.IsAsciiDigit(value))
            || !DateOnly.TryParseExact("20" + symbol.Substring(symbol.Length - 15, 6), "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry))
            throw Failure(0, "invalid-contract-identity");
        return new(root, expiry, right, strike);
    }

    private sealed record AlpacaNativeIdentity(string Root, DateOnly Expiry, OptionRight Right, decimal Strike);
}
