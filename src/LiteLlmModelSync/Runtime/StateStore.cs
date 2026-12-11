using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiteLlmModelSync;

internal sealed record Availability(string CatalogScope, bool SeenExactly = false, int Confirmations = 0,
    bool BlockedByApp = false, string? BlockVersion = null, bool Review = false, bool? PendingBlock = null);
internal sealed record PendingField(JsonElement Before, JsonElement Intended);
[method: JsonConstructor]
internal sealed record Ownership(string Identity, Dictionary<string, JsonElement> Written, HashSet<string> Overrides,
    Dictionary<string, PendingField> Pending)
{
    public Availability? Availability { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastMetadataSyncUtc { get; set; }

    public Ownership(string identity) : this(identity, new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)) { }
}

internal sealed record StoredState(int Version, DateTimeOffset UpdatedUtc, Dictionary<string, Ownership> Deployments)
{
    public Dictionary<string, int> CatalogCounts { get; init; } = new(StringComparer.Ordinal);
}

internal sealed class StateStore(Settings settings, TimeProvider time)
{
    private readonly string directory = settings.Get<string>("storage.data_path");
    private readonly string gateway = Hash(settings.Get<string>("litellm.base_url").TrimEnd('/'));

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    public async Task<FileStream?> Acquire(bool wait, CancellationToken cancellation)
    {
        Directory.CreateDirectory(directory);
        long started = time.GetTimestamp();
        var limit = wait ? TimeSpan.FromSeconds(settings.Get<int>("sync.lock_timeout_seconds")) : TimeSpan.Zero;
        string file = Path.Combine(directory, "sync.lock");
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return new FileStream(file, PrivateFile(FileMode.OpenOrCreate)); }
            catch (IOException)
            {
                var remaining = limit - time.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    return null;
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100), time, cancellation);
            }
        }
    }

    public StateSession Load(FileStream? lease, Action<string> warning)
    {
        string file = Path.Combine(directory, "state.json");
        Dictionary<string, Ownership> rows;
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        DateTimeOffset? savedAt = null;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 16 * 1024 * 1024)
                throw new JsonException();
            var state = JsonSerializer.Deserialize<StoredState>(stream, Json);
            if (state is not { Version: 1 } || !state.Deployments.All(x => Valid(x.Value))
                || state.CatalogCounts.Any(x => x.Value < 1 || x.Key.Length != 64))
                throw new JsonException();
            rows = state.Deployments;
            counts = state.CatalogCounts;
            savedAt = state.UpdatedUtc;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            rows = new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            warning("Local ownership state is invalid. Using conservative fill-missing behavior.");
            rows = new(StringComparer.Ordinal);
        }
        return new(file, gateway, rows, counts, lease, time, warning, savedAt);
    }

    private static bool Valid(Ownership? row) => row is not null && row.Identity.Length == 64
        && row.Written.All(x => ValidValue(x.Key, x.Value)) && row.Overrides.All(name => name is not null && Metadata.Fields.ContainsKey(name))
        && !row.Overrides.Any(row.Written.ContainsKey)
        && (row.Availability is null || row.Availability.CatalogScope.Length == 64
            && row.Availability.Confirmations is >= 0 and <= 100
            && (row.Availability.BlockVersion is null || row.Availability.BlockedByApp && row.Availability.BlockVersion.Length == 64))
        && row.Pending.All(x => x.Value is not null && ValidValue(x.Key, x.Value.Intended)
            && (x.Value.Before.ValueKind == JsonValueKind.Null || ValidValue(x.Key, x.Value.Before)));

    private static bool ValidValue(string field, JsonElement value) => Metadata.Fields.ContainsKey(field)
        && Metadata.Present(value) && Metadata.SafeCurrent(field, value) is not "[unrecognized value]";

    internal static string Hash<T>(T input) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));

    internal static FileStreamOptions PrivateFile(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }
}

