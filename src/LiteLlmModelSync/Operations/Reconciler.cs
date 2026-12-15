using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace LiteLlmModelSync;

internal sealed record ReconciliationReport(string Action, string Provider, string Model, string Alias, string? DeploymentId,
    CatalogEvidence Source, FieldValues? Current, FieldValues Mapped, FieldValues Changes,
    IReadOnlyList<string> Notes, bool DryRun);

internal sealed record CatalogEvidence(string Id, int? AdvertisedContext, bool ExactMatch);
internal sealed record FieldValues(IReadOnlyDictionary<string, object> ModelInfo, IReadOnlyDictionary<string, object> Pricing);

internal sealed class Reconciler(ModelApi api, ProviderFiles definitions, Settings settings, Action<string> warning,
    StateSession state, CatalogCache? cache = null)
{
    private readonly ProviderDefinition[] providers = definitions.Providers.Values.Select(x => x.Definition).ToArray();

    public async Task<ReconciliationReport> Inspect(string providerId, string modelId, string? deploymentId, CancellationToken cancellation)
    {
        var provider = FindProvider(providerId);
        var inventory = await api.Inventory(cancellation);
        var row = Select(inventory, provider, modelId, deploymentId);
        var catalog = await api.Catalog(provider, cancellation);
        var model = row is null ? catalog.Models.SingleOrDefault(x => x.Id == modelId) : catalog.Match(provider, row.Model);
        if (model is null)
            throw new ConfigurationError("The requested model was not found in the eligible upstream catalog.");

        model = await api.Details(provider, model, cancellation);
        bool exact = row is null || model.MatchesExact(row.Model, provider.LiteLlm.Adapter);
        var plan = MetadataPlan.Build(model, row, false, exact, row is null ? null : state.Observe(row, provider));
        return Report(row is null ? "unregistered" : "inspect", provider, model, row?.Alias ?? model.Alias, row, plan, exact, false);
    }

    public async Task<ReconciliationReport> Add(string providerId, string modelId, string? alias, bool dryRun, CancellationToken cancellation)
    {
        var provider = FindProvider(providerId);
        var catalog = await api.Catalog(provider, cancellation);
        var model = catalog.Models.SingleOrDefault(x => x.Id == modelId)
            ?? throw new ConfigurationError("Add requires an exact ID in the eligible upstream catalog.");
        string requestedAlias = alias ?? model.Alias;
        if (!Deployment.ValidIdentity(requestedAlias))
            throw new ConfigurationError("The alias must be nonempty and contain no control characters.");
        string credential = Credential(provider);
        await api.VerifyCredential(credential, cancellation);
        model = await api.Details(provider, model, cancellation);

        // Check identity and alias collisions as close to create as possible.
        var inventory = await api.Inventory(cancellation);
        var existing = ExistingForAdd(inventory, provider, model, requestedAlias);
        if (existing is not null)
        {
            if (!existing.CanWrite)
                throw new ConfigurationError("The equivalent deployment is outside the supported writable database scope.");
            var owner = state.Observe(existing, provider);
            // Preserve the row revision used to verify that the app still owns a block.
            if (existing.Blocked == true && owner.Availability is { BlockedByApp: true } or { Review: true } or { PendingBlock: not null })
                return Report("unchanged", provider, model, existing.Alias, existing,
                    new MetadataPlan([], [], ["The existing deployment is blocked and its metadata was left unchanged."]), true, dryRun);
            var update = MetadataPlan.Build(model, existing, false, true, owner);
            string action = await Apply(provider, model, existing, update, false, true, dryRun, cancellation);
            if (alias is not null && alias != existing.Alias)
                update = update with { Notes = [.. update.Notes, "The equivalent deployment already uses another alias. Its alias was preserved."] };
            return Report(action, provider, model, existing.Alias, existing, update, true, dryRun);
        }

        if (model.AliasIds.Length > 0 && inventory.Any(row => Associate(row).Provider?.Id == provider.Id
            && model.AliasIds.Any(id => MatchesId(row, provider, id))
            && catalog.Match(provider, row.Model)?.Id == model.Id))
            throw new ConfigurationError("A deployment already uses an upstream alias for this model. Use sync with its deployment ID.");

        var plan = MetadataPlan.Build(model, null, false, true);
        string id = CreateId(provider, model);
        if (inventory.Any(x => x.Id == id))
            throw new ConfigurationError("The intended deployment ID is already in use.");
        if (dryRun)
            return Report("create", provider, model, requestedAlias, null, plan, true, true) with { DeploymentId = id };

        var parameters = new Dictionary<string, object>(plan.Prices)
        {
            ["model"] = model.InferenceModel,
            ["api_base"] = provider.LiteLlm.ApiBase,
            ["litellm_credential_name"] = credential
        };
        bool bareModel = provider.LiteLlm.ModelTemplate == "{modelId}";
        if (bareModel)
            parameters["custom_llm_provider"] = provider.LiteLlm.Adapter;
        var info = new Dictionary<string, object>(plan.Info)
        {
            ["id"] = id,
            [Deployment.AssociationKey] = provider.Id
        };
        var ownership = state.StageCreate(id, requestedAlias, model, provider, plan);
        bool uncertain = false;
        try
        {
            await api.Create(new { model_name = requestedAlias, litellm_params = parameters, model_info = info }, cancellation);
        }
        catch (ApiError error) when (error.MayHaveCommitted || error.Status == HttpStatusCode.Conflict)
        {
            uncertain = true;
        }
        catch (ApiError)
        {
            state.Reject(ownership);
            throw;
        }

        try
        {
            var created = await api.Read(id, cancellation);
            if (created.Alias != requestedAlias || created.Provider != provider.Id || !Equivalent(created, provider, model)
                || !created.CanWrite || bareModel && (created.Model != model.Id || created.Adapter != provider.LiteLlm.Adapter))
                throw new ConfigurationError("LiteLLM read-back did not verify the created deployment.");
            if (!state.Verify(created, provider, ownership, plan, uncertain))
                throw new ConfigurationError("LiteLLM read-back did not verify the created metadata.");
        }
        catch (Exception error) when (error is ApiError or ConfigurationError)
        {
            throw new ConfigurationError(uncertain
                ? "The create outcome is uncertain and read-back did not verify it. Check LiteLLM inventory before repeating the command."
                : "LiteLLM accepted create, but read-back did not verify the deployment and its metadata.");
        }
        return Report("created", provider, model, requestedAlias, null, plan, true, false) with { DeploymentId = id };
    }

    public async Task<(IReadOnlyList<ReconciliationReport> Reports, bool Failed)> Sync(string? providerId, string? modelId, string? deploymentId,
        bool dryRun, bool force, CancellationToken cancellation)
    {
        if (definitions.Unidentified)
            throw new ConfigurationError("Provider definitions could not be loaded safely.");
        var selected = providerId is null ? null : FindProvider(providerId);
        if (selected is not null && !selected.Sync.Enabled)
            throw new ConfigurationError("Synchronization is disabled for the requested provider.");
        var inventory = await api.Inventory(cancellation);
        bool targeted = modelId is not null || deploymentId is not null;
        IEnumerable<Deployment> rows = inventory;
        if (targeted)
        {
            var row = Select(inventory, selected, modelId, deploymentId)
                ?? throw new ConfigurationError("No visible deployment matched the requested target.");
            rows = [row];
        }

        var reports = new List<ReconciliationReport>();
        bool failed = selected is null && definitions.Errors.Count > 0;
        var candidates = new List<(Deployment Row, ProviderDefinition Provider, Ownership Ownership)>();
        foreach (var row in rows)
        {
            var (provider, conflict) = Associate(row);
            if (conflict && (selected is null || row.Provider == selected.Id || row.Credential == Credential(selected)
                || row.ApiBase is not null && SameBase(row.ApiBase, selected.LiteLlm.ApiBase)))
            {
                warning("A deployment has conflicting or ambiguous provider evidence and was skipped.");
                failed = true;
            }
            if (provider is null || selected is not null && provider.Id != selected.Id)
                continue;
            if (!provider.Enabled || !provider.Sync.Enabled || !row.CanWrite)
            {
                if (targeted)
                    throw new ConfigurationError("The selected deployment is outside the enabled and writable database scope.");
                continue;
            }
            candidates.Add((row, provider, state.Observe(row, provider)));
        }
        if (targeted && candidates.Count == 0)
            throw new ConfigurationError("The selected deployment could not be associated with an enabled provider.");

        cache?.Prune(candidates.Select(x => x.Provider.Id));
        foreach (var group in candidates.GroupBy(x => x.Provider.Id))
        {
            var provider = group.First().Provider;
            CatalogRead read;
            try
            {
                if (cache is null)
                    read = new(await api.Catalog(provider, cancellation), true);
                else
                {
                    var cached = await cache.Get(api, definitions.Providers[provider.Id], group.Select(x => x.Row.Model),
                        settings.Get<int>("sync.catalog_refresh_interval_seconds"), cancellation);
                    if (cached is null)
                        continue;
                    read = cached;
                }
            }
            catch (Exception error) when (error is ApiError or ConfigurationError)
            {
                warning($"{provider.Id}: {error.Message}");
                failed = true;
                continue;
            }

            var availability = new AvailabilityPolicy(api, state, provider, settings, warning);
            bool complete = availability.Accept(read);
            var details = new Dictionary<string, CatalogModel>(StringComparer.Ordinal);
            foreach (var (row, _, ownership) in group)
            {
                try
                {
                    var model = read.Snapshot.Match(provider, row.Model);
                    var decision = await availability.Evaluate(row, ownership, read, complete, model, dryRun, cancellation);
                    if (decision.Action is { } action)
                    {
                        FieldValues fields = new(new Dictionary<string, object>(), new Dictionary<string, object>());
                        reports.Add(new(action, provider.Id, row.Model, row.Alias, row.Id,
                            new(model?.Id ?? row.Model, model?.AdvertisedContext, model?.MatchesExact(row.Model, provider.LiteLlm.Adapter) == true),
                            null, fields, fields, [], dryRun));
                        continue;
                    }
                    if (model is null)
                    {
                        if (targeted)
                            warning($"{provider.Id}: The targeted deployment had no eligible upstream match.");
                        failed |= targeted;
                        continue;
                    }
                    if (decision.HoldMetadata)
                        continue;
                    if (!details.TryGetValue(model.Id, out var detailed))
                    {
                        detailed = cache is null ? await api.Details(provider, model, cancellation)
                            : await cache.Details(api, provider, model, cancellation);
                        details.Add(model.Id, detailed);
                    }
                    bool exact = detailed.MatchesExact(row.Model, provider.LiteLlm.Adapter);
                    var plan = MetadataPlan.Build(detailed, row, force, exact, ownership);
                    string outcome = await Apply(provider, detailed, row, plan, force, exact, dryRun, cancellation);
                    reports.Add(Report(outcome, provider, detailed, row.Alias, row, plan, exact, dryRun));
                }
                catch (Exception error) when (error is ApiError or ConfigurationError)
                {
                    warning($"{provider.Id}: {error.Message}");
                    failed = true;
                }
            }
        }
        return (reports, failed);
    }

    private async Task<string> Apply(ProviderDefinition provider, CatalogModel model, Deployment row, MetadataPlan plan, bool force,
        bool exact, bool dryRun, CancellationToken cancellation)
    {
        if (!plan.HasChanges && plan.Adopt.Count == 0)
            return "unchanged";
        if (dryRun)
            return plan.HasChanges ? "update" : "restore ownership";

        var latest = await api.Read(row.Id, cancellation);
        var ownership = state.Observe(latest, provider);
        var latestPlan = MetadataPlan.Build(model, latest, force, exact, ownership);
        if (!plan.UnchangedSincePlanning(row, latest) || !SameChanges(plan.Info, latestPlan.Info)
            || !SameChanges(plan.Prices, latestPlan.Prices) || !SameChanges(plan.Adopt, latestPlan.Adopt))
            throw new ConfigurationError("The deployment changed after planning. Run the command again to review its current values.");
        if (!plan.HasChanges)
        {
            state.Verify(latest, provider, ownership, plan);
            return "ownership restored";
        }

        state.Stage(latest, ownership, plan);
        bool uncertain = false;
        try { await api.Patch(row.Id, plan.PatchPayload(row.Id), cancellation); }
        catch (ApiError error) when (error.Status == HttpStatusCode.Forbidden)
        {
            state.Reject(ownership);
            throw new ConfigurationError("LiteLLM denied PATCH. Check the management key's concrete deployment update grant.");
        }
        catch (ApiError error) when (error.MayHaveCommitted)
        {
            uncertain = true;
        }
        catch (ApiError)
        {
            state.Reject(ownership);
            throw;
        }

        try
        {
            var verified = await api.Read(row.Id, cancellation);
            if (!MetadataPlan.SameDeployment(latest, verified))
                throw new ConfigurationError("The deployment identity changed before read-back.");
            if (!state.Verify(verified, provider, ownership, plan, uncertain))
                throw new ConfigurationError("The deployment read-back did not match the planned update.");
        }
        catch (Exception error) when (error is ApiError or ConfigurationError)
        {
            throw new ConfigurationError(uncertain
                ? "The PATCH outcome is uncertain and read-back did not verify it."
                : "LiteLLM accepted PATCH, but read-back did not verify the deployment and its metadata.");
        }
        return "updated";
    }

    private static bool SameChanges(Dictionary<string, object> left, Dictionary<string, object> right)
        => left.Count == right.Count && left.All(item => right.TryGetValue(item.Key, out var other)
            && MetadataPlan.Equal(JsonSerializer.SerializeToElement(item.Value), JsonSerializer.SerializeToElement(other), item.Key));

    private Deployment? Select(IReadOnlyList<Deployment> inventory, ProviderDefinition? provider, string? modelId, string? deploymentId)
    {
        var matches = inventory.Where(row => (deploymentId is null || row.Id == deploymentId)
            && (modelId is null || row.Alias == modelId || MatchesId(row, provider, modelId)))
            .Select(row => (Row: row, Association: Associate(row)))
            .Where(item => provider is null || item.Association.Provider?.Id == provider.Id
                || item.Association.Conflict || deploymentId is not null).ToArray();

        if (matches.Length > 1)
            throw new ConfigurationError("Multiple deployments match. Select an exact --deployment-id.");
        if (matches.Length == 0)
        {
            if (deploymentId is not null)
                throw new ConfigurationError("The requested deployment ID does not match the selected model.");
            return null;
        }

        var match = matches[0];
        if (match.Association.Conflict || match.Association.Provider is null
            || provider is not null && match.Association.Provider.Id != provider.Id)
            throw new ConfigurationError("The selected deployment has missing or conflicting provider evidence.");
        return match.Row;
    }

    private Deployment? ExistingForAdd(IEnumerable<Deployment> inventory, ProviderDefinition provider, CatalogModel model, string alias)
    {
        var rows = inventory.ToArray();
        var equivalent = rows.Where(x => Equivalent(x, provider, model) && Associate(x).Provider?.Id == provider.Id).ToArray();
        if (equivalent.Length > 1)
            throw new ConfigurationError("Multiple equivalent deployments already exist. Use sync with --deployment-id.");
        var existing = equivalent.SingleOrDefault();
        if (rows.Any(x => x.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase) && x.Id != existing?.Id))
            throw new ConfigurationError("The requested alias belongs to another deployment.");
        if (rows.Any(x => x.Id != existing?.Id && model.MatchesExact(x.Model, provider.LiteLlm.Adapter) && (Associate(x).Provider?.Id == provider.Id
            || Associate(x).Conflict && (x.Credential == Credential(provider) || x.Provider == provider.Id))))
            throw new ConfigurationError("A deployment for this upstream ID has conflicting routing or provider evidence.");
        return existing;
    }

    private (ProviderDefinition? Provider, bool Conflict) Associate(Deployment row)
    {
        IEnumerable<ProviderDefinition> candidates = providers;
        bool hadEvidence = false;
        void Narrow(IEnumerable<ProviderDefinition> evidence)
        {
            candidates = candidates.Intersect(evidence).ToArray();
            hadEvidence = true;
        }

        if (row.Provider is { } explicitId)
            Narrow(providers.Where(p => p.Id == explicitId));
        if (row.Credential is { } credential)
        {
            var named = providers.Where(p => Credential(p) == credential).ToArray();
            if (named.Length == 0)
                return (null, hadEvidence);
            Narrow(named);
        }

        if (row.ApiBase is { } apiBase)
        {
            var byBase = providers.Where(p => SameBase(apiBase, p.LiteLlm.ApiBase) &&
                (row.Adapter == p.LiteLlm.Adapter || row.Model.StartsWith(p.LiteLlm.Adapter + "/", StringComparison.Ordinal))).ToArray();
            if (byBase.Length > 0)
                Narrow(byBase);
            else if (hadEvidence)
                return (null, true);
        }

        if (row.Adapter is { } adapter && hadEvidence)
            Narrow(providers.Where(p => p.LiteLlm.Adapter == adapter));

        if (!hadEvidence && row.Credential is null && row.ApiBase is null)
        {
            // Only a provider-specific prefix is evidence on its own. Shared adapters are not.
            var byPrefix = providers.Where(p => p.Id == p.LiteLlm.Adapter && row.Model.StartsWith(p.Id + "/", StringComparison.Ordinal)
                && (row.Adapter is null || row.Adapter == p.LiteLlm.Adapter)).ToArray();
            if (byPrefix.Length > 0)
                Narrow(byPrefix);
        }

        var found = candidates.Take(2).ToArray();
        return hadEvidence ? (found.Length == 1 ? found[0] : null, found.Length != 1) : (null, false);
    }

    private ProviderDefinition FindProvider(string id)
    {
        if (definitions.Unidentified || !definitions.Providers.TryGetValue(id, out var found))
            throw new ConfigurationError("The provider has no valid loaded definition.");
        return found.Definition.Enabled ? found.Definition : throw new ConfigurationError("The requested provider is disabled.");
    }

    private static string Credential(ProviderDefinition provider) => provider.LiteLlm.CredentialName ?? provider.Id;
    private static bool MatchesId(Deployment row, ProviderDefinition? provider, string id)
        => row.Model == id || (row.Adapter ?? provider?.LiteLlm.Adapter) is { } adapter && row.Model == adapter + "/" + id
            || row.Adapter is null && provider is null && row.Model.EndsWith("/" + id, StringComparison.Ordinal)
                && row.Model[..^(id.Length + 1)].IndexOf('/') < 0;
    private static bool Equivalent(Deployment row, ProviderDefinition provider, CatalogModel model)
        => model.MatchesExact(row.Model, provider.LiteLlm.Adapter) && row.Credential == Credential(provider)
            && (row.Adapter is null || row.Adapter == provider.LiteLlm.Adapter)
            && (row.ApiBase is null || SameBase(row.ApiBase, provider.LiteLlm.ApiBase));

    private static bool SameBase(string a, string b) => Uri.TryCreate(a, UriKind.Absolute, out var left)
        && Uri.TryCreate(b, UriKind.Absolute, out var right) && left.UserInfo.Length == 0 && right.UserInfo.Length == 0
        && left.Query.Length == 0 && right.Query.Length == 0 && left.Fragment.Length == 0 && right.Fragment.Length == 0
        && left.GetLeftPart(UriPartial.Authority).Equals(right.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
        && left.AbsolutePath.TrimEnd('/') == right.AbsolutePath.TrimEnd('/');

    private static string CreateId(ProviderDefinition provider, CatalogModel model)
    {
        byte[] hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "litellm-model-sync", provider.Id, model.Id }));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80); // UUIDv8, application-defined deterministic identity.
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString();
    }

    private static ReconciliationReport Report(string action, ProviderDefinition provider, CatalogModel model, string alias,
        Deployment? row, MetadataPlan plan, bool exact, bool dryRun)
        => new(action, provider.Id, model.Id, alias, row?.Id, new(model.Id, model.AdvertisedContext, exact),
            row is null ? null : Current(row), new(model.ModelInfo, model.Pricing), new(plan.Info, plan.Prices), plan.Notes, dryRun);

    private static FieldValues Current(Deployment row)
    {
        var info = new Dictionary<string, object>();
        var prices = new Dictionary<string, object>();
        foreach (var (field, type) in Metadata.Fields)
        {
            bool price = type == "decimal";
            var value = price ? MetadataPlan.CurrentPrice(row, field) : Deployment.Value(row.Info, field);
            if (!Metadata.Present(value))
                continue;
            (price ? prices : info).Add(field, Metadata.SafeCurrent(field, value));
        }
        return new(info, prices);
    }
}
