using System.Text.Json.Nodes;
using System.Text.Json.Schema;

namespace LiteLlmModelSync;

internal static class ProviderSchema
{
    public static string Generate()
    {
        var schema = ProviderManifest.Json.GetJsonSchemaAsNode(typeof(ProviderDefinition), new JsonSchemaExporterOptions
        {
            TransformSchemaNode = (context, node) =>
            {
                if (node is not JsonObject obj || obj["properties"] is not JsonObject properties)
                    return node;

                Type type = context.TypeInfo.Type;
                if (type == typeof(ProviderDefinition))
                {
                    properties["$schema"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 };
                    properties["schemaVersion"]!["const"] = 1;
                    properties["id"]!["pattern"] = ProviderManifest.IdPattern;
                }
                if (type == typeof(LiteLlmDefinition))
                    properties["modelTemplate"]!["pattern"] = @"^([a-z][a-z0-9_-]{0,63}/)?\{modelId\}$";
                if (type == typeof(CatalogDefinition) || type == typeof(RequestDefinition))
                {
                    properties["method"]!["enum"] = Array("GET", "POST");
                    properties["body"] = new JsonObject { ["type"] = Array("object", "array") };
                    obj["allOf"] = new JsonArray(If(Value("method", "GET"), new JsonObject { ["not"] = Required("body") }));
                    if (type == typeof(CatalogDefinition))
                        obj["allOf"]!.AsArray().Add(If(Required("completeness"), new JsonObject
                        {
                            ["properties"] = new JsonObject
                            {
                                ["method"] = new JsonObject { ["const"] = "GET" },
                                ["url"] = new JsonObject { ["pattern"] = "^[^?]+$" },
                                ["headers"] = new JsonObject { ["maxProperties"] = 0 }
                            }
                        }));
                }
                if (type == typeof(Authentication))
                {
                    properties["type"]!["enum"] = Array("none", "bearer", "api-key");
                    properties["source"]!["enum"] = Array(null, "environment", "litellm-credential");
                    obj["allOf"] = new JsonArray(
                        If(Value("type", "none"), Forbid("source", "value", "field", "header")),
                        If(Value("type", "api-key"), Required("header")),
                        If(Value("type", "bearer"), Forbid("header")),
                        If(Value("source", "environment"), new JsonObject
                        {
                            ["required"] = Array("value"),
                            ["properties"] = new JsonObject
                            {
                                ["value"] = new JsonObject { ["type"] = "string", ["pattern"] = @"^\$\{[A-Za-z_][A-Za-z0-9_]*\}$" }
                            }
                        }),
                        If(Value("source", "litellm-credential"), Forbid("value")),
                        If(new JsonObject { ["not"] = Value("type", "none") }, Required("source")));
                }
                if (type == typeof(SyncDefinition))
                {
                    properties["missingModelPolicy"]!["enum"] = Array(null, "warn", "ignore", "disable");
                    properties["refreshIntervalSeconds"]!["minimum"] = 1;
                    properties["refreshIntervalSeconds"]!["maximum"] = 31_536_000;
                    properties["missingModelConfirmations"]!["minimum"] = 1;
                    properties["missingModelConfirmations"]!["maximum"] = 100;
                    obj["allOf"] = new JsonArray(If(Value("missingModelPolicy", "disable"), new JsonObject
                    {
                        ["properties"] = new JsonObject { ["missingModelConfirmations"] = new JsonObject { ["minimum"] = 2 } }
                    }));
                }
                if (type == typeof(MatchingDefinition))
                {
                    properties["alternateIdPaths"]!["items"] = PathSchema();
                    properties["aliasIdsPath"] = PathSchema();
                }
                if (type == typeof(NamingDefinition))
                {
                    properties["strategy"]!["const"] = "organization-deduplicate";
                    properties["replaceSpaces"]!["enum"] = Array("-", "_");
                    properties["preserveRoutingSuffixes"]!["const"] = true;
                }
                if (type == typeof(MappingRule))
                {
                    properties["coalesce"]!["minItems"] = 1;
                    properties["coalesce"]!["items"] = PathSchema();
                    properties["enumMap"]!["minProperties"] = 1;
                    properties["constant"] = new JsonObject { ["not"] = new JsonObject { ["type"] = "null" } };
                    properties["default"] = new JsonObject { ["not"] = new JsonObject { ["type"] = "null" } };
                    properties["equals"] = new JsonObject { ["type"] = Array("string", "boolean", "number") };
                    properties["exists"]!["enum"] = new JsonArray(JsonValue.Create(true), null);
                    properties["divide"]!["not"] = new JsonObject { ["const"] = 0 };
                    properties["type"]!["enum"] = Array([null, .. Metadata.Fields.Values.Distinct()]);
                    properties["rates"] = new JsonObject
                    {
                        ["type"] = Array("object", "null"),
                        ["required"] = Array("input_cost_per_token", "output_cost_per_token"),
                        ["additionalProperties"] = false,
                        ["properties"] = new JsonObject(Metadata.BasePricing.Select(name =>
                            KeyValuePair.Create<string, JsonNode?>(name, PathSchema())))
                    };
                    obj["oneOf"] = new JsonArray(Required("path"), Required("constant"), Required("coalesce"));
                    obj["allOf"] = new JsonArray([
                        ..Pairs(Metadata.Operations),
                        If(Required("exhaustive"), Required("contains")),
                        If(Value("type", "daily-off-peak"),
                            Required(["path", .. Metadata.ScheduleKeys]),
                            Forbid(Metadata.ScheduleKeys)),
                        If(new JsonObject { ["anyOf"] = new JsonArray(Metadata.Operations.Select(n => (JsonNode?)Required(n)).ToArray()) },
                            Forbid("enumMap"))]);
                }

                foreach (string key in properties.Select(p => p.Key).ToArray())
                    if (key is "path" or "modelsPath" or "modelIdPath" or "totalCountPath" or "nextPagePath" or "expiryPath" or "conditionalPricingPath" or "windowsPath" or "startHourPath" or "endHourPath")
                    {
                        properties[key]!["pattern"] = ProviderManifest.PathPattern;
                        properties[key]!["maxLength"] = 256;
                    }
                foreach (var property in properties)
                {
                    if (property.Value is not JsonObject shape)
                        continue;
                    if (shape["type"] is JsonArray kinds)
                        RemoveNull(kinds, "null");
                    if (shape["enum"] is JsonArray choices)
                        RemoveNull(choices, null);
                    if (shape.ContainsKey("default") && shape["default"] is null)
                        shape.Remove("default");
                }
                return obj;
            }
        }).AsObject();

        schema.Insert(0, "$schema", "https://json-schema.org/draft/2020-12/schema");
        schema.Insert(1, "$comment", "Generated by litellm-model-sync. Paths and input bounds receive additional runtime validation.");
        var metadata = schema["properties"]!["metadata"]!.AsObject();
        metadata["propertyNames"] = new JsonObject { ["enum"] = Array([.. Metadata.Fields.Keys]) };
        var mapping = metadata["additionalProperties"]!.DeepClone();
        metadata["properties"] = new JsonObject(Metadata.Fields.Select(field => KeyValuePair.Create<string, JsonNode?>(field.Key,
            new JsonObject
            {
                ["properties"] = new JsonObject { ["type"] = new JsonObject { ["const"] = field.Value } },
                ["allOf"] = field.Value switch
                {
                    "boolean" => new JsonArray(Forbid("multiply", "divide")),
                    "integer" or "decimal" => new JsonArray(Forbid(Metadata.Operations)),
                    "daily-off-peak" => new JsonArray(Required("type"), Forbid([.. Metadata.Operations, "default", "enumMap", "multiply", "divide"])),
                    _ => new JsonArray(Forbid([.. Metadata.Operations, "multiply", "divide"]))
                }
            })));
        schema["$defs"] = new JsonObject { ["mapping"] = mapping };
        metadata["additionalProperties"] = false;
        foreach (var property in metadata["properties"]!.AsObject())
            property.Value!["allOf"]!.AsArray().Insert(0, new JsonObject { ["$ref"] = "#/$defs/mapping" });

        return schema.ToJsonString(ProviderManifest.Json) + "\n";
    }

