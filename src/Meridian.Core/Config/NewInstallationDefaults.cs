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
    /// True when nothing suggests that <paramref name="path"/> replaces an earlier configuration: no
    /// file there, no copy or save record of one beside it, no configuration file in its folder or a
    /// parent folder where Meridian would have looked, and no other settings file that states whether
    /// paper orders are accepted.
    /// </summary>
    public static bool IsNewInstallation(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        return !File.Exists(path) && !HasEarlierCopy(path) && !HasConfigurationInAnotherFolder(path)
            && !OtherSettingsFiles(path).Any(MayStatePaperOrders);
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

    private static bool HasEarlierCopy(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!Directory.Exists(directory))
            return false;
        var name = Path.GetFileName(path);
        string[] copies = [name + ".last-known-good", name + ".invalid-", name + ".backup"];
        return Directory.EnumerateFiles(directory, name + ".*").Select(Path.GetFileName)
                .Any(file => copies.Any(copy => file!.StartsWith(copy, StringComparison.OrdinalIgnoreCase)))
            || HasCompletedSave(path + ".runtime-revision.json");
    }

    // The host prepares this record before its first save, so only a committed one shows an earlier file.
    private static bool HasCompletedSave(string record)
    {
        if (!File.Exists(record))
            return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(record), ReadOptions);
            return document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.EnumerateObject().Any(property =>
                    property.Name.Equals("committedAtUtc", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind != JsonValueKind.Null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // DefaultConfigPathResolver searches these places, so a file in one of them is the configuration
    // this installation has been using.
    private static bool HasConfigurationInAnotherFolder(string path)
    {
        for (var folder = Path.GetDirectoryName(path); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (File.Exists(Path.Combine(folder, DefaultConfigPathResolver.DefaultConfigFileName))
                || File.Exists(Path.Combine(folder, "config", DefaultConfigPathResolver.DefaultConfigFileName)))
                return true;
        }

        return false;
    }

    private static IEnumerable<string> OtherSettingsFiles(string path)
    {
        // The host also reads settings files from its working directory, below this one.
        var working = Directory.GetCurrentDirectory();
        string?[] environments =
        [
            Environment.GetEnvironmentVariable("MDC_ENVIRONMENT"),
            Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"),
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            "Production"
        ];
        var names = environments.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var beside = names.Select(name => Path.ChangeExtension(path, null) + "." + name + Path.GetExtension(path));
        return beside
            .Concat(names.Select(name => Path.Combine(working, $"appsettings.{name}.json")))
            .Append(Path.Combine(working, "appsettings.json"))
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
