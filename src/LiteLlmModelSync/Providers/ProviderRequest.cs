using System.Text.Json.Nodes;

namespace LiteLlmModelSync;

internal sealed record ProviderRequest(Uri Url, string Method, IReadOnlyDictionary<string, string> Headers, JsonNode? Body)
{
    public static ProviderRequest Resolve(ProviderDefinition provider, string? modelId, Func<string, string?> environment)
    {
        var catalog = provider.Catalog;
        var details = modelId is null ? null : provider.ModelDetails
            ?? throw new ConfigurationError("No model detail request is configured.");
        string url = catalog.Url;
        if (details is not null)
        {
            if (modelId is null or "" or "." or ".." || modelId!.Any(char.IsControl))
                throw new ConfigurationError("Invalid upstream ID for the detail URL.");
            url = details.Url.Replace("{modelId}", Uri.EscapeDataString(modelId), StringComparison.Ordinal);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = "litellm-model-sync/" + typeof(ProviderRequest).Assembly.GetName().Version!.ToString(2)
        };
        // Request headers and bodies can interpolate public configuration only. Secrets belong to authentication.
        string? PublicValue(string name) => name.StartsWith("PUBLIC_", StringComparison.Ordinal)
            ? environment(name) : throw new ConfigurationError("Request header and body variables must use the PUBLIC_ prefix.");

        var declared = details is null ? catalog.Headers : details.Headers;
        foreach (var (name, source) in declared ?? [])
        {
            string value = Variables.Expand(source, PublicValue);
            if (value.Any(char.IsControl))
                throw new ConfigurationError("A resolved request header contains control characters.");
            headers[name] = value;
        }

        var auth = catalog.Authentication;
        if (auth.Type != "none")
        {
            if (auth.Source != "environment")
                throw new ConfigurationError("LiteLLM 1.112.2 does not provide usable named credential values for catalog authentication.");
            string credential = Variables.Expand(auth.Value!, environment);
            if (string.IsNullOrWhiteSpace(credential) || credential.Any(char.IsControl))
                throw new ConfigurationError("The catalog authentication value is invalid.");
            headers.Add(auth.Type == "bearer" ? "Authorization" : auth.Header!,
                auth.Type == "bearer" ? "Bearer " + credential : credential);
        }

        return new(new Uri(url), details?.Method ?? catalog.Method, headers.AsReadOnly(),
            Variables.ExpandJson(details?.Body ?? catalog.Body, PublicValue));
    }
}
