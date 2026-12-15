using System.Text.Json;

namespace LiteLlmModelSync;

internal sealed record MetadataPlan(Dictionary<string, object> Info, Dictionary<string, object> Prices, IReadOnlyList<string> Notes)
{
    public Dictionary<string, object> Adopt { get; } = new(StringComparer.Ordinal);
    public bool HasChanges => Info.Count > 0 || Prices.Count > 0;

    public static MetadataPlan Build(CatalogModel model, Deployment? deployment, bool force, bool exact, Ownership? ownership = null)
    {
        Dictionary<string, object> info = new(StringComparer.Ordinal);
        Dictionary<string, object> prices = new(StringComparer.Ordinal);
        var notes = model.Warnings.ToList();
        var plan = new MetadataPlan(info, prices, notes);

        bool CanForce(string field) => force && field != Metadata.DisplayNameField;

        bool CanWrite(string field, JsonElement current) => CanForce(field) || ownership?.Overrides.Contains(field) != true
            && (!Metadata.Present(current) || ownership?.Written.ContainsKey(field) == true);

        void PlanField(Dictionary<string, object> changes, string field, JsonElement current, JsonElement explicitValue, object value)
        {
            if (!CanWrite(field, current))
                return;
            // A forced restoration can re-establish an explicitly cleared price even when discovery still mirrors the same rate.
            if (CanForce(field) && ownership?.Overrides.Contains(field) == true && !Metadata.Present(explicitValue))
                current = explicitValue;
            var desired = JsonSerializer.SerializeToElement(value);
            if (!Equal(current, desired, field))
                changes.Add(field, value);
            else if (CanForce(field) && ownership?.Written.ContainsKey(field) != true && Equal(explicitValue, desired, field))
                plan.Adopt[field] = value;
        }
        if (!exact)
            notes.Add("A fallback catalog match cannot establish the deployment's prices.");
        if (model.Expiry is { } expiry && DateOnly.TryParseExact(expiry, "yyyy-MM-dd", out var date))
            notes.Add($"The catalog advertises an expiry date of {date:yyyy-MM-dd}.");
        if (!model.ModelInfo.ContainsKey("max_input_tokens") || !model.ModelInfo.ContainsKey("max_output_tokens"))
            notes.Add("The catalog did not map both token limits.");

        bool priceEligible = exact && !model.ConditionalPricing;
        if (deployment is not null && Value(deployment.Info, "pricing_overrides").ValueKind == JsonValueKind.Array
            && Value(deployment.Info, "pricing_overrides").EnumerateArray()
                .Any(field => field.ValueKind != JsonValueKind.String || !Metadata.BasePricing.Contains(field.GetString())))
        {
            priceEligible = false;
            notes.Add("Existing pricing outside the supported base fields was preserved.");
        }

        if (priceEligible)
            foreach (var (field, value) in model.Pricing)
                PlanField(prices, field, deployment is null ? default : CurrentPrice(deployment, field),
                    deployment is null ? default : Value(deployment.Parameters, field), value);

        // Treat a schedule as a whole and avoid pairing it with unrelated manual base rates.
        bool compatibleBase = Metadata.BasePricing.All(field =>
        {
            if (deployment is null)
                return true;
            JsonElement current = CurrentPrice(deployment, field);
            return !Metadata.Present(current) || prices.ContainsKey(field)
                || model.Pricing.TryGetValue(field, out object? desired) && Equal(current, JsonSerializer.SerializeToElement(desired), field);
        });
        if (deployment is not null && Metadata.Present(Value(deployment.Info, "off_peak_pricing"))
            && (!model.ModelInfo.TryGetValue("off_peak_pricing", out var schedule)
                || !Equal(Value(deployment.Info, "off_peak_pricing"), JsonSerializer.SerializeToElement(schedule), "off_peak_pricing"))
            && (!CanWrite("off_peak_pricing", Value(deployment.Info, "off_peak_pricing"))
                || !compatibleBase || !priceEligible || schedule is null))
        {
            if (prices.Count > 0)
                notes.Add("Base prices were preserved because the existing off-peak schedule is managed separately.");
            prices.Clear();
            foreach (string field in Metadata.BasePricing)
                plan.Adopt.Remove(field);
        }

        foreach (var (field, value) in model.ModelInfo)
        {
            if (field == Metadata.DisplayNameField && !exact)
                continue;
            if (field == "off_peak_pricing" && (!priceEligible || !compatibleBase))
            {
                notes.Add("The advertised off-peak schedule was left unapplied.");
                continue;
            }
            var current = deployment is null ? default : Value(deployment.Info, field);
            PlanField(info, field, current, current, value);
        }

        return plan;
    }

