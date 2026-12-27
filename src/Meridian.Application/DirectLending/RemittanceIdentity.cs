using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Canonical remittance evidence. One stable provider event can change facility, reported facts or
/// command parameters without creating another payment. Never use these latter hashes as event IDs.
/// </summary>
public static class RemittanceIdentity
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string EventKey(string tenant, string entity, string binding, string account, string eventId)
        => Hash("meridian.servicer.event/v2", tenant, entity, binding, account, eventId, null);

    public static string AttributionHash(string tenant, string entity, Guid loanId, string? fundAccountId, string? cashAccountId)
        => Hash("meridian.servicer.attribution/v2", tenant, entity, loanId.ToString("D"), fundAccountId, cashAccountId);

    public static string ReportedHash(ServicerStatementRowDto row)
        => Hash("meridian.servicer.reported/v2", row.Kind.ToString(), row.Currency?.ToString(),
            Date(row.EffectiveDate), Date(row.SettlementDate), Money(row.GrossAmount), Money(row.PrincipalAmount),
            Money(row.InterestAmount), Money(row.FeeAmount), Money(row.PenaltyAmount));

    public static string IntentHash(Guid owner, long revision, string attributionHash, string reportedHash,
        ServicerStatementApplyMode mode, CurrencyCode currency, DateOnly effectiveDate, ServicerStatementRowDto row,
        decimal? penaltyBasis, long aggregateVersion, int termsVersion, string termsHash, long mappingGeneration, Guid? securityId)
    {
        var mixed = mode == ServicerStatementApplyMode.ApplyMixedPayment;
        var penalty = mode == ServicerStatementApplyMode.ChargePenalty;
        decimal? amount = mode switch
        {
            ServicerStatementApplyMode.ApplyMixedPayment => row.GrossAmount,
            ServicerStatementApplyMode.ApplyPrincipalPayment => row.PrincipalAmount ?? row.GrossAmount,
            ServicerStatementApplyMode.AssessFee => row.FeeAmount ?? row.GrossAmount,
            ServicerStatementApplyMode.ChargePenalty when penaltyBasis is > 0m => null,
            _ => throw new ArgumentException("Unsupported remittance operation or missing penalty basis.", nameof(mode))
        };

        return Hash("meridian.servicer.apply-intent/v2", owner.ToString("D"), Number(revision),
            attributionHash, reportedHash, mode.ToString(), currency.ToString(), Date(effectiveDate), Money(amount),
            mixed ? Money(row.InterestAmount ?? 0m) : null, mixed ? "0" : null, mixed ? Money(row.FeeAmount ?? 0m) : null,
            mixed ? Money(row.PenaltyAmount ?? 0m) : null, mixed ? Money(row.PrincipalAmount ?? 0m) : null,
            row.ExternalRef, mode == ServicerStatementApplyMode.AssessFee ? "Servicer fee" : null,
            penalty ? Money(penaltyBasis) : null, Number(aggregateVersion), Number(termsVersion), termsHash,
            Number(mappingGeneration), securityId?.ToString("D"));
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string? Money(decimal? value)
        => value == 0m ? "0" : value?.ToString("0.############################", CultureInfo.InvariantCulture);

    // Byte lengths keep embedded separators unambiguous. Ordinal provider identifiers remain opaque.
    // Delivery fields and the typed fields used to reconstruct these preimages are retained separately.
    private static string Hash(params string?[] fields)
    {
        var encoded = new StringBuilder();
        foreach (var value in fields)
        {
            if (value is null)
            {
                encoded.Append("N;");
                continue;
            }

            encoded.Append('S').Append(Number(StrictUtf8.GetByteCount(value))).Append(':').Append(value).Append(';');
        }

        return Sha256Digest.ComputeUtf8(encoded.ToString());
    }

    public static IEnumerable<ServicerStatementValidationIssueDto> ValidateAmounts(ServicerStatementRowDto row, CurrencyCode currency)
    {
        foreach (var (field, amount) in new (string Field, decimal? Value)[]
        {
            ("grossAmount", row.GrossAmount), ("principalAmount", row.PrincipalAmount),
            ("interestAmount", row.InterestAmount), ("feeAmount", row.FeeAmount), ("penaltyAmount", row.PenaltyAmount)
        })
        {
            if (amount is not decimal value)
            {
                continue;
            }

            var error = value < 0m || value >= 10_000_000_000_000_000_000_000m
                ? $"{field} must be non-negative and fit numeric(24,2)."
                : DirectLendingAmountPrecision.Validate(value, currency, field);
            if (error is not null)
            {
                yield return new("servicer-statement.amount-invalid", "Error", error, row.RowId, field);
            }
        }
    }

    // Validate the lexical value *before* decimal.TryParse or JsonSerializer can round a very long
    // significand. Every supported money column holds at most cents. Reject scientific notation.
    internal static bool TryReadAmount(string? value, out decimal result)
    {
        result = default;
        if (string.IsNullOrEmpty(value) || value.Contains('\0'))
        {
            return false;
        }

        var dot = value.IndexOf('.');
        if (dot >= 0 && value.Length > dot + 3 && value.AsSpan(dot + 3).ContainsAnyExcept('0'))
        {
            return false;
        }

        return decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out result);
    }

    internal static bool IsOpaqueId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim() != value || value.Any(char.IsControl))
        {
            return false;
        }

        try
        {
            _ = StrictUtf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Inspect bare requests and command envelopes before DTO binding loses duplicate properties.</summary>
    public static bool TryValidateJson(JsonElement body, out string? error)
    {
        try
        {
            return ValidateJsonElement(body, out error);
        }
        catch (InvalidOperationException)
        {
            error = "Invalid Unicode escape sequence in the statement.";
            return false;
        }
    }

    internal static bool ValidateJsonElement(JsonElement body, out string? error, bool row = false)
    {
        error = null;
        if (body.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in body.EnumerateArray())
            {
                if (!ValidateJsonElement(item, out error, row))
                {
                    return false;
                }
            }
        }

        if (body.ValueKind != JsonValueKind.Object)
        {
            if (body.ValueKind == JsonValueKind.String)
                _ = body.GetString(); // Decode now so invalid escaped surrogate pairs fail before binding.
            return true;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in body.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                error = $"The statement repeats {property.Name}. Supply one value per property.";
                return false;
            }

            if (property.Value.ValueKind != JsonValueKind.Null && AmountFields.Contains(property.Name))
            {
                var raw = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.GetRawText();
                if (!TryReadAmount(raw, out _))
                {
                    error = $"Invalid amount in {property.Name}. Supply an exact fixed-point value.";
                    return false;
                }
            }

            if (property.Name.Equals("sourceAllocationId", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind != JsonValueKind.Null)
            {
                error = "Split remittances require a supported allocation identity.";
                return false;
            }

            if (row && (property.Name.Equals("sourceBindingId", StringComparison.OrdinalIgnoreCase)
                || property.Name.Equals("sourceAccountId", StringComparison.OrdinalIgnoreCase)))
            {
                error = "Source selectors belong to the statement, not an individual row.";
                return false;
            }

            if (!ValidateJsonElement(property.Value, out error, property.Name.Equals("rows", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (names.Overlaps(CsvOnlyAliases))
        {
            error = "Use canonical statement properties in JSON. CSV-only aliases cannot be bound safely.";
            return false;
        }

        if (names.Contains("command") && names.Any(name => !name.Equals("command", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("metadata", StringComparison.OrdinalIgnoreCase)))
        {
            error = "A command envelope cannot also contain direct request fields.";
            return false;
        }

        return true;
    }

    private static readonly HashSet<string> AmountFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "grossAmount", "principalAmount", "interestAmount", "feeAmount", "penaltyAmount",
        "principalOutstanding", "interestAccruedUnpaid", "feesAccruedUnpaid", "penaltyAccruedUnpaid", "commitmentAvailable"
    };

    private static readonly HashSet<string> CsvOnlyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "amount", "paymentRef", "applyMode", "symbol", "borrower"
    };

    internal static JsonElement Property(JsonElement obj, string name)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in obj.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value;
                }
            }
        }

        return default;
    }

    // Position is enum zero. Only an omitted kind may inherit a remittance batch's kind.
    public static ServicerStatementImportRequestDto BindRowKinds(JsonElement body, ServicerStatementImportRequestDto request)
    {
        var command = Property(body, "command");
        var items = Property(command.ValueKind == JsonValueKind.Object ? command : body, "rows");
        if (request.Rows is not { Count: > 0 } rows || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != rows.Count)
        {
            return request;
        }

        return request with
        {
            Rows = rows.Select((row, i) => row is not null && Property(items[i], "kind").ValueKind == JsonValueKind.Undefined
                ? row with { Kind = request.Kind } : row!).ToArray()
        };
    }
}
