using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Serilog.Events;

namespace Meridian.Core.Logging;

/// <summary>
/// The parts of the <c>Serilog</c> configuration section that <see cref="LoggingSetup"/> applies.
/// </summary>
/// <remarks>
/// <para>
/// Sinks are owned by code: the console sink, the bounded rolling text file, the optional JSON
/// file and the in-process error tap. The section's <c>WriteTo</c> is therefore not applied.
/// Applying it on top of the code sinks would duplicate console output and put a second writer on
/// the same log file, and a configured <c>MinimumLevel</c> would replace the level switch that the
/// runtime log-level toggle drives. Only levels and the JSON switch are read.
/// </para>
/// <para>
/// Recognised keys: <c>Serilog:MinimumLevel</c> (a level name) or <c>Serilog:MinimumLevel:Default</c>,
/// <c>Serilog:MinimumLevel:Override:&lt;SourceContext prefix&gt;</c>, and <c>Serilog:JsonFile</c>
/// (bool). <c>MDC_DEBUG</c> and <c>MDC_LOG_LEVEL</c> still take precedence over the default level.
/// </para>
/// </remarks>
public sealed record LoggingOptions
{
    /// <summary>An empty set of options: code defaults apply.</summary>
    public static LoggingOptions Empty { get; } = new();

    /// <summary>Default minimum level, when configured.</summary>
    public LogEventLevel? DefaultLevel { get; init; }

    /// <summary>Per-source minimum level overrides, merged over the Microsoft/System defaults.</summary>
    public IReadOnlyDictionary<string, LogEventLevel> Overrides { get; init; } =
        new Dictionary<string, LogEventLevel>(StringComparer.Ordinal);

    /// <summary>Whether to also write newline-delimited JSON log events to <c>_logs/meridian-.json</c>.</summary>
    public bool JsonFile { get; init; }

    /// <summary>Configuration problems to report once the logger exists.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Reads the options from an <see cref="IConfiguration"/>; null yields <see cref="Empty"/>.</summary>
    public static LoggingOptions FromConfiguration(IConfiguration? configuration)
    {
        if (configuration is null)
            return Empty;

        var section = configuration.GetSection("Serilog");
        if (!section.Exists())
            return Empty;

        var warnings = new List<string>();
        var minimumLevel = section.GetSection("MinimumLevel");
        var defaultText = minimumLevel.Value ?? minimumLevel["Default"];
        var overrides = new Dictionary<string, LogEventLevel>(StringComparer.Ordinal);
        foreach (var child in minimumLevel.GetSection("Override").GetChildren())
        {
            if (TryParseLevel(child.Value, $"Serilog:MinimumLevel:Override:{child.Key}", warnings) is { } level)
                overrides[child.Key] = level;
        }

        var jsonText = section["JsonFile"];
        if (section.GetSection("WriteTo").Exists())
            warnings.Add(WriteToIgnored);

        return new LoggingOptions
        {
            DefaultLevel = TryParseLevel(defaultText, "Serilog:MinimumLevel:Default", warnings),
            Overrides = overrides,
            JsonFile = ParseBool(jsonText, "Serilog:JsonFile", warnings),
            Warnings = warnings
        };
    }

    /// <summary>
    /// Reads the options from a JSON configuration file such as <c>config/appsettings.json</c>.
    /// Comments and trailing commas are allowed. A missing file yields <see cref="Empty"/>; an
    /// unreadable one yields <see cref="Empty"/> with a warning, so logging always starts.
    /// </summary>
    public static LoggingOptions FromJsonFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Empty;

        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || TryGetProperty(document.RootElement, "Serilog") is not { ValueKind: JsonValueKind.Object } serilog)
            {
                return Empty;
            }

            var warnings = new List<string>();
            LogEventLevel? defaultLevel = null;
            var overrides = new Dictionary<string, LogEventLevel>(StringComparer.Ordinal);

            switch (TryGetProperty(serilog, "MinimumLevel"))
            {
                case { ValueKind: JsonValueKind.String } text:
                    defaultLevel = TryParseLevel(text.GetString(), "Serilog:MinimumLevel", warnings);
                    break;
                case { ValueKind: JsonValueKind.Object } minimumLevel:
                    if (TryGetProperty(minimumLevel, "Default") is { ValueKind: JsonValueKind.String } def)
                        defaultLevel = TryParseLevel(def.GetString(), "Serilog:MinimumLevel:Default", warnings);
                    if (TryGetProperty(minimumLevel, "Override") is { ValueKind: JsonValueKind.Object } overrideObject)
                    {
                        foreach (var property in overrideObject.EnumerateObject())
                        {
                            var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                            if (TryParseLevel(value, $"Serilog:MinimumLevel:Override:{property.Name}", warnings) is { } level)
                                overrides[property.Name] = level;
                        }
                    }
                    break;
            }

            var jsonFile = TryGetProperty(serilog, "JsonFile") switch
            {
                { ValueKind: JsonValueKind.True } => true,
                { ValueKind: JsonValueKind.False } or null => false,
                { } other => ParseBool(other.ToString(), "Serilog:JsonFile", warnings)
            };

            if (TryGetProperty(serilog, "WriteTo") is not null)
                warnings.Add(WriteToIgnored);

            return new LoggingOptions
            {
                DefaultLevel = defaultLevel,
                Overrides = overrides,
                JsonFile = jsonFile,
                Warnings = warnings
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Empty with
            {
                Warnings = [$"Could not read the Serilog section from '{path}': {ex.Message}. Using default logging settings."]
            };
        }
    }

    private const string WriteToIgnored =
        "Serilog:WriteTo is not applied: Meridian configures its console, text file and JSON file sinks in code. " +
        "Use Serilog:MinimumLevel and Serilog:JsonFile instead.";

    private static JsonElement? TryGetProperty(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }

    private static LogEventLevel? TryParseLevel(string? text, string key, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        if (Enum.TryParse<LogEventLevel>(text, ignoreCase: true, out var level) && Enum.IsDefined(level))
            return level;

        warnings.Add($"{key} has unknown level '{text}'; it was ignored.");
        return null;
    }

    private static bool ParseBool(string? text, string key, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (bool.TryParse(text, out var value))
            return value;

        warnings.Add($"{key} must be true or false, not '{text}'; JSON file logging stays off.");
        return false;
    }
}
