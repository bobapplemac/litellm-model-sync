using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace LiteLlmModelSync;

internal sealed class ConfigurationError(string message) : Exception(message);

internal static partial class Variables
{
    [GeneratedRegex(@"(\$)?\$\{([A-Za-z_][A-Za-z0-9_]*)(?::-([^}]*))?\}")]
    private static partial Regex Tokens();

    public static string Expand(string value, Func<string, string?> environment) => Tokens().Replace(value, match =>
    {
        if (match.Groups[1].Success)
            return match.Value[1..];
        string name = match.Groups[2].Value;
        string? found = environment(name);
        if (match.Groups[3].Success && string.IsNullOrEmpty(found))
            return match.Groups[3].Value;
        return !string.IsNullOrEmpty(found) ? found : throw new ConfigurationError($"Environment variable {name} is required.");
    });

    public static JsonNode? ExpandJson(JsonElement value, Func<string, string?> environment) => value.ValueKind switch
    {
        JsonValueKind.Object => new JsonObject(value.EnumerateObject().Select(p =>
            KeyValuePair.Create(p.Name, ExpandJson(p.Value, environment)))),
        JsonValueKind.Array => new JsonArray(value.EnumerateArray().Select(v => ExpandJson(v, environment)).ToArray()),
        JsonValueKind.String => JsonValue.Create(Expand(value.GetString()!, environment)),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => JsonNode.Parse(value.GetRawText())
    };

    public static void CheckPublic(string template)
    {
        foreach (Match match in Tokens().Matches(template))
            if (!match.Groups[1].Success && !match.Groups[2].Value.StartsWith("PUBLIC_", StringComparison.Ordinal))
                throw new ConfigurationError("Request header and body variables must use the PUBLIC_ prefix.");
    }

    public static void CheckPublicJson(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                    CheckPublicJson(property.Value);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    CheckPublicJson(item);
                break;
            case JsonValueKind.String:
                CheckPublic(value.GetString()!);
                break;
        }
    }

    public static bool IsSecretReference(string? value)
    {
        if (value is null)
            return false;
        Match match = Tokens().Match(value);
        return match.Success && match.Length == value.Length && !match.Groups[1].Success && !match.Groups[3].Success;
    }
}

