using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiteLlmModelSync;

internal sealed record CatalogModel(string Id, string Alias, string InferenceModel, string[] AlternateIds,
    int? AdvertisedContext, string? Expiry, bool ConditionalPricing, IReadOnlyDictionary<string, object> ModelInfo,
    IReadOnlyDictionary<string, object> Pricing, IReadOnlyList<string> Warnings, string[] AliasIds)
{
    public bool MatchesExact(string deployedModel, string adapter)
        => deployedModel == Id || deployedModel == adapter + "/" + Id;
}

internal sealed record CatalogSnapshot(IReadOnlyList<CatalogModel> Models, IReadOnlySet<string> ObservedIds, bool HasCompleteEnvelope = false)
{
    public CatalogModel? Match(ProviderDefinition provider, string upstreamId)
    {
        var exact = Models.FirstOrDefault(model => model.Id == upstreamId);
        if (exact is not null || ObservedIds.Contains(upstreamId))
            return exact;
        string prefix = provider.LiteLlm.Adapter + "/";
        if (upstreamId.StartsWith(prefix, StringComparison.Ordinal))
        {
            upstreamId = upstreamId[prefix.Length..];
            exact = Models.FirstOrDefault(model => model.Id == upstreamId);
            if (exact is not null || ObservedIds.Contains(upstreamId))
                return exact;
        }
        string? suffix = provider.Matching?.StripSuffixes?.OrderByDescending(s => s.Length)
            .FirstOrDefault(s => upstreamId.EndsWith(s, StringComparison.Ordinal));
        if (suffix is not null)
        {
            upstreamId = upstreamId[..^suffix.Length];
            exact = Models.FirstOrDefault(model => model.Id == upstreamId);
            if (exact is not null || ObservedIds.Contains(upstreamId))
                return exact;
        }
        var found = Models.Where(x => x.AlternateIds.Contains(upstreamId, StringComparer.Ordinal)
            || x.AliasIds.Contains(upstreamId, StringComparer.Ordinal)).Take(2).ToArray();
        return found.Length > 1 ? throw new ConfigurationError("Ambiguous catalog identifier.") : found.SingleOrDefault();
    }
}

internal static partial class Catalog
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static CatalogSnapshot Normalize(ProviderDefinition provider, JsonElement root)
    {
        JsonElement array = Metadata.Read(root, provider.Catalog.ModelsPath);
        ProviderManifest.Require(array.ValueKind == JsonValueKind.Array, "Catalog model selector did not return an array.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var models = new List<CatalogModel>();
        foreach (JsonElement row in array.EnumerateArray())
        {
            var idValue = Metadata.Read(row, provider.Catalog.ModelIdPath);
            string? id = idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl) || !ids.Add(id))
                throw new ConfigurationError("Catalog has a missing, invalid or duplicate upstream ID.");
            if (provider.Catalog.Eligibility is { } eligibility)
            {
                try
                {
                    if (!Metadata.Strings(Metadata.Read(row, eligibility.Path)).Contains(eligibility.Contains, StringComparer.Ordinal))
                        continue;
                }
                catch (FormatException)
                {
                    throw new ConfigurationError("Catalog has a missing or invalid eligibility array.");
                }
            }
            models.Add(NormalizeModel(provider, row, id));
        }
        return new(models.AsReadOnly(), ids.ToFrozenSet(StringComparer.Ordinal));
    }

    private static CatalogModel NormalizeModel(ProviderDefinition provider, JsonElement row, string id)
    {
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        var pricing = new Dictionary<string, object>(StringComparer.Ordinal);
        var warnings = new List<string>();
        foreach (var (field, rule) in provider.Metadata)
        {
            try
            {
                if (Metadata.Evaluate(field, rule, row) is { } value)
                    (Metadata.BasePricing.Contains(field) ? pricing : fields)[field] = value;
            }
            catch (Exception error) when (error is FormatException or OverflowException)
            {
                warnings.Add($"Invalid source value for {field}.");
            }
        }

        string[] alternate = provider.Matching?.AlternateIdPaths?.Select(p => Metadata.Read(row, p))
            .Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        string[] aliases = [];
        JsonElement aliasValues = provider.Matching?.AliasIdsPath is { } aliasPath ? Metadata.Read(row, aliasPath) : default;
        if (Metadata.Present(aliasValues))
        {
            try
            {
                aliases = Metadata.Strings(aliasValues).Where(Deployment.ValidIdentity)
                    .Distinct(StringComparer.Ordinal).ToArray();
            }
            catch (FormatException)
            {
                throw new ConfigurationError("Catalog has an invalid model alias array.");
            }
        }
        string? expiry = null;
        bool conditionalPricing = false;
        if (provider.Diagnostics is { } diagnostics)
        {
            if (diagnostics.ExpiryPath is { } expiryPath)
            {
                JsonElement value = Metadata.Read(row, expiryPath);
                if (value.ValueKind == JsonValueKind.String)
                    expiry = value.GetString();
            }
            if (diagnostics.ConditionalPricingPath is { } pricePath)
            {
                JsonElement conditions = Metadata.Read(row, pricePath);
                conditionalPricing = Metadata.Present(conditions)
                    && !(conditions.ValueKind == JsonValueKind.Array && conditions.GetArrayLength() == 0);
                if (conditionalPricing)
                    warnings.Add("Catalog supplies pricing that is outside the mapped default rates.");
            }
        }
        return new(id, Alias(provider, id), provider.LiteLlm.ModelTemplate.Replace("{modelId}", id, StringComparison.Ordinal),
            alternate, fields.TryGetValue("max_input_tokens", out var context) ? (int)context : null,
            expiry, conditionalPricing, fields.AsReadOnly(), pricing.AsReadOnly(), warnings.AsReadOnly(), aliases);
    }

    public static CatalogModel WithDetails(ProviderDefinition provider, CatalogModel model, JsonElement detail)
    {
        var supplementary = NormalizeModel(provider, detail, model.Id);
        return model with
        {
            ModelInfo = Merge(model.ModelInfo, supplementary.ModelInfo),
            Pricing = Merge(model.Pricing, supplementary.Pricing),
            AdvertisedContext = supplementary.AdvertisedContext ?? model.AdvertisedContext,
            Expiry = supplementary.Expiry ?? model.Expiry,
            ConditionalPricing = model.ConditionalPricing || supplementary.ConditionalPricing,
            Warnings = model.Warnings.Concat(supplementary.Warnings).Distinct().ToArray()
        };
    }

    private static IReadOnlyDictionary<string, object> Merge(IReadOnlyDictionary<string, object> original,
        IReadOnlyDictionary<string, object> supplementary)
    {
        var values = new Dictionary<string, object>(original, StringComparer.Ordinal);
        foreach (var (field, value) in supplementary)
            values[field] = value;
        return values.AsReadOnly();
    }

    public static string Alias(ProviderDefinition provider, string id)
    {
        string name = id;
        int slash = id.IndexOf('/');
        if (slash > 0 && slash < id.Length - 1)
        {
            string org = id[..slash];
            string model = id[(slash + 1)..];
            bool repeated = org.Equals(provider.Id, StringComparison.OrdinalIgnoreCase)
                || (model.StartsWith(org, StringComparison.OrdinalIgnoreCase)
                    && (model.Length == org.Length || !char.IsLetter(model[org.Length])));
            name = repeated ? model : org + "-" + model;
        }
        name = Whitespace().Replace(name.Trim().Replace('/', '-'), provider.Naming.ReplaceSpaces);
        return provider.Id + "/" + (provider.Naming.Lowercase ? name.ToLowerInvariant() : name);
    }
}
