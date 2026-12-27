using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

internal enum SimulationTransportFault { None, TimeoutAfterResponse }

/// <summary>A bounded HTTP exchange. Economic state belongs to the scenario's financial world.</summary>
internal sealed record SimulationStep(
    string Method, string Path, int Status, string Body,
    string? QueryName = null, string? QueryValue = null,
    string? HeaderName = null, string? HeaderValue = null,
    int DelayMilliseconds = 0, string? RetryAfter = null, string? RequestJsonSubset = null,
    IReadOnlyDictionary<string, string>? Query = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string ContentType = "application/json",
    IReadOnlyDictionary<string, string>? ResponseHeaders = null,
    SimulationTransportFault Fault = SimulationTransportFault.None,
    long AdvanceClockTicks = 0);

internal sealed record ProviderScenario(
    string Id, int Version, string Host, IReadOnlyList<SimulationStep> Steps,
    ulong Seed = 0, DateTimeOffset? ClockUtc = null, string EvidenceCategory = "synthetic")
{
    public const int MaximumJsonBytes = 4_000_000;
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 24,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    [JsonIgnore]
    public DateTimeOffset EffectiveClock => ClockUtc ?? new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero);
    [JsonIgnore]
    public string Digest => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize())));

    public string Serialize()
    {
        var json = JsonSerializer.Serialize(Snapshot(), Options);
        if (Encoding.UTF8.GetByteCount(json) > MaximumJsonBytes)
            throw new InvalidDataException("Serialized scenario exceeds the size limit.");
        return json;
    }

    public static ProviderScenario Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaximumJsonBytes)
            throw new InvalidDataException("Scenario JSON is empty or exceeds the size limit.");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
        RejectDuplicateProperties(document.RootElement);
        var scenario = JsonSerializer.Deserialize<ProviderScenario>(json, Options)
            ?? throw new InvalidDataException("Scenario JSON is empty.");
        return scenario.Snapshot();
    }

    public ProviderScenario Snapshot()
    {
        Validate();
        return this with
        {
            Host = Host.ToLowerInvariant(),
            ClockUtc = EffectiveClock,
            Steps = Array.AsReadOnly(Steps.Select(step => step with
            {
                Query = Freeze(step.Query),
                Headers = Freeze(step.Headers),
                ResponseHeaders = Freeze(step.ResponseHeaders)
            }).ToArray())
        };
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 120
            || Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            || Version < 1 || string.IsNullOrWhiteSpace(Host) || Host.Length > 253
            || Uri.CheckHostName(Host) != UriHostNameType.Dns || Steps is null || Steps.Count is < 1 or > 64
            || EffectiveClock.Offset != TimeSpan.Zero || EvidenceCategory != "synthetic")
            throw new ArgumentException("Invalid simulation identity, clock, category or size.");
        long total = 0;
        long elapsedTicks = 0;
        foreach (var step in Steps)
        {
            if (step is null || step.Method is not ("GET" or "POST" or "DELETE" or "PATCH" or "PUT")
                || string.IsNullOrEmpty(step.Path) || step.Path.Length > 1024 || !step.Path.StartsWith('/')
                || step.Path.StartsWith("//", StringComparison.Ordinal)
                || step.Path.IndexOfAny(['*', '?', '\\', '#']) >= 0 || step.Path.Any(char.IsControl)
                || Uri.UnescapeDataString(step.Path).StartsWith("/__admin", StringComparison.OrdinalIgnoreCase)
                || step.Status is < 200 or > 599 || step.DelayMilliseconds is < 0 or > 1000
                || step.Body is null || Encoding.UTF8.GetByteCount(step.Body) > 1_000_000
                || step.RequestJsonSubset is { Length: > 16_384 }
                || (step.QueryName is null) != (step.QueryValue is null)
                || (step.HeaderName is null) != (step.HeaderValue is null)
                || !Enum.IsDefined(step.Fault) || step.AdvanceClockTicks < 0
                || step.AdvanceClockTicks > TimeSpan.FromDays(365).Ticks
                || string.IsNullOrWhiteSpace(step.ContentType) || step.ContentType.Length > 128
                || step.ContentType.Any(char.IsControl)
                || step.RetryAfter is { } retry && (retry.Length > 128 || retry.Any(char.IsControl)))
                throw new ArgumentException("Invalid bounded simulation exchange.");
            ValidateFields(step.Query);
            ValidateFields(step.Headers);
            ValidateFields(step.ResponseHeaders);
            if (HasRepeatedHeader(step.Headers) || HasRepeatedHeader(step.ResponseHeaders))
                throw new ArgumentException("Simulation header names must be unique ignoring case.");
            if (step.QueryName is not null)
                ValidateFields(new Dictionary<string, string> { [step.QueryName] = step.QueryValue! });
            if (step.HeaderName is not null)
                ValidateFields(new Dictionary<string, string> { [step.HeaderName] = step.HeaderValue! });
            if (step.ResponseHeaders?.Keys.Any(k => k.Equals("X-Meridian-Simulation-Step", StringComparison.OrdinalIgnoreCase)) == true
                || (step.QueryName is not null && step.Query?.ContainsKey(step.QueryName) == true)
                || (step.HeaderName is not null && step.Headers?.Keys.Any(k => k.Equals(step.HeaderName, StringComparison.OrdinalIgnoreCase)) == true))
                throw new ArgumentException("Conflicting simulation expectation or reserved response header.");
            if (step.RequestJsonSubset is not null)
            {
                using var subset = JsonDocument.Parse(step.RequestJsonSubset);
                RejectDuplicateProperties(subset.RootElement);
            }
            total += Encoding.UTF8.GetByteCount(step.Body);
            elapsedTicks += step.AdvanceClockTicks;
        }
        if (total > 3_000_000)
            throw new ArgumentException("Scenario bodies exceed the aggregate limit.");
        if (elapsedTicks > DateTimeOffset.MaxValue.UtcTicks - EffectiveClock.UtcTicks)
            throw new ArgumentException("Scenario timeline exceeds the supported clock range.");
    }

    private static IReadOnlyDictionary<string, string>? Freeze(IReadOnlyDictionary<string, string>? values) =>
        values is null ? null : new ReadOnlyDictionary<string, string>(values.OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal));

    private static void ValidateFields(IReadOnlyDictionary<string, string>? fields)
    {
        if (fields is null)
            return;
        if (fields.Count > 32 || fields.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Key.Length > 128
            || p.Key.Any(char.IsControl) || p.Value is null || p.Value.Length > 2048 || p.Value.Any(char.IsControl)))
            throw new ArgumentException("Invalid simulation field expectations.");
    }

    private static bool HasRepeatedHeader(IReadOnlyDictionary<string, string>? fields) =>
        fields is not null && fields.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count;

    private static void RejectDuplicateProperties(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    throw new InvalidDataException("Duplicate scenario JSON property.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray())
                RejectDuplicateProperties(item);
    }
}
