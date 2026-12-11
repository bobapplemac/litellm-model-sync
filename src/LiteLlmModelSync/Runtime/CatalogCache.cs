namespace LiteLlmModelSync;

internal sealed record CatalogRead(CatalogSnapshot Snapshot, bool Fresh);

internal sealed class CatalogCache(TimeProvider time, Action<string> refreshed)
{
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private sealed class Entry(string fingerprint)
    {
        public string Fingerprint { get; } = fingerprint;
        public CatalogSnapshot? Snapshot { get; set; }
        public long LastRefresh { get; set; }
        public long LastFailure { get; set; }
        public long? LastMissRefresh { get; set; }
        public int Failures { get; set; }
        public HashSet<string> CheckedModels { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, CatalogModel> Details { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (long Timestamp, string Error)> DetailFailures { get; } = new(StringComparer.Ordinal);
    }

    public void Prune(IEnumerable<string> activeProviders)
    {
        var active = activeProviders.ToHashSet(StringComparer.Ordinal);
        foreach (string key in entries.Keys.ToArray())
            if (!active.Contains(key))
                entries.Remove(key);
    }

    public async Task<CatalogRead?> Get(ModelApi api, Manifest manifest, IEnumerable<string> deployedModels,
        int defaultRefreshSeconds, CancellationToken cancellation)
    {
        var provider = manifest.Definition;
        string fingerprint = StateStore.Hash(manifest.Unresolved);
        if (!entries.TryGetValue(provider.Id, out var entry) || entry.Fingerprint != fingerprint)
            entries[provider.Id] = entry = new Entry(fingerprint);

        if (entry.Failures > 0 && time.GetElapsedTime(entry.LastFailure) < RetryDelay(entry.Failures))
            return null;

        var requested = deployedModels.ToHashSet(StringComparer.Ordinal);
        entry.CheckedModels.IntersectWith(requested);
        var interval = TimeSpan.FromSeconds(provider.Sync.RefreshIntervalSeconds ?? defaultRefreshSeconds);
        if (entry.Snapshot is { } cached && entry.Failures == 0 && time.GetElapsedTime(entry.LastRefresh) < interval)
        {
            string prefix = provider.LiteLlm.Adapter + "/";
            foreach (string model in requested)
                if (cached.ObservedIds.Contains(model) || model.StartsWith(prefix, StringComparison.Ordinal)
                    && cached.ObservedIds.Contains(model[prefix.Length..]))
                    entry.CheckedModels.Add(model);
            if (entry.CheckedModels.SetEquals(requested)
                || entry.LastMissRefresh is { } lastMiss && time.GetElapsedTime(lastMiss) < TimeSpan.FromSeconds(30))
                return new(cached, false);
            entry.LastMissRefresh = time.GetTimestamp();
        }

        try
        {
            var snapshot = await api.Catalog(provider, cancellation);
            entry.Snapshot = snapshot;
            entry.LastRefresh = time.GetTimestamp();
            entry.Failures = 0;
            entry.CheckedModels = requested;
            entry.Details.Clear();
            entry.DetailFailures.Clear();
            refreshed(provider.Id);
            return new(snapshot, true);
        }
        catch (Exception error) when (error is ApiError or ConfigurationError)
        {
            entry.Failures = Math.Min(entry.Failures + 1, 5);
            entry.LastFailure = time.GetTimestamp();
            throw;
        }
    }

    public async Task<CatalogModel> Details(ModelApi api, ProviderDefinition provider, CatalogModel model, CancellationToken cancellation)
    {
        if (provider.ModelDetails is null)
            return model;
        var entry = entries[provider.Id];
        if (entry.Details.TryGetValue(model.Id, out var cached))
            return cached;
        if (entry.DetailFailures.TryGetValue(model.Id, out var failure) && time.GetElapsedTime(failure.Timestamp) < TimeSpan.FromMinutes(1))
            throw new ConfigurationError(failure.Error);
        try
        {
            var result = await api.Details(provider, model, cancellation);
            entry.Details[model.Id] = result;
            entry.DetailFailures.Remove(model.Id);
            return result;
        }
        catch (Exception error) when (error is ApiError or ConfigurationError)
        {
            entry.DetailFailures[model.Id] = (time.GetTimestamp(), error.Message);
            throw;
        }
    }

    private static TimeSpan RetryDelay(int failures) => TimeSpan.FromSeconds(Math.Min(300, 30 * (1 << (failures - 1))));
}
