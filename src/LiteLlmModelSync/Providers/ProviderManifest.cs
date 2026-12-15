using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LiteLlmModelSync;

internal sealed record ProviderDefinition(
    [property: JsonRequired] int SchemaVersion, string Id, string DisplayName, bool Enabled,
    CatalogDefinition Catalog, [property: JsonPropertyName("litellm")] LiteLlmDefinition LiteLlm, NamingDefinition Naming, SyncDefinition Sync,
    Dictionary<string, MappingRule> Metadata, MatchingDefinition? Matching = null,
    DiagnosticDefinition? Diagnostics = null, RequestDefinition? ModelDetails = null);

internal sealed record CatalogDefinition(string Url, string Method, string ModelsPath, string ModelIdPath,
    Authentication Authentication, Dictionary<string, string>? Headers = null, Eligibility? Eligibility = null, CatalogCompleteness? Completeness = null)
{
    public JsonElement Body { get; init; }
}
internal sealed record RequestDefinition(string Url, string Method, Dictionary<string, string>? Headers = null)
{
    public JsonElement Body { get; init; }
}
internal sealed record Authentication(string Type, string? Source = null, string? Value = null, string? Header = null, string? Field = null);
internal sealed record Eligibility(string Path, string Contains);
internal sealed record CatalogCompleteness(string TotalCountPath, string NextPagePath);
internal sealed record LiteLlmDefinition(string Adapter, string ApiBase, string ModelTemplate, string? CredentialName = null);
internal sealed record NamingDefinition(string Strategy, bool Lowercase = true, string ReplaceSpaces = "-", bool PreserveRoutingSuffixes = true);
internal sealed record SyncDefinition(bool Enabled = true, int? RefreshIntervalSeconds = null, string? MissingModelPolicy = null,
    int? MissingModelConfirmations = null, bool? AutoReenableMissingModels = null);
internal sealed record MatchingDefinition(string[]? StripSuffixes = null, string[]? AlternateIdPaths = null, string? AliasIdsPath = null);
internal sealed record DiagnosticDefinition(string? ExpiryPath = null, string? ConditionalPricingPath = null);
internal sealed record MappingRule(string? Path = null, string[]? Coalesce = null,
    string? Type = null, string? Contains = null, bool? Exists = null,
    Dictionary<string, JsonElement>? EnumMap = null, decimal? Multiply = null, decimal? Divide = null,
    bool? Exhaustive = null, string? WindowsPath = null, string? StartHourPath = null,
    string? EndHourPath = null, Dictionary<string, string>? Rates = null)
{
    public JsonElement Constant { get; init; }
    [JsonPropertyName("equals")]
    public JsonElement EqualTo { get; init; }
    public JsonElement Default { get; init; }
}

internal sealed record Manifest(ProviderDefinition Definition, string Unresolved);