    private static void RemoveNull(JsonArray values, string? name)
    {
        var node = values.FirstOrDefault(v => v?.ToString() == name);
        if (values.Contains(node) && node?.ToString() == name)
            values.Remove(node);
    }

    private static JsonObject PathSchema() => new() { ["type"] = "string", ["pattern"] = ProviderManifest.PathPattern, ["maxLength"] = 256 };
    private static JsonArray Array(params string?[] values) => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
    private static JsonObject Required(params string[] keys) => new() { ["required"] = Array(keys) };
    private static JsonObject Value(string key, string value) => new()
    {
        ["required"] = Array(key),
        ["properties"] = new JsonObject { [key] = new JsonObject { ["const"] = value } }
    };
    private static JsonObject If(JsonObject test, JsonObject then, JsonObject? otherwise = null)
    {
        var result = new JsonObject { ["if"] = test, ["then"] = then };
        if (otherwise is not null) result["else"] = otherwise;
        return result;
    }
    private static JsonObject Forbid(params string[] keys) => new()
    {
        ["not"] = new JsonObject { ["anyOf"] = new JsonArray(keys.Select(k => (JsonNode?)Required(k)).ToArray()) }
    };
    private static JsonNode?[] Pairs(string[] values) => values.SelectMany((k, i) => values.Skip(i + 1).Select(v =>
        (JsonNode?)new JsonObject { ["not"] = Required(k, v) })).ToArray();
}
