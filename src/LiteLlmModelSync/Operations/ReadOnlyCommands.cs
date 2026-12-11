using System.CommandLine;
using System.Text.Json;

namespace LiteLlmModelSync;

internal static class ReadOnlyCommands
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { WriteIndented = true };
    private sealed record Check(string Operation, string Status, string Detail);

    public static void Add(RootCommand root, Command providers, Func<ParseResult, Settings> loadSettings,
        Func<Settings, ProviderFiles> loadProviders, Func<string, string?> environment, TextWriter output, TextWriter error,
        HttpMessageHandler? handler)
    {
        var json = new Option<bool>("--json") { Description = "Write the result as JSON." };
        var provider = new Argument<string>("provider") { Description = "Exact provider ID." };
        var search = new Option<string?>("--search") { Description = "Filter by upstream ID or generated alias, ignoring case." };

        (ProviderDefinition Definition, Settings Settings) Resolve(ParseResult result)
        {
            Settings settings = loadSettings(result);
            var loaded = loadProviders(settings);
            if (!loaded.Providers.TryGetValue(result.GetValue(provider)!, out var manifest) || !manifest.Definition.Enabled)
                throw new ConfigurationError("The provider has no enabled valid definition.");
            return (manifest.Definition, settings);
        }

        var list = new Command("list", "List eligible models from a provider's upstream catalog.");
        list.Arguments.Add(provider);
        list.Options.Add(search);
        list.Options.Add(json);
        list.SetAction(async (result, cancellation) =>
        {
            var (definition, settings) = Resolve(result);
            using var http = ModelApi.OpenClient(handler);
            var catalog = await new ModelApi(http, settings, environment).Catalog(definition, cancellation);
            string? filter = result.GetValue(search);
            var matches = catalog.Models.Where(model => filter is null || model.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || model.Alias.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (result.GetValue(json))
                output.WriteLine(JsonSerializer.Serialize(matches.Select(model => new
                {
                    model.Id,
                    model.Alias,
                    model.AdvertisedContext,
                    model.ModelInfo,
                    model.Pricing
                }), Json));
            else
                foreach (var model in matches)
                    output.WriteLine(model.Id);
            foreach (var note in matches.SelectMany(model => model.Warnings).Distinct(StringComparer.Ordinal))
                error.WriteLine($"{definition.Id}: {note}");
            return 0;
        });
        root.Subcommands.Add(list);

        var test = new Command("test", "Fetch and validate a provider catalog without contacting LiteLLM.");
        test.Arguments.Add(provider);
        test.SetAction(async (result, cancellation) =>
        {
            var (definition, settings) = Resolve(result);
            using var http = ModelApi.OpenClient(handler);
            var catalog = await new ModelApi(http, settings, environment).Catalog(definition, cancellation);
            output.WriteLine($"{definition.Id} returned {catalog.ObservedIds.Count} upstream records and {catalog.Models.Count} eligible models.");
            if (catalog.HasCompleteEnvelope)
                output.WriteLine("The catalog count and end-of-list marker match the response.");
            else
                output.WriteLine("This response did not establish catalog completeness.");
            foreach (var note in catalog.Models.SelectMany(model => model.Warnings).Distinct(StringComparer.Ordinal))
                error.WriteLine($"{definition.Id}: {note}");
            return 0;
        });
        providers.Subcommands.Add(test);

        var status = new Command("status", "Show the local ownership and recovery state for the configured gateway.");
        status.Options.Add(json);
        status.SetAction(result =>
        {
            var state = new StateStore(loadSettings(result), TimeProvider.System).Load(null, error.WriteLine);
            if (!result.GetValue(json))
                output.WriteLine("Local synchronization state");
            output.WriteLine(JsonSerializer.Serialize(state.Status(), Json));
        });
        root.Subcommands.Add(status);

        var doctor = new Command("doctor", "Check gateway and named credential reads. Report write permissions as untested.");
        doctor.Options.Add(json);
        doctor.SetAction(async (result, cancellation) =>
        {
            var settings = loadSettings(result);
            var definitions = loadProviders(settings);
            using var http = ModelApi.OpenClient(handler);
            var api = new ModelApi(http, settings, environment);
            var checks = new List<Check>();
            async Task Probe(string name, Func<Task<string>> action)
            {
                try
                {
                    checks.Add(new(name, "verified", await action()));
                }
                catch (Exception problem) when (problem is ApiError or ConfigurationError)
                {
                    checks.Add(new(name, "failed", problem.Message));
                }
            }

            IReadOnlyList<Deployment> rows = [];
            await Probe("Deployment inventory", async () =>
            {
                rows = await api.Inventory(cancellation);
                return $"Received {rows.Count} deployments visible to this key.";
            });
            var example = rows.FirstOrDefault(row => row.CanWrite) ?? rows.FirstOrDefault();
            if (example is null)
                checks.Add(new("Targeted deployment read", "untested", "No visible deployment was available for the check."));
            else
                await Probe("Targeted deployment read", async () =>
                {
                    await api.Read(example.Id, cancellation);
                    return "LiteLLM returned the requested deployment ID.";
                });

            foreach (var definition in definitions.Providers.Values.Select(x => x.Definition).Where(d => d.Enabled))
                await Probe($"{definition.Id} named credential read", async () =>
                {
                    await api.VerifyCredential(definition.LiteLlm.CredentialName ?? definition.Id, cancellation);
                    return "The configured credential name was found.";
                });

            checks.Add(new("Deployment create", "untested", "Requires an authorized mutation."));
            checks.Add(new("Metadata PATCH", "untested", "Requires an authorized deployment-specific mutation."));
            checks.Add(new("Block and unblock", "untested", "Requires an authorized deployment-specific mutation."));

            if (result.GetValue(json))
                output.WriteLine(JsonSerializer.Serialize(checks, Json));
            else
                foreach (var check in checks)
                    output.WriteLine($"{check.Status} — {check.Operation}. {check.Detail}");
            return checks.Any(check => check.Status == "failed") || definitions.Errors.Count > 0 ? 1 : 0;
        });
        root.Subcommands.Add(doctor);
    }
}
