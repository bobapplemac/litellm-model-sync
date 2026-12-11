using System.Globalization;
using System.Text.Json;

namespace LiteLlmModelSync;

internal sealed class AvailabilityPolicy(ModelApi api, StateSession state, ProviderDefinition provider, Settings settings, Action<string> warning)
{
    private readonly string policy = provider.Sync.MissingModelPolicy ?? settings.Get<string>("sync.missing_model_policy").ToLowerInvariant();
    private readonly int threshold = provider.Sync.MissingModelConfirmations ?? settings.Get<int>("sync.missing_model_confirmations");
    private readonly bool reenable = provider.Sync.AutoReenableMissingModels ?? settings.Get<bool>("sync.auto_reenable_missing_models");
    private readonly string scope = StateStore.Hash(new
    {
        provider.Id,
        provider.Catalog.Url,
        provider.Catalog.Method,
        provider.Catalog.ModelsPath,
        provider.Catalog.ModelIdPath,
        provider.Catalog.Authentication,
        provider.Catalog.Eligibility,
        provider.Catalog.Completeness,
        provider.Matching
    });

    public bool Accept(CatalogRead read)
    {
        if (!read.Fresh)
            return false;
        if (!read.Snapshot.HasCompleteEnvelope)
        {
            if (policy == "disable" || reenable)
                Warn("Catalog completeness could not be verified. Automatic routing changes were skipped.");
            return false;
        }
        if (state.AcceptCompleteCount(scope, read.Snapshot.ObservedIds.Count))
            return true;
        Warn("The catalog was unexpectedly short. It did not count as an absence confirmation.");
        return false;
    }

    public async Task<(string? Action, bool HoldMetadata)> Evaluate(Deployment row, Ownership owner, CatalogRead read,
        bool complete, CatalogModel? model, bool dryRun, CancellationToken cancellation)
    {
        var evidence = owner.Availability ?? new Availability(scope);
        if (evidence.CatalogScope != scope)
            evidence = evidence with
            {
                CatalogScope = scope,
                SeenExactly = false,
                Confirmations = 0,
                Review = evidence.Review || evidence.BlockedByApp || evidence.PendingBlock is not null
            };

        if (evidence.PendingBlock is not null)
        {
            // A boolean read-back alone cannot attribute a block/unblock whose acknowledgement was lost.
            evidence = evidence with { PendingBlock = null, Review = true, BlockVersion = null };
            Warn("An unfinished block status change requires operator review.");
        }

        bool exact = model is not null && (row.Model == model.Id || row.Model == model.InferenceModel);
        bool listed = exact || IsListed(row.Model, read.Snapshot);
        if (evidence.BlockedByApp && row.Blocked == false)
        {
            evidence = evidence with { BlockedByApp = false, BlockVersion = null, Review = true, Confirmations = 0 };
            Warn("A deployment with a recorded app block is now enabled and was left enabled.");
        }

        if (read.Fresh && listed)
        {
            evidence = evidence with
            {
                SeenExactly = evidence.SeenExactly || (complete && exact),
                Confirmations = 0,
                Review = row.Blocked == false && exact ? false : evidence.Review
            };
        }
        else if (read.Fresh && policy == "ignore")
        {
            evidence = evidence with { Confirmations = 0 };
        }
        else if (complete && model is null && evidence.SeenExactly && !evidence.Review && row.Blocked == false)
        {
            // complete is true only for the response fetched in this operation.
            evidence = evidence with { Confirmations = Math.Min(100, evidence.Confirmations + 1) };
        }

        // Unverified catalogs need no placeholder records for rows with no availability history.
        if (owner.Availability is not null || evidence != new Availability(scope))
            state.SetAvailability(row.Id, owner, evidence);

        if (row.Blocked == true && (evidence.BlockedByApp || evidence.Review))
        {
            if (read.Fresh && exact)
            {
                if (!reenable)
                    Warn("A model returned to the catalog. Its app-blocked deployment requires manual re-enabling.");
                else if (evidence.Review || evidence.BlockVersion is null || evidence.BlockVersion != AuditVersion(row.Info))
                {
                    state.SetAvailability(row.Id, owner, evidence with { Review = true, BlockVersion = null });
                    Warn("A model returned to the catalog, but current block ownership cannot be verified. Re-enable it manually if intended.");
                }
                else if (complete)
                    return (await Transition(row, owner, evidence, blocked: false, dryRun, cancellation), true);
            }
            return (null, true);
        }

        if (model is null && policy != "ignore")
        {
            if (complete && !listed && evidence.SeenExactly && row.Blocked == false && !evidence.Review)
            {
                Warn($"A deployment had no eligible upstream match ({evidence.Confirmations}/{threshold} complete refreshes).");
                if (policy == "disable" && evidence.Confirmations >= threshold)
                    return (await Transition(row, owner, evidence, blocked: true, dryRun, cancellation), true);
            }
            else if (read.Fresh)
                Warn("A deployment had no eligible upstream match and was skipped.");
        }
        return (null, false);
    }

    private async Task<string> Transition(Deployment row, Ownership owner, Availability evidence, bool blocked, bool dryRun,
        CancellationToken cancellation)
    {
        if (dryRun)
            return blocked ? "block" : "unblock";

        var latest = await api.Read(row.Id, cancellation);
        if (!MetadataPlan.SameDeployment(row, latest) || latest.Blocked != !blocked
            || !blocked && evidence.BlockVersion != AuditVersion(latest.Info))
        {
            state.SetAvailability(row.Id, owner, evidence with { Review = true, BlockVersion = null });
            throw new ConfigurationError("The deployment or its block audit changed before the routing update. Review it in LiteLLM.");
        }

        state.SetAvailability(row.Id, owner, evidence with { PendingBlock = blocked });
        state.Save();
        JsonElement response;
        try
        {
            response = await api.SetBlocked(row.Id, blocked, cancellation);
        }
        catch (ApiError error) when (!error.MayHaveCommitted)
        {
            state.SetAvailability(row.Id, owner, evidence);
            state.Save();
            throw;
        }

        var verified = await api.Read(row.Id, cancellation);
        if (Deployment.Text(response, "model_id") != row.Id || Deployment.Boolean(response, "blocked") != blocked
            || verified.Blocked != blocked || !MetadataPlan.SameDeployment(latest, verified, compareBlocked: false))
            throw new ConfigurationError("LiteLLM did not verify the block status change. Operator review is required.");

        string? version = AuditVersion(response);
        if (version != AuditVersion(verified.Info) || version == AuditVersion(latest.Info))
            version = null;

        state.SetAvailability(row.Id, owner, evidence with
        {
            PendingBlock = null,
            BlockedByApp = blocked,
            BlockVersion = blocked ? version : null,
            Review = false,
            Confirmations = 0
        });
        state.Save();
        return blocked ? "blocked" : "unblocked";
    }

    private bool IsListed(string model, CatalogSnapshot catalog)
    {
        string prefix = provider.LiteLlm.Adapter + "/";
        return catalog.ObservedIds.Contains(model) || model.StartsWith(prefix, StringComparison.Ordinal)
            && catalog.ObservedIds.Contains(model[prefix.Length..]);
    }

    private static string? AuditVersion(JsonElement info)
    {
        string? actor = Deployment.Text(info, "updated_by");
        return !string.IsNullOrWhiteSpace(actor) && DateTimeOffset.TryParse(Deployment.Text(info, "updated_at"),
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var updated)
            ? StateStore.Hash(new[] { actor, updated.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) }) : null;
    }

    private void Warn(string message) => warning($"{provider.Id}: {message}");
}
