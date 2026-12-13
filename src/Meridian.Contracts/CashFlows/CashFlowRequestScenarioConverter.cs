using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows;

/// <summary>Enforces single-scenario input while preserving the configured wire format of retained requests.</summary>
public sealed class CashFlowRequestScenarioConverter : JsonConverter<StructuredCashFlowScenario>
{
    public override StructuredCashFlowScenario Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String
            && StructuredCashFlowScenarios.TryParse(reader.GetString(), out var named))
            return named;
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number)
            && Enum.IsDefined((StructuredCashFlowScenario)number))
            return (StructuredCashFlowScenario)number;
        throw new JsonException("Expected a single supported cash-flow rate scenario.");
    }

    public override void Write(Utf8JsonWriter writer, StructuredCashFlowScenario value, JsonSerializerOptions options)
    {
        // This converter is attached to the request property; the enum's normal writer owns its encoding.
        var converter = (JsonConverter<StructuredCashFlowScenario>)options.GetConverter(typeof(StructuredCashFlowScenario));
        converter.Write(writer, value, options);
    }
}
