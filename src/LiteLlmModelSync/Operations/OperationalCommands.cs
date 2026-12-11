using System.CommandLine;
using System.Text.Json;

namespace LiteLlmModelSync;

internal static class OperationalCommands
{
    private static readonly JsonSerializerOptions OutputJson = new(JsonSerializerOptions.Web) { WriteIndented = true };

    public static void Add(RootCommand root, Func<ParseResult, Settings> loadSettings, Func<Settings, ProviderFiles> loadProviders,
        Func<string, string?> environment, TextWriter output, TextWriter error, HttpMessageHandler? handler)
    {
        var provider = new Argument<string>("provider") { Description = "Exact provider ID." };
        var model = new Argument<string>("model") { Description = "Exact upstream model ID." };
        var id = new Option<string?>("--deployment-id") { Description = "Select one exact LiteLLM deployment ID." };
        var json = new Option<bool>("--json") { Description = "Write the result as JSON." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Plan changes without mutating LiteLLM or local state." };
        var alias = new Option<string?>("--alias") { Description = "Exact public alias for a new deployment." };
        var force = new Option<bool>("--force") { Description = "Replace mapped values that are available from the catalog." };

        async Task<int> Run(ParseResult context, bool mutate, CancellationToken cancellation, Func<Reconciler, Task<int>> action)
        {
            var settings = loadSettings(context);
            var definitions = loadProviders(settings);
            var store = new StateStore(settings, TimeProvider.System);
            using var lease = mutate ? await store.Acquire(wait: true, cancellation) : null;
            if (mutate && lease is null)
                throw new ConfigurationError("The local state lock is busy or inaccessible. No changes were made.");
            var state = store.Load(lease, error.WriteLine);
            using var http = ModelApi.OpenClient(handler);
            var api = new ModelApi(http, settings, environment);
            try
            {
                return await action(new Reconciler(api, definitions, settings, error.WriteLine, state));
            }
            finally
            {
                state.Save();
            }
        }

        async Task<int> RunWorker(ParseResult context, CancellationToken cancellation) =>
            await WorkerService.Run(loadSettings(context), environment, handler, cancellation);

        var run = new Command("run", "Watch LiteLLM deployments and reconcile model metadata.");
        run.SetAction(RunWorker);
        root.Subcommands.Add(run);
        root.SetAction(RunWorker);

        var inspect = new Command("inspect", "Compare upstream metadata with a LiteLLM deployment or preview an unregistered model.");
        inspect.Arguments.Add(provider);
        var inspectModel = new Argument<string>("model") { Description = "Exact upstream ID or public alias." };
        inspect.Arguments.Add(inspectModel);
        inspect.Options.Add(id);
        inspect.Options.Add(json);
        inspect.SetAction((context, cancellation) => Run(context, false, cancellation, async operations =>
        {
            var report = await operations.Inspect(context.GetValue(provider)!, context.GetValue(inspectModel)!,
                context.GetValue(id), cancellation);
            Write(report, context.GetValue(json), output, error, detailed: true);
            return 0;
        }));
        root.Subcommands.Add(inspect);

        var add = new Command("add", "Register one upstream model or reconcile its existing equivalent deployment.");
        add.Arguments.Add(provider);
        add.Arguments.Add(model);
        add.Options.Add(alias);
        add.Options.Add(dryRun);
        add.Options.Add(json);
        add.SetAction((context, cancellation) => Run(context, !context.GetValue(dryRun), cancellation, async operations =>
        {
            var report = await operations.Add(context.GetValue(provider)!, context.GetValue(model)!, context.GetValue(alias),
                context.GetValue(dryRun), cancellation);
            Write(report, context.GetValue(json), output, error, detailed: false);
            return 0;
        }));
        root.Subcommands.Add(add);

        var syncProvider = new Argument<string?>("provider")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Exact provider ID. Defaults to all associated providers."
        };
        var syncModel = new Argument<string?>("model")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Exact upstream ID or public alias within the provider."
        };
        var sync = new Command("sync", "Refresh upstream catalogs and reconcile matching LiteLLM deployments.");
        sync.Arguments.Add(syncProvider);
        sync.Arguments.Add(syncModel);
        sync.Options.Add(id);
        sync.Options.Add(dryRun);
        sync.Options.Add(force);
        sync.Options.Add(json);
        sync.SetAction((context, cancellation) => Run(context, !context.GetValue(dryRun), cancellation, async operations =>
        {
            var result = await operations.Sync(context.GetValue(syncProvider), context.GetValue(syncModel), context.GetValue(id),
                context.GetValue(dryRun), context.GetValue(force), cancellation);
            if (context.GetValue(json))
            {
                foreach (var report in result.Reports)
                    WriteNotes(report, error);
                output.WriteLine(JsonSerializer.Serialize(result.Reports, OutputJson));
            }
            else
            {
                foreach (var report in result.Reports)
                    Write(report, false, output, error, detailed: false);
                output.WriteLine($"Processed {result.Reports.Count} deployments.");
            }
            return result.Failed ? 1 : 0;
        }));
        root.Subcommands.Add(sync);
    }

    private static void WriteNotes(ReconciliationReport report, TextWriter error)
    {
        foreach (string note in report.Notes)
            error.WriteLine($"{report.Provider}: {note}");
    }

    private static void Write(ReconciliationReport report, bool json, TextWriter output, TextWriter error, bool detailed)
    {
        WriteNotes(report, error);
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(report, OutputJson));
            return;
        }
        output.WriteLine($"{(report.DryRun ? "Dry run " : "")}{report.Action} {report.Alias} ({report.Provider} {report.Model})");
        if (detailed)
        {
            output.WriteLine("Mapped upstream metadata");
            output.WriteLine(JsonSerializer.Serialize(report.Mapped, OutputJson));
            if (report.Current is not null)
            {
                output.WriteLine("Current deployment metadata");
                output.WriteLine(JsonSerializer.Serialize(report.Current, OutputJson));
            }
        }
        if (report.Changes.ModelInfo.Count + report.Changes.Pricing.Count > 0)
        {
            output.WriteLine(report.Changes.Pricing.Count > 0 ? "Changes, including rates used for gateway accounting" : "Metadata changes");
            output.WriteLine(JsonSerializer.Serialize(report.Changes, OutputJson));
        }
    }
}