internal sealed class StateSession(string file, string gateway, Dictionary<string, Ownership> rows, Dictionary<string, int> counts, FileStream? lease,
    TimeProvider time, Action<string> warning, DateTimeOffset? savedAt)
{
    private bool dirty;

    public object Status()
    {
        string prefix = gateway + "/";
        var deployments = rows.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new
            {
                DeploymentId = x.Key[prefix.Length..],
                x.Value.LastMetadataSyncUtc,
                OwnedFields = x.Value.Written.Count,
                PreservedFields = x.Value.Overrides.Count,
                PendingFields = x.Value.Pending.Count,
                MissingConfirmations = x.Value.Availability?.Confirmations ?? 0,
                BlockedByApp = x.Value.Availability?.BlockedByApp ?? false,
                RoutingReviewRequired = x.Value.Availability?.Review == true || x.Value.Availability?.PendingBlock is not null
            }).ToArray();
        return new { LastSavedUtc = savedAt, TrackedDeployments = deployments.Length, Deployments = deployments };
    }

    public bool AcceptCompleteCount(string catalogScope, int count)
    {
        string key = StateStore.Hash(new[] { gateway, catalogScope });
        if (counts.TryGetValue(key, out int previous))
        {
            // Reject a sudden contraction rather than teaching the baseline an unexpectedly short list.
            if (previous - count > Math.Max(1, previous / 10))
                return false;
            if (count == previous)
                return true;
        }
        counts[key] = count;
        dirty = true;
        return true;
    }

    public void SetAvailability(string id, Ownership ownership, Availability availability)
    {
        if (availability == ownership.Availability)
            return;
        ownership.Availability = availability;
        rows[Key(id)] = ownership;
        dirty = true;
    }

    public Ownership Observe(Deployment row, ProviderDefinition provider)
    {
        var current = Entry(row.Id, Identity(row, provider));
        ResolvePending(row, current);
        foreach (var (field, previous) in current.Written.ToArray())
        {
            if (!MetadataPlan.Equal(previous, Field(row, field), field))
                MarkOverride(current, field);
        }
        // Protect values already managed externally, so a later clear remains deliberate.
        foreach (string field in Metadata.Fields.Keys)
            if (!current.Written.ContainsKey(field) && Metadata.Present(Field(row, field)) && current.Overrides.Add(field))
                dirty = true;
        if (current.Written.Count != 0 || current.Overrides.Count != 0 || current.Pending.Count != 0)
            rows[Key(row.Id)] = current;
        return current;
    }

    public void Stage(Deployment row, Ownership ownership, MetadataPlan plan) => Stage(row.Id, ownership, plan, row);

    public Ownership StageCreate(string id, string alias, CatalogModel model, ProviderDefinition provider, MetadataPlan plan)
    {
        var ownership = Entry(id, Fingerprint(alias, provider, model.InferenceModel, provider.LiteLlm.Adapter,
            provider.LiteLlm.ApiBase, provider.LiteLlm.CredentialName ?? provider.Id, provider.Id));
        Stage(id, ownership, plan, null);
        return ownership;
    }

    private void Stage(string id, Ownership ownership, MetadataPlan plan, Deployment? before)
    {
        foreach (var (field, value) in plan.Info.Concat(plan.Prices))
            ownership.Pending[field] = new(SafeBefore(before is null ? default : Field(before, field), field), JsonSerializer.SerializeToElement(value));
        if (ownership.Pending.Count == 0)
            return;
        rows[Key(id)] = ownership;
        dirty = true;
        Save();
    }

    public void Reject(Ownership ownership)
    {
        if (ownership.Pending.Count == 0)
            return;
        ownership.Pending.Clear();
        dirty = true;
        Save();
    }

    public bool Verify(Deployment row, ProviderDefinition provider, Ownership ownership, MetadataPlan plan, bool uncertain = false)
    {
        if (Identity(row, provider) != ownership.Identity)
            return false;
        ResolvePending(row, ownership, uncertain);
        foreach (var (field, value) in plan.Adopt)
        {
            var expected = JsonSerializer.SerializeToElement(value);
            if (MetadataPlan.Equal(expected, Field(row, field), field))
                Record(ownership, field, expected);
        }
        bool applied = plan.Applied(row);
        if (applied && plan.HasChanges && !uncertain)
        {
            ownership.LastMetadataSyncUtc = time.GetUtcNow();
            dirty = true;
        }
        if (ownership.Written.Count != 0 || ownership.Overrides.Count != 0 || ownership.Pending.Count != 0)
            rows[Key(row.Id)] = ownership;
        Save();
        return applied;
    }

    private void ResolvePending(Deployment row, Ownership ownership, bool uncertain = false)
    {
        foreach (var (field, pending) in ownership.Pending.ToArray())
        {
            var observed = Field(row, field);
            if (MetadataPlan.Equal(pending.Intended, observed, field))
                Record(ownership, field, pending.Intended);
            else if (!MetadataPlan.Equal(pending.Before, SafeBefore(observed, field), field))
                MarkOverride(ownership, field);
            else if (uncertain)
                continue;
            ownership.Pending.Remove(field);
            dirty = true;
        }
    }

    private void Record(Ownership ownership, string field, JsonElement value)
    {
        ownership.Written[field] = value;
        ownership.Overrides.Remove(field);
        dirty = true;
    }

    private void MarkOverride(Ownership ownership, string field)
    {
        ownership.Written.Remove(field);
        if (ownership.Overrides.Add(field))
            warning($"An external edit to {field} was preserved. Use --force to restore ownership.");
        dirty = true;
    }

    private Ownership Entry(string id, string identity)
    {
        string key = Key(id);
        if (!rows.TryGetValue(key, out var existing))
            return new Ownership(identity);
        if (existing.Identity == identity)
            return existing;
        // A reused ID or changed routing cannot inherit ownership from the previous identity.
        rows.Remove(key);
        dirty = true;
        return new(identity);
    }

    public void Save()
    {
        if (!dirty || lease is null)
            return;
        string pending = file + ".tmp";
        using (var stream = new FileStream(pending, StateStore.PrivateFile(FileMode.Create)))
        {
            JsonSerializer.Serialize(stream, new StoredState(1, time.GetUtcNow(), rows) { CatalogCounts = counts }, StateStore.Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(pending, file, overwrite: true);
        dirty = false;
    }

    private string Key(string id) => gateway + "/" + id;

    private static JsonElement Field(Deployment row, string field) => Deployment.Value(
        Metadata.BasePricing.Contains(field) ? row.Parameters : row.Info, field);

    private static JsonElement SafeBefore(JsonElement value, string field)
    {
        if (!Metadata.Present(value))
            return JsonSerializer.SerializeToElement<object?>(null);
        var safe = Metadata.SafeCurrent(field, value);
        // Never journal an arbitrary existing string or object. A valid but changed value can still be detected at read-back.
        return safe is "[unrecognized value]" ? JsonSerializer.SerializeToElement<object?>(null) : JsonSerializer.SerializeToElement(safe);
    }

    private static string Identity(Deployment row, ProviderDefinition provider) => Fingerprint(row.Alias, provider, row.Model,
        row.Adapter ?? provider.LiteLlm.Adapter, row.ApiBase ?? provider.LiteLlm.ApiBase, row.Credential, row.Provider);

    private static string Fingerprint(string alias, ProviderDefinition provider, string model, string adapter, string apiBase,
        string? credential, string? association)
    {
        string prefix = adapter + "/";
        string upstream = model.StartsWith(prefix, StringComparison.Ordinal) ? model[prefix.Length..] : model;
        string address = Uri.TryCreate(apiBase, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/') : apiBase.TrimEnd('/');
        return StateStore.Hash(new[] { alias, provider.Id, upstream, adapter, address, credential, association });
    }
}
