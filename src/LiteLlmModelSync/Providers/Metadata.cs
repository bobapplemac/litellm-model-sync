using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiteLlmModelSync;

internal static partial class Metadata
{
    public const string DisplayNameField = "display_name";

    public static IReadOnlyDictionary<string, string> Fields { get; } = new Dictionary<string, string>
    {
        ["mode"] = "string",
        [DisplayNameField] = "string",
        ["max_input_tokens"] = "integer",
        ["max_output_tokens"] = "integer",
        ["max_tokens"] = "integer",
        ["supports_vision"] = "boolean",
        ["supports_function_calling"] = "boolean",
        ["supports_parallel_function_calling"] = "boolean",
        ["supports_tool_choice"] = "boolean",
        ["supports_response_schema"] = "boolean",
        ["supports_prompt_caching"] = "boolean",
        ["supports_reasoning"] = "boolean",
        ["reasoning_effort_levels"] = "string-array",
        ["default_reasoning_effort"] = "string",
        ["thinking_always_on"] = "boolean",
        ["thinking_on_by_default"] = "boolean",
        ["input_cost_per_token"] = "decimal",
        ["output_cost_per_token"] = "decimal",
        ["cache_read_input_token_cost"] = "decimal",
        ["cache_creation_input_token_cost"] = "decimal",
        ["off_peak_pricing"] = "daily-off-peak"
    };

    private static readonly HashSet<string> Efforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    public static readonly string[] Operations = ["contains", "exists", "equals"];
    public static readonly string[] ScheduleKeys = ["windowsPath", "startHourPath", "endHourPath", "rates"];
    public static readonly string[] BasePricing = [.. Fields.Where(pair => pair.Value == "decimal").Select(pair => pair.Key)];

    public static bool Present(JsonElement value) => value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    public static bool Specified(JsonElement value) => value.ValueKind != JsonValueKind.Undefined;

    public static void Validate(string field, MappingRule rule)
    {
        void Check(bool valid, string message) => ProviderManifest.Require(valid, $"Mapping {field} {message}.");
        int selectors = (rule.Path is null ? 0 : 1) + (rule.Coalesce is null ? 0 : 1) + (Specified(rule.Constant) ? 1 : 0);
        Check(selectors == 1, "needs exactly one of path, constant and coalesce");
        Check(rule.Path is null || ProviderManifest.IsPath(rule.Path), "has an unsupported path");
        Check(rule.Coalesce is null || rule.Coalesce.Length > 0 && rule.Coalesce.All(ProviderManifest.IsPath), "has invalid coalesce paths");
        Check(!Specified(rule.Constant) || Present(rule.Constant), "cannot use a null constant");
        Check(!Specified(rule.Default) || Present(rule.Default), "cannot use a null default");

        string type = Fields[field];
        Check(rule.Type is null || rule.Type == type, $"must produce {type}");
        int operations = (rule.Contains is null ? 0 : 1) + (rule.Exists is null ? 0 : 1) + (Specified(rule.EqualTo) ? 1 : 0);
        Check(operations <= 1 && (operations == 0 || type == "boolean" && rule.EnumMap is null),
            "needs at most one boolean predicate, without enumMap");
        Check(rule.Exists is null or true && (rule.Contains is null || rule.Contains.Length > 0)
            && (rule.Exhaustive is null || rule.Contains is not null)
            && (!Specified(rule.EqualTo) || rule.EqualTo.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False),
            "has invalid predicate options");

        bool scale = rule.Multiply.HasValue || rule.Divide.HasValue;
        Check(!scale || type is "integer" or "decimal", "can only scale numeric fields");
        Check(rule.Divide is null or not 0, "cannot divide by zero");
        Check(rule.EnumMap is null || rule.EnumMap.Count > 0, "needs a nonempty enumMap");
        bool hasSchedule = rule.WindowsPath is not null || rule.StartHourPath is not null || rule.EndHourPath is not null || rule.Rates is not null;
        if (type == "daily-off-peak")
        {
            Check(rule.Type == type && rule.Path is not null && !Specified(rule.Default) && rule.EnumMap is null
                && ProviderManifest.IsPath(rule.WindowsPath) && ProviderManifest.IsPath(rule.StartHourPath)
                && ProviderManifest.IsPath(rule.EndHourPath), "needs a daily-off-peak path and window selectors");
            Check(rule.Rates is { } rates && rates.ContainsKey("input_cost_per_token") && rates.ContainsKey("output_cost_per_token")
                && rates.All(r => BasePricing.Contains(r.Key) && ProviderManifest.IsPath(r.Value)), "needs valid input and output rate paths");
        }
        else
            Check(!hasSchedule, "cannot specify daily-off-peak options");

        try
        {
            if (Present(rule.Constant))
                Evaluate(field, rule, default);
            if (Present(rule.Default))
                ConvertValue(field, rule.Default);
            if (rule.EnumMap is { } map)
                foreach (var value in map.Values)
                    ConvertValue(field, value, rule.Multiply, rule.Divide);
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            throw new ConfigurationError($"Mapping {field} has an invalid constant, default or enum result.");
        }
    }

    [GeneratedRegex(@"\.([A-Za-z_][A-Za-z0-9_-]*)|\[([0-9]+)\]")]
    private static partial Regex Segments();

