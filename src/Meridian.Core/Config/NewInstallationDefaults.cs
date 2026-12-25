using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meridian.Core.Config;

/// <summary>
/// Settings a new installation starts with that differ from the built-in defaults: the host
/// accepts simulated (paper) orders. Live execution stays off.
/// </summary>
/// <remarks>
/// They are added only while the configuration file of a new installation is being created; see
/// <see cref="IsNewInstallation"/>. A host running without a file, and any existing file, keeps
/// refusing paper orders until an operator switches them on.
/// </remarks>
public static class NewInstallationDefaults
{
    /// <summary>Host configuration key that lets the order gate accept simulated orders.</summary>
    public const string PaperOrdersKey = "Execution:Brokerage:BrokerFlows:paper:PaperOrderFlowEnabled";

    private const string Section = "Execution";

    /// <summary>
    /// Where the default configuration search starts; null means the working directory. Tests set it
    /// so that a developer's own configuration file does not decide their result.
    /// </summary>
    internal static string? SearchDirectory { get; set; }

    /// <summary>
    /// True when nothing suggests that <paramref name="path"/> replaces an earlier configuration. In
    /// its own folder and in every folder Meridian searches for its configuration, there is no
    /// configuration file, no copy or save record of one, no record that a host started with one, and
    /// no environment-specific file that states whether paper orders are accepted.
    /// </summary>
    public static bool IsNewInstallation(string path) => IsNewInstallation(path, SearchDirectory ?? Environment.CurrentDirectory);

    internal static bool IsNewInstallation(string path, string searchDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(path)!;
        var searched = DefaultConfigPathResolver.EnumerateSearchedFolders(folder)
            .Concat(DefaultConfigPathResolver.EnumerateSearchedFolders(searchDirectory))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return !HasEarlierFile(folder, Path.GetFileName(path))
            && !searched.Any(candidate => HasEarlierFile(candidate, DefaultConfigPathResolver.DefaultConfigFileName) || HasStartRecord(candidate))
            && !EnvironmentSettingsFiles(path, searched).Any(MayStatePaperOrders);
    }

    /// <summary>Adds the settings unless the configuration already has an execution section.</summary>
    public static AppConfig Apply(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (HasSection(config))
            return config;
        using var section = JsonDocument.Parse(CreateSection().ToJsonString());
        return WithSection(config, Section, section.RootElement);
    }

    /// <summary>
    /// The document to write to <paramref name="path"/> for a caller that replaces the whole file.
    /// A new installation gets these settings. When a file is already there, its execution and
    /// paper-trading sections are kept, whatever they say, unless the replacement has its own.
    /// </summary>
    public static AppConfig ForWrite(AppConfig config, string path)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (IsNewInstallation(path))
            return Apply(config);
        foreach (var group in ReadRetained(path).GroupBy(entry => RootOf(entry.Key), StringComparer.OrdinalIgnoreCase))
        {
            if (config.AdditionalSections?.Keys.Any(name => IsUnder(name, group.Key)) == true)
                continue;
            foreach (var entry in group)
                config = WithSection(config, entry.Key, entry.Value);
        }

