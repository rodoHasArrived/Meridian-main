using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.FileExchange;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>Validation, identity and the built-in canonical profile for account-activity mapping profiles.</summary>
public static class AccountActivityProfiles
{
    /// <summary>Identity mapping for files written by the canonical v1 export (inflow-positive net cash).</summary>
    public static readonly AccountActivityProfile Canonical = new(
        AccountActivitySchema.CanonicalProfileId,
        "meridian",
        AccountActivitySchema.CanonicalColumns.ToDictionary(column => column, column => column, StringComparer.Ordinal),
        ActivityCashSignConvention.InflowPositive);

    public static AccountActivityProfileRecord CanonicalRecord { get; } =
        new(Canonical, 1, Hash(Canonical), "system", DateTimeOffset.UnixEpoch);

    /// <summary>
    /// OFX/QFX statements. Only codes with one meaning are mapped: short sales, capital-gain
    /// distributions and untyped bank credits or debits reject their rows until a saved profile maps them.
    /// </summary>
    public static readonly AccountActivityProfile Ofx = new(
        AccountActivitySchema.OfxProfileId,
        "ofx",
        OfxActivityReader.Columns.ToDictionary(column => column, column => column, StringComparer.Ordinal),
        ActivityCashSignConvention.InflowPositive,
        ActivityTypeValues: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BUY"] = "buy",
            ["BUY.BUYTOOPEN"] = "buy",
            ["SELL"] = "sell",
            ["SELL.SELLTOCLOSE"] = "sell",
            ["INCOME.DIV"] = "dividend",
            ["INCOME.INTEREST"] = "interest",
            ["INVEXPENSE"] = "fee",
            ["MARGININTEREST"] = "fee",
            ["RETOFCAP"] = "corporate_action",
            ["SPLIT"] = "corporate_action",
            ["SPLIT.FRACCASH"] = "corporate_action",
            ["TRANSFER.IN"] = "transfer_in",
            ["TRANSFER.OUT"] = "transfer_out",
            ["BANK.INT.IN"] = "interest",
            ["BANK.FEE.OUT"] = "fee",
            ["BANK.SRVCHG.OUT"] = "fee",
            ["BANK.DEP.IN"] = "deposit",
            ["BANK.DIRECTDEP.IN"] = "deposit",
            ["BANK.XFER.IN"] = "deposit",
            ["BANK.XFER.OUT"] = "withdrawal",
            ["BANK.ATM.OUT"] = "withdrawal",
            ["BANK.CASH.OUT"] = "withdrawal",
            ["BANK.CHECK.OUT"] = "withdrawal",
            ["BANK.DIRECTDEBIT.OUT"] = "withdrawal",
            ["BANK.PAYMENT.OUT"] = "withdrawal",
            ["BANK.POS.OUT"] = "withdrawal",
            ["BANK.REPEATPMT.OUT"] = "withdrawal"
        });

    public static AccountActivityProfileRecord OfxRecord { get; } =
        new(Ofx, 1, Hash(Ofx), "system", DateTimeOffset.UnixEpoch);

    /// <summary>Profiles that exist in every scope and cannot be redefined.</summary>
    public static IReadOnlyList<AccountActivityProfileRecord> BuiltIn { get; } = [CanonicalRecord, OfxRecord];

    /// <summary>Returns every structural problem; an empty list means the profile may be saved.</summary>
    public static IReadOnlyList<string> Validate(AccountActivityProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var errors = new List<string>();
        if (!HoldingsMigrationProfiles.IsValidProfileId(profile.ProfileId))
            errors.Add("Profile id must be 1-64 lowercase letters, digits or hyphens.");
        if (BuiltIn.Any(record => record.Profile.ProfileId == profile.ProfileId))
            errors.Add($"Profile '{profile.ProfileId}' is built in and cannot be redefined.");
        if (string.IsNullOrWhiteSpace(profile.SourceSystem) || profile.SourceSystem.Length > 64)
            errors.Add("A source-system namespace (1-64 characters) is required.");
        if (profile.CashSign is not { } cashSign || !Enum.IsDefined(cashSign))
            errors.Add("State the net cash sign convention (InflowPositive, OutflowPositive or UnsignedByActivityType); it is never assumed.");
        if (!Enum.IsDefined(profile.DecimalConvention))
            errors.Add("State the decimal convention (Point or Comma).");
        if (profile.Delimiter is '"' or '\r' or '\n' or '\0')
            errors.Add("The delimiter cannot be a quote, line break or null character.");
        if (profile.DecimalConvention == HoldingsDecimalConvention.Comma && profile.Delimiter == ',')
            errors.Add("A comma decimal cannot be read from a comma-delimited file.");
        if (ExchangeDateFormat.Problem(profile.DateFormat) is { } dateProblem)
            errors.Add(dateProblem);

        var columns = profile.Columns ?? new Dictionary<string, string>();
        var constants = profile.Constants ?? new Dictionary<string, string>();
        foreach (var field in columns.Keys.Concat(constants.Keys))
        {
            if (!AccountActivitySchema.MappableFields.Contains(field))
                errors.Add($"'{field}' is not a {AccountActivitySchema.SchemaId} v{AccountActivitySchema.SchemaVersion} field.");
        }
        foreach (var (field, header) in columns)
        {
            if (string.IsNullOrWhiteSpace(header))
                errors.Add($"Field '{field}' is mapped to an empty column name.");
        }
        foreach (var duplicate in columns.Values.Where(v => !string.IsNullOrWhiteSpace(v))
                     .GroupBy(v => v.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Column '{duplicate.Key}' is mapped to more than one field.");
        foreach (var field in constants.Keys)
        {
            if (!AccountActivitySchema.ConstantFields.Contains(field))
                errors.Add($"'{field}' cannot be a constant; activity types, dates, quantities, amounts and identities must come from the source.");
            else if (columns.ContainsKey(field))
                errors.Add($"'{field}' is mapped to a column and also declared constant.");
        }
        foreach (var field in AccountActivitySchema.RequiredFields)
        {
            if (!columns.ContainsKey(field) && !constants.ContainsKey(field))
                errors.Add($"Required field '{field}' is neither mapped to a column nor declared constant.");
        }
        foreach (var target in (profile.ActivityTypeValues ?? new Dictionary<string, string>()).Values)
        {
            if (!AccountActivitySchema.Vocabulary.ContainsKey(target))
                errors.Add($"Activity value map target '{target}' is not one of {string.Join(", ", AccountActivitySchema.Vocabulary.Keys)}.");
        }
        foreach (var duplicate in (profile.ActivityTypeValues ?? new Dictionary<string, string>()).Keys
                     .GroupBy(k => k.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            errors.Add($"Source activity code '{duplicate.Key}' is mapped more than once (codes match case-insensitively).");
        return errors;
    }

    /// <summary>Order-independent content hash; equivalent profiles hash identically.</summary>
    public static string Hash(AccountActivityProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var builder = new StringBuilder();
        void Line(string key, string? value) => builder.Append(key).Append('=')
            .Append(JsonSerializer.Serialize(value ?? string.Empty, HoldingsMigrationJsonContext.Default.String)).Append('\n');
        void Map(string name, IReadOnlyDictionary<string, string>? map)
        {
            foreach (var (key, value) in (map ?? new Dictionary<string, string>()).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                Line($"{name}[{key}]", value);
        }
        Line("schema", $"{AccountActivitySchema.SchemaId}/{AccountActivitySchema.SchemaVersion}");
        Line("profileId", profile.ProfileId);
        Line("sourceSystem", profile.SourceSystem);
        Line("cashSign", profile.CashSign?.ToString());
        Line("dateFormat", profile.DateFormat);
        Line("decimal", profile.DecimalConvention.ToString());
        Line("delimiter", profile.Delimiter.ToString());
        Map("columns", profile.Columns);
        Map("constants", profile.Constants);
        Map("activityTypes", profile.ActivityTypeValues);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}