internal sealed record Setting(string Key, object? Default, string Description, int Min = 0, int Max = 0,
    string[]? Choices = null, bool IsPath = false, bool IsSecret = false, bool IsUrl = false, string? EnvironmentVariable = null)
{
    public string Section => Key.Split('.')[0];
    public string Name => Key.Split('.')[1];
    public object? DefaultInput => Default is int number
        ? EnvironmentVariable is null ? (long)number : FormattableString.Invariant($"${{{EnvironmentVariable}:-{number}}}")
        : Default;

    public object? Read(object? value, Func<string, string?> environment, string directory)
    {
        if (IsSecret)
        {
            if (value is not string reference || !Variables.IsSecretReference(reference))
                throw new ConfigurationError($"{Key} must be a single environment reference.");
            return reference;
        }

        if (value is string text)
            value = Variables.Expand(text, environment);

        if (Default is int)
        {
            if (value is string number && int.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                value = (long)parsed;
            if (value is not long integer || integer < Min || integer > Max)
                throw new ConfigurationError($"{Key} must be an integer from {Min} to {Max}.");
            return (int)integer;
        }
        if (Default is bool)
        {
            if (value is string boolean && bool.TryParse(boolean, out bool parsed))
                value = parsed;
            return value is bool flag ? flag : throw new ConfigurationError($"{Key} must be a boolean.");
        }
        if (Default is null && value is null)
            return null;
        if (value is not string result || string.IsNullOrWhiteSpace(result))
            throw new ConfigurationError($"{Key} must be a nonempty string.");
        if (Choices is not null && !Choices.Contains(result, StringComparer.OrdinalIgnoreCase))
            throw new ConfigurationError($"{Key} must be one of {string.Join(", ", Choices)}.");
        if (IsUrl && !ProviderManifest.IsHttpUrl(result))
            throw new ConfigurationError($"{Key} must be an absolute HTTP or HTTPS URL without credentials, query or fragment.");
        if (IsPath)
        {
            try { return Path.GetFullPath(result, directory); }
            catch (ArgumentException) { throw new ConfigurationError($"{Key} must be a valid path."); }
        }
        return result;
    }

    public string ExampleLine()
    {
        if (Default is null)
            return $"# {Name} = \"./nlog.config\"";
        string value = DefaultInput switch
        {
            string text => JsonSerializer.Serialize(text),
            bool flag => flag ? "true" : "false",
            _ => Convert.ToString(DefaultInput, CultureInfo.InvariantCulture)!
        };
        return $"{Name} = {value}";
    }
}

internal sealed class Settings
{
    private static readonly Setting[] Definitions =
    [
        new("litellm.base_url", "${LITELLM_BASE_URL:-http://localhost:4000}", "LiteLLM management origin.", IsUrl: true),
        new("litellm.management_key", "${LITELLM_MANAGEMENT_KEY}", "Dedicated bearer key environment reference. Resolved only for operational use.", IsSecret: true),
        new("sync.model_check_interval_seconds", 60, "Deployment poll interval in seconds.", 1, 86400, EnvironmentVariable: "MODEL_CHECK_INTERVAL_SECONDS"),
        new("sync.catalog_refresh_interval_seconds", 86400, "Default catalog refresh interval in seconds.", 1, 31_536_000, EnvironmentVariable: "CATALOG_REFRESH_INTERVAL_SECONDS"),
        new("sync.missing_model_policy", "warn", "Action for confirmed missing models.", Choices: ["ignore", "warn", "disable"]),
        new("sync.missing_model_confirmations", 2, "Required distinct complete catalog refreshes. Disable requires at least two.", 1, 100),
        new("sync.auto_reenable_missing_models", false, "Re-enable an app-blocked deployment only when the catalog confirms its return and LiteLLM still exposes its original block audit."),
        new("sync.http_timeout_seconds", 30, "HTTP request timeout in seconds.", 1, 300),
        new("sync.http_retries", 2, "Maximum retries for eligible requests.", 0, 10),
        new("sync.lock_timeout_seconds", 10, "Maximum time a manual mutation waits for the local lock, in seconds.", 0, 300),
        new("storage.providers_path", "${PROVIDERS_PATH:-./providers}", "Directory for external provider definitions.", IsPath: true),
        new("storage.data_path", "${DATA_PATH:-./data}", "Directory for local state.", IsPath: true),
        new("logging.level", "${LOG_LEVEL:-Info}", "Minimum log level.", Choices: ["Trace", "Debug", "Info", "Warn", "Error", "Fatal", "Off"]),
        new("logging.console", true, "Log to standard error."),
        new("logging.file_enabled", false, "Enable file logging."),
        new("logging.file_path", "./logs/litellm-model-sync.log", "Log file path.", IsPath: true),
        new("logging.file_max_size_mb", 20, "Log rotation threshold in megabytes.", 1, 4096),
        new("logging.file_max_archives", 5, "Number of rotated log files to keep.", 0, 100),
        new("logging.nlog_config", null, "Optional NLog XML path. Replaces TOML logging settings.", IsPath: true)
    ];

    private readonly Dictionary<string, object?> values;
    private readonly Func<string, string?> environment;

    private Settings(Dictionary<string, object?> values, Func<string, string?> environment)
    {
        this.values = values;
        this.environment = environment;
    }

    public T Get<T>(string key) => (T)values[key]!;
    public string ManagementKey()
    {
        string key = Variables.Expand(Get<string>("litellm.management_key"), environment);
        return !string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl)
            ? key : throw new ConfigurationError("The management key environment value is invalid.");
    }

    public static Settings Load(string? config, string cwd, Func<string, string?> environment)
    {
        string file;
        try { file = Path.GetFullPath(config ?? "settings.toml", cwd); }
        catch (ArgumentException) { throw new ConfigurationError("Invalid settings file path."); }

        var input = Definitions.ToDictionary(d => d.Key, d => d.DefaultInput);
        TomlTable? table = null;
        try
        {
            var parsed = Toml.Parse(File.ReadAllText(file));
            if (parsed.HasErrors)
                throw new ConfigurationError("Invalid TOML in settings file.");
            table = parsed.ToModel();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (config is not null)
                throw new ConfigurationError("The explicit settings file does not exist.");
        }

        if (table is not null)
        {
            foreach (var (section, content) in table)
            {
                if (content is not TomlTable entries || !Definitions.Any(d => d.Section == section))
                    throw new ConfigurationError("Unknown or invalid settings section.");
                foreach (var (name, value) in entries)
                {
                    string key = $"{section}.{name}";
                    if (!input.ContainsKey(key))
                        throw new ConfigurationError($"Unknown setting in [{section}].");
                    input[key] = value;
                }
            }
        }

        string directory = table is null ? cwd : Path.GetDirectoryName(file)!;
        var values = Definitions.ToDictionary(d => d.Key, d => d.Read(input[d.Key], environment, directory));
        if (string.Equals((string?)values["sync.missing_model_policy"], "disable", StringComparison.OrdinalIgnoreCase)
            && (int)values["sync.missing_model_confirmations"]! < 2)
            throw new ConfigurationError("sync.missing_model_confirmations must be at least two when disabling missing models.");
        return new Settings(values, environment);
    }

    public static string Example()
    {
        var output = new StringBuilder("# Generated by litellm-model-sync.\n# Relative paths use the settings file directory, or the working directory without a file.\n");
        foreach (var group in Definitions.GroupBy(d => d.Section))
        {
            output.Append($"\n[{group.Key}]\n");
            foreach (var setting in group)
            {
                output.Append($"# {setting.Description}\n");
                if (setting.Choices is not null)
                    output.Append($"# Accepted values: {string.Join(", ", setting.Choices)}.\n");
                if (setting.Max > 0)
                    output.Append($"# Range: {setting.Min} to {setting.Max}.\n");
                output.Append(setting.ExampleLine()).Append('\n');
            }
        }
        return output.ToString();
    }
}