        return config;
    }

    /// <summary>
    /// Prepares a template for <paramref name="path"/>. Only a new installation receives the
    /// template's execution section; an existing file's own one replaces it.
    /// </summary>
    public static void PrepareTemplate(JsonObject template, string path)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (IsNewInstallation(path))
            return;
        foreach (var name in template.Select(property => property.Key).Where(IsSection).ToArray())
            template.Remove(name);
        foreach (var entry in ReadRetained(path))
            template[entry.Key] = JsonNode.Parse(entry.Value.GetRawText(), documentOptions: ReadOptions);
    }

    /// <summary>
    /// Keeps the execution settings of <paramref name="current"/> in a replacement that does not
    /// mention them, so a save that omits the section is not read as a request to remove it.
    /// </summary>
    public static AppConfig KeepExecution(AppConfig next, AppConfig current)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(current);
        if (HasSection(next))
            return next;
        foreach (var entry in current.AdditionalSections?.Where(entry => IsSection(entry.Key)).ToArray() ?? [])
            next = WithSection(next, entry.Key, entry.Value);
        return next;
    }

    /// <summary>Adds the settings to a new document. One with its own execution section is left as it is.</summary>
    public static void AddTo(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.Any(property => IsSection(property.Key)))
            document[Section] = CreateSection();
    }

    private static bool HasEarlierFile(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        if (File.Exists(path) || HasCompletedSave(path + ".runtime-revision.json"))
            return true;
        string[] copies = [".last-known-good", ".invalid-", ".backup", ".host-started"];
        // A parent folder may belong to someone else, so one that cannot be listed is passed over.
        return Directory.Exists(folder)
            && Directory.EnumerateFiles(folder, name + ".*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
                .Select(file => Path.GetFileName(file)[name.Length..])
                .Any(suffix => copies.Any(copy => suffix.StartsWith(copy, StringComparison.OrdinalIgnoreCase)));
    }

    // Kept in the data root when the configuration folder is read-only.
    private static bool HasStartRecord(string folder)
        => new[] { Environment.GetEnvironmentVariable("MDC_DATA_ROOT")?.Trim(), MeridianPathDefaults.DefaultDataRoot }
            .Any(dataRoot => !string.IsNullOrEmpty(dataRoot) && File.Exists(Path.Combine(folder, dataRoot, ".started-with-configuration")));

    /// <summary>
    /// True when a save record shows that a configuration file existed. The host prepares the record
    /// before each save, so one left by a first save that failed shows nothing.
    /// </summary>
    public static bool HasCompletedSave(string record)
    {
        if (!File.Exists(record))
            return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(record), ReadOptions);
            return document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.EnumerateObject().Any(property =>
                    property.Name.Equals("committedAtUtc", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind != JsonValueKind.Null
                    || property.Name.Equals("replacesEarlierFile", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.True);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static IEnumerable<string> EnvironmentSettingsFiles(string path, string[] searched)
    {
        string?[] environments =
        [
            Environment.GetEnvironmentVariable("MDC_ENVIRONMENT"),
            Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"),
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            "Production"
        ];
        return environments.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(name => searched.Select(folder => Path.Combine(folder, $"appsettings.{name}.json"))
                .Append(Path.ChangeExtension(path, null) + "." + name + Path.GetExtension(path)))
            .Where(File.Exists);
    }

    private static bool MayStatePaperOrders(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), ReadOptions);
            return States(document.RootElement, string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return true;
        }

        static bool States(JsonElement node, string key) => node.ValueKind == JsonValueKind.Object
            ? node.EnumerateObject().Any(property => States(property.Value, key.Length == 0 ? property.Name : $"{key}:{property.Name}"))
            : key.Equals(PaperOrdersKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The execution and paper-trading entries of an existing file, in nested or flat form. Read as
    /// elements so that a repeated key does not stop setup from repairing the file; the last one is kept.
    /// </summary>
    private static Dictionary<string, JsonElement> ReadRetained(string path)
    {
        var retained = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return retained;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), ReadOptions);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (IsSection(property.Name) || IsUnder(property.Name, "PaperTrading"))
                        retained[property.Name] = property.Value.Clone();
                }
            }
        }
        catch (JsonException)
        {
            // Setup may replace a damaged file. What it said about orders is unknown, so paper orders stay off.
        }

        return retained;
    }

    private static JsonDocumentOptions ReadOptions => new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static AppConfig WithSection(AppConfig config, string name, JsonElement value)
    {
        var sections = config.AdditionalSections is null
            ? new Dictionary<string, JsonElement>()
            : new Dictionary<string, JsonElement>(config.AdditionalSections);
        sections[name] = value.Clone();
        return config with { AdditionalSections = sections };
    }

    private static JsonObject CreateSection() => new()
    {
        ["Brokerage"] = new JsonObject
        {
            ["BrokerFlows"] = new JsonObject
            {
                ["paper"] = new JsonObject { ["PaperOrderFlowEnabled"] = true }
            }
        }
    };

    private static bool HasSection(AppConfig config) => config.AdditionalSections?.Keys.Any(IsSection) == true;

    private static bool IsSection(string name) => IsUnder(name, Section);

    private static bool IsUnder(string name, string root) =>
        name.Equals(root, StringComparison.OrdinalIgnoreCase) || name.StartsWith(root + ":", StringComparison.OrdinalIgnoreCase);

    private static string RootOf(string name) => name.Split(':')[0];
}
