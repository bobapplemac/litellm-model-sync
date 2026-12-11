namespace LiteLlmModelSync;

internal sealed record ProviderFiles(IReadOnlyDictionary<string, Manifest> Providers, IReadOnlyList<string> Errors, bool Unidentified)
{
    private const string ResourcePrefix = "LiteLlmModelSync.Providers.Definitions.";

    public static SortedDictionary<string, Manifest> BuiltIns()
    {
        var assembly = typeof(ProviderFiles).Assembly;
        var providers = new SortedDictionary<string, Manifest>(StringComparer.Ordinal);
        foreach (string resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).Order())
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            Manifest manifest = ProviderManifest.Parse(reader.ReadToEnd());
            providers.Add(manifest.Definition.Id, manifest);
        }
        return providers;
    }

    public static ProviderFiles Load(string directory, Settings? settings = null)
    {
        var providers = BuiltIns();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();
        bool unidentified = false;
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(directory)
                .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".json" or ".jsonc").Order(StringComparer.Ordinal).ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            files = [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(new SortedDictionary<string, Manifest>(), ["Cannot read the external provider directory."], true);
        }

        foreach (string file in files)
        {
            string? id = null;
            try
            {
                string input = File.ReadAllText(file);
                id = ProviderManifest.RecoverId(input);
                if (id is not null)
                {
                    providers.Remove(id);
                    if (!seen.Add(id))
                        throw new ConfigurationError("Duplicate external provider ID.");
                }
                Manifest manifest = ProviderManifest.Parse(input);
                providers.Add(manifest.Definition.Id, manifest);
            }
            catch (Exception error) when (error is ConfigurationError or IOException or UnauthorizedAccessException)
            {
                unidentified |= id is null;
                errors.Add(id is null ? "An external provider definition could not be read or identified."
                    : $"{id}: {(error is ConfigurationError ? error.Message : "Could not read provider definition.")}");
            }
        }
        if (unidentified)
            providers.Clear();
        if (settings is not null)
        {
            foreach (var (id, manifest) in providers.ToArray())
            {
                var sync = manifest.Definition.Sync;
                string policy = sync.MissingModelPolicy ?? settings.Get<string>("sync.missing_model_policy");
                int confirmations = sync.MissingModelConfirmations ?? settings.Get<int>("sync.missing_model_confirmations");
                if (!policy.Equals("disable", StringComparison.OrdinalIgnoreCase) || confirmations >= 2)
                    continue;
                providers.Remove(id);
                errors.Add($"{id}: Effective missing model confirmations must be at least two for disable.");
            }
        }
        return new(new System.Collections.ObjectModel.ReadOnlyDictionary<string, Manifest>(providers), errors.AsReadOnly(), unidentified);
    }
}