    // Paths are validated when the manifest is loaded.
    public static JsonElement Read(JsonElement value, string path)
    {
        foreach (Match part in Segments().Matches(path))
        {
            if (part.Groups[1].Success)
            {
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part.Groups[1].Value, out value))
                    return default;
            }
            else
            {
                int index = int.Parse(part.Groups[2].Value, CultureInfo.InvariantCulture);
                if (value.ValueKind != JsonValueKind.Array || index >= value.GetArrayLength())
                    return default;
                value = value[index];
            }
        }
        return value;
    }

    public static object? Evaluate(string field, MappingRule rule, JsonElement row)
    {
        JsonElement value = rule.Path is { } path ? Read(row, path) : rule.Constant;
        if (rule.Coalesce is { } paths)
            value = paths.Select(p => Read(row, p)).FirstOrDefault(Present);
        if (!Present(value))
            return Present(rule.Default) ? ConvertMappedValue(field, rule.Default) : null;

        if (rule.Exists == true)
            return true;
        if (rule.Contains is { } term)
        {
            if (Strings(value).Contains(term, StringComparer.Ordinal))
                return true;
            return rule.Exhaustive == true ? false : Present(rule.Default) ? ConvertValue(field, rule.Default) : null;
        }
        if (Present(rule.EqualTo))
            return JsonElement.DeepEquals(value, rule.EqualTo);
        if (rule.EnumMap is { } map)
        {
            string key = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => throw new FormatException()
            };
            if (!map.TryGetValue(key, out value))
                return null;
        }
        return Fields[field] == "daily-off-peak"
            ? Schedule(rule, value)
            : ConvertMappedValue(field, value, rule.Multiply, rule.Divide);
    }

    private static object ConvertMappedValue(string field, JsonElement value, decimal? multiply = null, decimal? divide = null)
    {
        object converted = ConvertValue(field, value, multiply, divide);
        if (field != DisplayNameField)
            return converted;

        string title = ((string)converted).Trim();
        int colon = title.IndexOf(':');
        if (colon <= 0)
            return title;
        string publisher = title[..colon].TrimEnd();
        string modelTitle = title[(colon + 1)..].TrimStart();
        return modelTitle.StartsWith(publisher, StringComparison.OrdinalIgnoreCase)
            && (modelTitle.Length == publisher.Length || !char.IsLetter(modelTitle[publisher.Length]))
            ? modelTitle : title;
    }

    private static object ConvertValue(string field, JsonElement value, decimal? multiply = null, decimal? divide = null)
    {
        switch (Fields[field])
        {
            case "decimal":
            case "integer":
                decimal number = Number(value);
                number = number * (multiply ?? 1) / (divide ?? 1);
                if (Fields[field] == "integer")
                    return number > 0 && number <= int.MaxValue && number == decimal.Truncate(number)
                        ? (int)number : throw new FormatException();
                return number >= 0 ? number : throw new FormatException();
            case "boolean":
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    return value.GetBoolean();
                return value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out bool parsed)
                    ? parsed : throw new FormatException();
            case "string":
                if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                    throw new FormatException();
                string word = value.GetString()!;
                if (field == "default_reasoning_effort" && !Efforts.Contains(word) || field == "mode" && word != "chat")
                    throw new FormatException();
                if (field == DisplayNameField && word.Any(char.IsControl))
                    throw new FormatException();
                return word;
            case "string-array":
                string[] words = Strings(value);
                return words.All(Efforts.Contains) ? words : throw new FormatException();
            default:
                throw new FormatException();
        }
    }

    public static object SafeCurrent(string field, JsonElement value)
    {
        try
        {
            if (field != "off_peak_pricing")
                return ConvertValue(field, value);
            var safe = new Dictionary<string, object>();
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name == "hours_utc")
                {
                    var windows = property.Value.ValueKind == JsonValueKind.String
                        ? new[] { property.Value.GetString()! } : Strings(property.Value);
                    if (windows.Any(s => !Regex.IsMatch(s, @"^([01][0-9]|2[0-3]):[0-5][0-9]-([01][0-9]|2[0-3]):[0-5][0-9]$")))
                        throw new FormatException();
                    safe[property.Name] = windows;
                }
                else if (BasePricing.Contains(property.Name))
                    safe[property.Name] = ConvertValue(property.Name, property.Value);
            }
            return safe.Count > 0 ? safe : "[unrecognized value]";
        }
        catch (Exception error) when (error is FormatException or OverflowException or InvalidOperationException)
        {
            return "[unrecognized value]";
        }
    }

    private static decimal Number(JsonElement value)
    {
        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
            throw new FormatException();
        if (number == 0 && text!.Split('e', 'E')[0].Any(c => c is >= '1' and <= '9'))
            throw new FormatException();
        return number;
    }

    public static string[] Strings(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
            throw new FormatException();
        return value.EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    private static Dictionary<string, object> Schedule(MappingRule rule, JsonElement value)
    {
        JsonElement windows = Read(value, rule.WindowsPath!);
        if (windows.ValueKind != JsonValueKind.Array || windows.GetArrayLength() is < 1 or > 24)
            throw new FormatException();
        var times = new List<string>();
        foreach (JsonElement window in windows.EnumerateArray())
        {
            JsonElement start = Read(window, rule.StartHourPath!);
            JsonElement end = Read(window, rule.EndHourPath!);
            if (start.ValueKind != JsonValueKind.Number || !start.TryGetInt32(out int a) || a is < 0 or > 23
                || end.ValueKind != JsonValueKind.Number || !end.TryGetInt32(out int b) || b is < 0 or > 24
                || a == b)
                throw new FormatException();
            times.Add(FormattableString.Invariant($"{a:00}:00-{b % 24:00}:00"));
        }

        var schedule = new Dictionary<string, object> { ["hours_utc"] = times.ToArray() };
        foreach (var (field, path) in rule.Rates!)
        {
            JsonElement rate = Read(value, path);
            if (Present(rate))
                schedule[field] = ConvertValue(field, rate);
            else if (field is "input_cost_per_token" or "output_cost_per_token")
                throw new FormatException();
        }
        return schedule;
    }
}
