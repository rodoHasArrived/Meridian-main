using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Reporting;

/// <summary>Propose a change to one retained posting. The server resolves all lines, units and permissions.</summary>
public sealed record FinancialCorrectionRequestDto(
    string RunId, Guid JournalEntryId, string Operation,
    [property: JsonConverter(typeof(FinancialCorrectionAmountJsonConverter))] decimal? ProposedAmount,
    string Reason);

/// <summary>A new proposal has no legacy numeric format. Refuse values that could round during transport.</summary>
public sealed class FinancialCorrectionAmountJsonConverter : JsonConverter<decimal?>
{
    public override decimal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => ReportingIncomeDecimalJsonConverter.ReadValue(ref reader),
            _ => throw new JsonException("Supply a canonical decimal string for the proposed amount.")
        };

    public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
    {
        if (value is { } amount)
            writer.WriteStringValue(ReportingIncomeDecimalJsonConverter.Format(amount));
        else
            writer.WriteNullValue();
    }
}

/// <summary>Functional amounts are exact. Transaction detail is present only when retained.</summary>
public sealed record FinancialCorrectionPostingDto(
    string Role, string Account,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal Debit,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal Credit,
    string? TransactionCurrency,
    [property: JsonConverter(typeof(ReportingIncomeNullableDecimalJsonConverter))] decimal? TransactionDebit,
    [property: JsonConverter(typeof(ReportingIncomeNullableDecimalJsonConverter))] decimal? TransactionCredit,
    [property: JsonConverter(typeof(ReportingIncomeNullableDecimalJsonConverter))] decimal? FxRateToFunctional);

public sealed record FinancialCorrectionEffectDto(
    string Statement, string Label, string Method, string Confidence,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal Before,
    [property: JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))] decimal After)
{
    [JsonConverter(typeof(ReportingIncomeDecimalJsonConverter))]
    public decimal Change => After - Before;
}

public sealed record FinancialCorrectionIssueDto(string Area, string Confidence, string Detail);

/// <summary>The versioned source that was current at the time of preview. A changed stamp invalidates review.</summary>
public sealed record FinancialCorrectionAuthorityDto(string? CheckpointHash, long? PeriodVersion, string PeriodStatus);

public sealed record FinancialCorrectionProjectionDto(
    ImmutableArray<FinancialCorrectionPostingDto> Postings, ImmutableArray<FinancialCorrectionEffectDto> Effects,
    ImmutableArray<FinancialCorrectionIssueDto> Issues, ImmutableArray<string> RequiredActions);

/// <summary>A historical preview has no posting, approval, close or release authority.</summary>
public sealed record FinancialCorrectionSimulationDto(
    string SimulationId, string MethodVersion, DateTimeOffset RetainedAtUtc, string PreparedBy,
    FinancialCorrectionRequestDto Proposal, string Currency, string PeriodId, string SnapshotHash, string PopulationHash,
    FinancialCorrectionAuthorityDto Authority, string Status, FinancialCorrectionProjectionDto Result);

public sealed record RetainedFinancialCorrection(
    string Format, ReportingOutputManifest Manifest, FinancialCorrectionSimulationDto Simulation);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FinancialCorrectionRequestDto))]
[JsonSerializable(typeof(FinancialCorrectionSimulationDto))]
[JsonSerializable(typeof(FinancialCorrectionProjectionDto))]
public sealed partial class FinancialCorrectionJsonContext : JsonSerializerContext;