    public object PatchPayload(string id)
    {
        var payload = new Dictionary<string, object>();
        if (Info.Count > 0)
            payload["model_info"] = new Dictionary<string, object>(Info, StringComparer.Ordinal) { ["id"] = id };
        if (Prices.Count > 0)
            payload["litellm_params"] = Prices;
        return payload;
    }

    public bool Applied(Deployment row) =>
        Info.All(x => Equal(Value(row.Info, x.Key), JsonSerializer.SerializeToElement(x.Value), x.Key))
        && Prices.All(x => Equal(Value(row.Parameters, x.Key), JsonSerializer.SerializeToElement(x.Value), x.Key));

    public bool UnchangedSincePlanning(Deployment before, Deployment current) =>
        SameDeployment(before, current)
        && Info.Keys.All(field => Equal(Value(before.Info, field), Value(current.Info, field), field))
        && Equal(Value(before.Info, "pricing_overrides"), Value(current.Info, "pricing_overrides"), "pricing_overrides")
        && Prices.Keys.All(field => Equal(CurrentPrice(before, field), CurrentPrice(current, field), field)
            && Equal(Value(before.Parameters, field), Value(current.Parameters, field), field));

    public static bool SameDeployment(Deployment before, Deployment current, bool compareBlocked = true) =>
        before.Id == current.Id && before.Alias == current.Alias && before.CanWrite == current.CanWrite
        && SameParameters(before.Parameters, current.Parameters)
        && new[] { Deployment.AssociationKey, "team_id", "team_public_model_name", "member_auto_router", "blocked",
            "access_groups", "access_via_team_ids", "direct_access", "model_access_group" }
            .All(field => (!compareBlocked && field == "blocked") || Equal(Value(before.Info, field), Value(current.Info, field), field));

    private static bool SameParameters(JsonElement left, JsonElement right)
    {
        var a = left.EnumerateObject().Where(p => !Metadata.BasePricing.Contains(p.Name)).ToArray();
        var b = right.EnumerateObject().Where(p => !Metadata.BasePricing.Contains(p.Name)).ToArray();
        return a.Length == b.Length && a.All(p => Equal(p.Value, Value(right, p.Name), p.Name));
    }

    public static JsonElement CurrentPrice(Deployment row, string field)
    {
        var value = Value(row.Parameters, field);
        return Metadata.Present(value) ? value : Value(row.Info, field);
    }

    private static JsonElement Value(JsonElement data, string key) => Deployment.Value(data, key);

    public static bool Equal(JsonElement a, JsonElement b, string field)
    {
        if (!Metadata.Present(a) || !Metadata.Present(b))
            return !Metadata.Present(a) && !Metadata.Present(b);
        if (field == "reasoning_effort_levels" && a.ValueKind == JsonValueKind.Array && b.ValueKind == JsonValueKind.Array)
        {
            try { return Metadata.Strings(a).ToHashSet(StringComparer.Ordinal).SetEquals(Metadata.Strings(b)); }
            catch (FormatException) { return false; }
        }
        return JsonElement.DeepEquals(a, b);
    }
}