internal static partial class ProviderManifest
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    {
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        WriteIndented = true
    };

    public static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        AllowDuplicateProperties = false
    };

    public const string IdPattern = "^[a-z][a-z0-9_-]{0,63}$";
    public const string PathPattern = @"^\$(\.[A-Za-z_][A-Za-z0-9_-]*|\[(0|[1-9][0-9]{0,8})\])*$";

    [GeneratedRegex(IdPattern)]
    private static partial Regex Identifier();
    [GeneratedRegex(PathPattern)]
    private static partial Regex Paths();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]*$")]
    private static partial Regex HeaderName();

    public static bool IsId(string? id) => id is not null && Identifier().IsMatch(id);
    public static bool IsPath(string? path) => path is { Length: <= 256 } && Paths().IsMatch(path);
    public static bool IsHttpUrl(string value, bool allowQuery = false) => value == value.Trim() && !value.Any(char.IsControl)
        && !value.Any(c => c is '{' or '}')
        && Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "https" or "http"
        && url.Host.Length > 0 && url.UserInfo.Length == 0 && (allowQuery || url.Query.Length == 0) && url.Fragment.Length == 0;

    public static Manifest Parse(string input)
    {
        ProviderDefinition definition;
        string unresolved;
        try
        {
            using var doc = JsonDocument.Parse(input, DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ConfigurationError("Provider definition must be a JSON object.");
            var node = System.Text.Json.Nodes.JsonNode.Parse(doc.RootElement.GetRawText(), documentOptions: DocumentOptions)!.AsObject();
            unresolved = node.ToJsonString(Json) + "\n";
            if (node.ContainsKey("$schema"))
            {
                Require(node["$schema"] is System.Text.Json.Nodes.JsonValue schema && schema.TryGetValue<string>(out var value)
                    && !string.IsNullOrWhiteSpace(value), "$schema must be a nonempty string.");
                node.Remove("$schema");
            }
            JsonElement root = doc.RootElement;
            RejectNullProperties(root);
            definition = node.Deserialize<ProviderDefinition>(Json)!;
        }
        catch (JsonException error)
        {
            // Do not relay parser messages or unknown property names supplied by arbitrary input.
            string location = Regex.IsMatch(error.Path ?? "", @"^\$\.[a-zA-Z][a-zA-Z0-9]*(\[\d+\])?$")
                && KnownSections.Contains(error.Path![2..].Split('[')[0]) ? $" near {error.Path}" : "";
            throw new ConfigurationError($"Invalid provider JSON or property type{location}.");
        }

        Validate(definition);
        return new(definition, unresolved);
    }

    private static void RejectNullProperties(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return;
        foreach (var property in element.EnumerateObject())
        {
            Require(property.Value.ValueKind != JsonValueKind.Null, "Provider properties cannot be null. Omit optional properties.");
            if (property.Name is not ("body" or "constant" or "default" or "equals"))
                RejectNullProperties(property.Value);
        }
    }

    private static readonly string[] KnownSections =
        ["schemaVersion", "id", "displayName", "enabled", "catalog", "liteLlm", "litellm", "naming", "matching", "sync", "diagnostics", "metadata", "modelDetails"];

    public static void Require(bool valid, string message)
    {
        if (!valid)
            throw new ConfigurationError(message);
    }

    private static void Validate(ProviderDefinition d)
    {
        Require(d.SchemaVersion == 1, "schemaVersion must be 1.");
        Require(IsId(d.Id), "id must be a lowercase provider identifier.");
        Require(!string.IsNullOrWhiteSpace(d.DisplayName), "displayName must be nonempty.");
        Require(IsId(d.LiteLlm.Adapter) && IsHttpUrl(d.LiteLlm.ApiBase), "litellm requires a valid adapter and an absolute HTTP or HTTPS apiBase.");
        Require(d.LiteLlm.ModelTemplate == "{modelId}" || d.LiteLlm.ModelTemplate == d.LiteLlm.Adapter + "/{modelId}",
            "modelTemplate must be {modelId} or the configured adapter followed by /{modelId}.");
        Require(d.LiteLlm.CredentialName is null || !string.IsNullOrWhiteSpace(d.LiteLlm.CredentialName)
            && !d.LiteLlm.CredentialName.Any(char.IsControl) && !d.LiteLlm.CredentialName.Contains("${", StringComparison.Ordinal), "credentialName must be a nonempty literal name.");
        Require(d.Naming.Strategy == "organization-deduplicate" && d.Naming.PreserveRoutingSuffixes
            && d.Naming.ReplaceSpaces is "-" or "_", "Unsupported naming strategy, whitespace replacement or suffix policy.");
        Require(d.Sync.MissingModelPolicy is null or "ignore" or "warn" or "disable", "Invalid sync.missingModelPolicy.");
        Require(d.Sync.RefreshIntervalSeconds is null or (>= 1 and <= 31_536_000), "Invalid sync.refreshIntervalSeconds.");
        Require(d.Sync.MissingModelConfirmations is null or (>= 1 and <= 100)
            && (d.Sync.MissingModelPolicy != "disable" || d.Sync.MissingModelConfirmations is null or >= 2),
            "Invalid sync.missingModelConfirmations. Disable requires at least two.");
        Require(d.Matching?.StripSuffixes?.All(s => s is not null && s.Length > 1 && s[0] == ':' && !s.Any(char.IsWhiteSpace)) != false,
            "Invalid matching.stripSuffixes.");
        Require(d.Matching?.AlternateIdPaths?.All(IsPath) != false, "Invalid matching.alternateIdPaths.");
        Require(d.Matching?.AliasIdsPath is not { } aliasPath || IsPath(aliasPath), "Invalid matching.aliasIdsPath.");
        if (d.Diagnostics is { } diagnostics)
        {
            Require(diagnostics.ExpiryPath is null || IsPath(diagnostics.ExpiryPath), "Invalid diagnostics.expiryPath.");
            Require(diagnostics.ConditionalPricingPath is null || IsPath(diagnostics.ConditionalPricingPath), "Invalid diagnostics.conditionalPricingPath.");
        }
        var c = d.Catalog;
        CheckRequest(c.Url, c.Method, c.Headers, c.Body);
        Require(IsPath(c.ModelsPath) && IsPath(c.ModelIdPath), "Invalid catalog selector path.");
        Require(c.Eligibility is null || IsPath(c.Eligibility.Path) && c.Eligibility.Contains.Length > 0, "Invalid catalog eligibility selector.");
        CheckAuth(c.Authentication);
        if (c.Completeness is { } completeness)
            Require(c.Method == "GET" && new Uri(c.Url).Query.Length == 0 && (c.Headers?.Count ?? 0) == 0
                && IsPath(completeness.TotalCountPath) && IsPath(completeness.NextPagePath),
                "Catalog completeness requires an unfiltered GET and valid total count and next page paths.");
        if (c.Authentication.Header is { } authHeader)
            Require(c.Headers?.Keys.Any(k => k.Equals(authHeader, StringComparison.OrdinalIgnoreCase)) != true,
                "A catalog header conflicts with the authentication header.");
        if (d.ModelDetails is { } details)
        {
            string sample = details.Url.Replace("{modelId}", "example", StringComparison.Ordinal);
            Require(details.Url.Split("{modelId}").Length == 2, "modelDetails.url must contain one {modelId} token.");
            CheckRequest(sample, details.Method, details.Headers, details.Body);
            Uri catalog = new(c.Url);
            Uri detail = new(sample);
            string preceding = details.Url[..details.Url.IndexOf("{modelId}", StringComparison.Ordinal)];
            Require(catalog.GetLeftPart(UriPartial.Authority) == detail.GetLeftPart(UriPartial.Authority)
                && preceding.Length >= detail.GetLeftPart(UriPartial.Authority).Length
                && !preceding.Contains('?') && detail.AbsolutePath.Contains("example", StringComparison.Ordinal),
                "modelDetails must place {modelId} in the path on the catalog origin.");
            Require(c.Authentication.Header is null || details.Headers?.Keys.Any(k => k.Equals(c.Authentication.Header, StringComparison.OrdinalIgnoreCase)) != true,
                "A detail header conflicts with the authentication header.");
        }
        foreach (var (name, mapping) in d.Metadata)
        {
            Require(Metadata.Fields.ContainsKey(name), "The manifest maps an unapproved metadata field.");
            Require(mapping is not null, $"Missing mapping for {name}.");
            Metadata.Validate(name, mapping!);
        }
    }

    private static void CheckRequest(string url, string method, Dictionary<string, string>? headers, JsonElement body)
    {
        Require(IsHttpUrl(url, allowQuery: true), "Request URL must be an absolute HTTP or HTTPS URL without credentials, environment substitutions or fragment.");
        Require(method is "GET" or "POST", "Request method must be GET or POST.");
        Require(body.ValueKind == JsonValueKind.Undefined || method == "POST" && body.ValueKind is JsonValueKind.Object or JsonValueKind.Array,
            "Only POST requests can have a JSON object or array body.");
        Variables.CheckPublicJson(body);
        if (headers is null)
            return;
        Require(headers.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == headers.Count
            && headers.All(x => HeaderName().IsMatch(x.Key) && !RestrictedHeader(x.Key)
                && x.Value is not null && !x.Value.Any(char.IsControl)),
            "Invalid, ambiguous or reserved request header. Use the authentication declaration for credentials.");
        foreach (var value in headers.Values)
            Variables.CheckPublic(value);
    }

    private static bool RestrictedHeader(string name)
    {
        string header = name.ToLowerInvariant();
        return header is "authorization" or "proxy-authorization" or "cookie" or "host" or "content-length"
            or "connection" or "transfer-encoding" || header.Contains("api-key", StringComparison.Ordinal);
    }

    private static void CheckAuth(Authentication a)
    {
        Require(a.Type is "none" or "bearer" or "api-key", "Unsupported catalog authentication type.");
        if (a.Type == "none")
        {
            Require(a.Source is null && a.Value is null && a.Header is null && a.Field is null, "Authentication none takes no options.");
            return;
        }
        Require(a.Type == "bearer" ? a.Header is null : a.Header is not null && HeaderName().IsMatch(a.Header)
            && (!RestrictedHeader(a.Header) || a.Header.Contains("api-key", StringComparison.OrdinalIgnoreCase)),
            "An API key needs a valid custom header, and bearer uses Authorization.");
        Require(a.Source switch
        {
            "environment" => Variables.IsSecretReference(a.Value) && a.Field is null,
            "litellm-credential" => a.Value is null && (a.Field is null || !string.IsNullOrWhiteSpace(a.Field) && !a.Field.Any(char.IsControl)),
            _ => false
        }, "Set authentication source and either a single environment reference or a named credential field.");
    }

    public static string? RecoverId(string text)
    {
        // A parseable but invalid override still shadows an embedded provider. Never guess at malformed JSON.
        try
        {
            using var doc = JsonDocument.Parse(text, DocumentOptions);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String && IsId(id.GetString()) ? id.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
