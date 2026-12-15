using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LiteLlmModelSync;

internal static class Program
{
    public static int Main(string[] args) => Run(args, Console.Out, Console.Error, Environment.CurrentDirectory, Environment.GetEnvironmentVariable);

    internal static int Run(string[] args, TextWriter output, TextWriter error, string cwd, Func<string, string?> environment,
        HttpMessageHandler? handler = null)
    {
        var root = new RootCommand("Inspect, register and reconcile LiteLLM model metadata.");
        var config = new Option<string?>("--config") { Description = "TOML settings file. Defaults to settings.toml in the working directory when present.", Recursive = true };
        root.Options.Add(config);

        ProviderFiles LoadProviders(Settings settings)
        {
            var snapshot = ProviderFiles.Load(settings.Get<string>("storage.providers_path"), settings);
            foreach (string problem in snapshot.Errors)
                error.WriteLine(problem);
            return snapshot;
        }
        Settings LoadSettings(ParseResult result) => Settings.Load(result.GetValue(config), cwd, environment);
        ProviderFiles Load(ParseResult result) => LoadProviders(LoadSettings(result));

        OperationalCommands.Add(root, LoadSettings, LoadProviders, environment, output, error, handler);

        void Add(Command parent, Command command, Func<ParseResult, int> handler)
        {
            parent.Subcommands.Add(command);
            command.SetAction(handler);
        }

        Add(root, new Command("validate", "Validate local settings and effective provider definitions."), result =>
        {
            var snapshot = Load(result);
            if (snapshot.Errors.Count != 0)
                return 1;
            output.WriteLine($"Settings and {snapshot.Providers.Count} provider definitions are valid.");
            return 0;
        });

        var providers = new Command("providers", "List and validate local provider definitions.");
        root.Subcommands.Add(providers);
        int List(ParseResult result)
        {
            var snapshot = Load(result);
            foreach (var provider in snapshot.Providers.Values)
                output.WriteLine(provider.Definition.Id);
            return snapshot.Errors.Count == 0 ? 0 : 1;
        }
        providers.SetAction(List);
        Add(providers, new Command("list", "List effective provider IDs."), List);
        foreach (string name in new[] { "show", "export" })
        {
            var command = new Command(name, "Write the effective provider definition as unresolved JSON.");
            var id = new Argument<string>("provider") { Description = "Exact provider ID." };
            command.Arguments.Add(id);
            Add(providers, command, result =>
            {
                var snapshot = Load(result);
                if (!snapshot.Providers.TryGetValue(result.GetValue(id)!, out var manifest))
                    throw new ConfigurationError("The requested provider has no valid definition.");
                output.Write(manifest.Unresolved);
                return 0;
            });
        }
        var fileOption = new Argument<string>("file") { Description = "Provider JSON or JSONC file." };
        var validate = new Command("validate", "Validate one provider definition without resolving secrets.");
        validate.Arguments.Add(fileOption);
        Add(providers, validate, result =>
        {
            string file = Path.GetFullPath(result.GetValue(fileOption)!, cwd);
            ProviderManifest.Parse(File.ReadAllText(file));
            output.WriteLine("Provider definition is valid.");
            return 0;
        });
        Add(providers, new Command("schema", "Write the generated Draft 2020-12 provider schema."),
            _ => { output.Write(ProviderSchema.Generate()); return 0; });
        Add(providers, new Command("example", "Write a generic provider definition."),
            _ => { output.Write(ProviderExample()); return 0; });

        ReadOnlyCommands.Add(root, providers, LoadSettings, LoadProviders, environment, output, error, handler);

        var settingsCommand = new Command("config", "Generate configuration examples.");
        root.Subcommands.Add(settingsCommand);
        Add(settingsCommand, new Command("example", "Write commented TOML defaults with unresolved environment references."),
            _ => { output.Write(Settings.Example()); return 0; });

        var help = new Command("help", "Show help for all implemented commands.");
        var all = new Option<bool>("--all") { Description = "Include nested commands." };
        help.Options.Add(all);
        Add(root, help, result =>
        {
            if (result.GetValue(all))
                output.Write(AllHelp(root));
            else
                return InvokeHelp(root, [], output);
            return 0;
        });

        var docs = new Command("docs", "Generate or verify the source-derived documentation.");
        root.Subcommands.Add(docs);
        foreach (string name in new[] { "generate", "check" })
        {
            var command = new Command(name, name == "generate" ? "Write documentation, examples and schema." : "Check documentation, examples and schema for staleness.");
            var destination = new Option<string>("--output") { DefaultValueFactory = _ => ".", Description = "Repository root. Defaults to the working directory." };
            command.Options.Add(destination);
            Add(docs, command, result => Documentation(root, name == "check",
                Path.GetFullPath(result.GetValue(destination)!, cwd), output, error));
        }

        try
        {
            var parsed = root.Parse(args);
            if (parsed.Errors.Count != 0)
            {
                error.WriteLine("Invalid command or arguments. Use --help or help --all.");
                return 1;
            }
            return parsed.InvokeAsync(new InvocationConfiguration { Output = output, Error = error, EnableDefaultExceptionHandler = false })
                .GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("Operation cancelled.");
            return 130;
        }
        catch (ApiError problem)
        {
            error.WriteLine(problem.Message);
            return 1;
        }
        catch (ConfigurationError problem)
        {
            error.WriteLine(problem.Message);
            return 1;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error.WriteLine("Could not access the requested local file or directory.");
            return 1;
        }
    }

    private static int InvokeHelp(RootCommand root, string[] path, TextWriter output) =>
        root.Parse([.. path, "--help"]).Invoke(new InvocationConfiguration { Output = output, Error = output });

    private static string AllHelp(RootCommand root)
    {
        using var output = new StringWriter { NewLine = "\n" };
        void Walk(Command command, string[] path)
        {
            if (path.Length > 0)
                output.WriteLine($"litellm-model-sync {string.Join(' ', path)}");
            InvokeHelp(root, path, output);
            foreach (Command child in command.Subcommands)
                Walk(child, [.. path, child.Name]);
        }

        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            Walk(root, []);
            return output.ToString();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static int Documentation(RootCommand root, bool check, string directory, TextWriter output, TextWriter error)
    {
        var files = new Dictionary<string, string>
        {
            ["docs/CLI.md"] = CliReference(root),
            ["docs/CONFIGURATION.md"] = "# Configuration\n\nGenerated by litellm-model-sync.\n\n```toml\n" + Settings.Example() + "```\n",
            ["docs/PROVIDER-DEFINITIONS.md"] = ProviderReference(),
            ["schemas/provider.schema.json"] = ProviderSchema.Generate(),
            ["examples/settings.toml"] = Settings.Example(),
            ["examples/providers/template.json"] = ProviderExample()
        };
        foreach (var (id, manifest) in ProviderFiles.BuiltIns())
            files[$"examples/providers/{id}.json"] = manifest.Unresolved;

        bool stale = false;
        foreach (var (relative, contents) in files)
        {
            string file = Path.Combine(directory, relative);
            string normalized = contents.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (check)
            {
                if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(normalized)))
                    continue;
                error.WriteLine($"Missing or stale generated file {relative}.");
                stale = true;
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, normalized);
            }
        }
        if (!stale)
            output.WriteLine(check ? "Generated files are current." : "Generated documentation, examples and schema.");
        return stale ? 1 : 0;
    }

    private static string CliReference(RootCommand root)
    {
        var text = new StringBuilder("# Command reference\n\nGenerated by litellm-model-sync.\n");
        void Walk(Command command, string name)
        {
            text.Append($"\n## `{name}`\n\n{command.Description}\n");
            if (command.Arguments.Count + command.Options.Count > 0)
                text.Append('\n');
            foreach (Argument argument in command.Arguments)
                text.Append($"- `<{argument.Name}>` ({argument.ValueType.Name}) — {argument.Description}\n");
            foreach (Option option in command.Options)
            {
                string names = string.Join(", ", new[] { option.Name }.Concat(option.Aliases).Select(n => $"`{n}`"));
                text.Append($"- {names} ({option.ValueType.Name}) — {option.Description}\n");
            }
            foreach (var child in command.Subcommands)
                Walk(child, $"{name} {child.Name}");
        }

        Walk(root, "litellm-model-sync");
        return text.ToString();
    }

    private static string ProviderExample() => ProviderManifest.Parse("""
        {
          "schemaVersion": 1,
          "id": "example",
          "displayName": "Example",
          "enabled": true,
          "catalog": {
            "url": "https://example.com/v1/models",
            "method": "GET",
            "modelsPath": "$.data",
            "modelIdPath": "$.id",
            "authentication": { "type": "none" }
          },
          "litellm": {
            "adapter": "custom_openai",
            "apiBase": "https://example.com/v1",
            "modelTemplate": "{modelId}"
          },
          "naming": { "strategy": "organization-deduplicate" },
          "sync": { "enabled": true },
          "metadata": {
            "mode": { "constant": "chat" },
            "max_input_tokens": { "path": "$.context_length" },
            "supports_vision": { "path": "$.input_modalities", "contains": "image", "exhaustive": true }
          }
        }
        """).Unresolved;

    private static string ProviderReference() => """
        # Provider definitions

        Generated by litellm-model-sync. The exported JSON examples are unresolved.

        Version 1 accepts JSON or JSONC with comments and trailing commas. External definitions replace embedded definitions by ID. Duplicate external IDs disable that provider for the operation. An unidentified invalid file invalidates the snapshot.

        Paths support `$`, dot properties with ASCII identifier names including hyphens, and zero-based indices such as `$.data[0].id`. Wildcards, filters, recursive descent and quoted keys are unsupported. The catalog selects records and their exact IDs, with an optional eligibility array and required member. Diagnostics can read an expiry string or flag conditional pricing. An eligibility filter does not prove a catalog response was complete. `catalog.completeness` declares a verified, full listing. It requires an unfiltered GET with no query or custom headers and declares `totalCountPath` and `nextPagePath`. The raw unique ID count must equal the stated total and the next-page value must be explicitly null. Partial HTTP responses and responses with a positive cache age cannot drive blocking. Request headers and JSON body string values can use `PUBLIC_` environment variables. Headers are checked after expansion. Use the authentication declaration for secrets. Optional detail URLs must have one `{modelId}` token in their path on the catalog origin. Catalog and detail declarations do not make HTTP requests during validation.

        `matching.alternateIdPaths` selects scalar alternate IDs. `matching.aliasIdsPath` selects an upstream array of aliases for the exact catalog ID. Exact IDs take precedence, and an ambiguous alternate match is an error. An existing deployment that uses an upstream alias can be synchronized without changing its routing. Use the exact catalog ID when adding a model. If an existing deployment already uses an upstream alias for that model, use sync with its deployment ID.

        `litellm.modelTemplate` accepts `<adapter>/{modelId}` or `{modelId}`. The bare template stores the exact upstream ID as the LiteLLM model name and sets `litellm_params.custom_llm_provider` to the configured adapter. Both forms are recognized for existing deployments.

        Map `display_name` to a catalog title when one is available. The value must be a nonblank string without control characters. The sidecar trims surrounding whitespace and removes a colon-separated publisher prefix when the title repeats that publisher, such as `DeepSeek: DeepSeek V4.1 Flash`. It writes the label to `model_info.display_name` for exact catalog matches and preserves manually set or cleared labels, including during forced sync. The public alias remains the routing identifier.

        For an OpenAI-compatible provider without a dedicated LiteLLM adapter, use `custom_openai` with the bare template. The provider ID is the public alias prefix and the default named credential. Setting `litellm.credentialName` selects a different credential without changing the public alias prefix.

        Choose exactly one source per mapping. `{"path":"$.limit"}` reads one value, `{"constant":"chat"}` supplies a value, and `{"coalesce":["$.limits.output","$.max_output"]}` selects the first non-null value, including zero or false.

        Next, an optional predicate produces a boolean. `{"path":"$.modalities","contains":"image","exhaustive":true}` returns false for a present list without the item. Without `exhaustive`, a non-match is unknown. `{"path":"$.pricing.cache_read","exists":true}` treats any non-null value as present. `{"path":"$.mode","equals":"vision"}` compares JSON scalar values. A missing or null input is unknown.

        Without a predicate, `{"path":"$.thinking","enumMap":{"on":true,"off":false}}` maps exact scalar keys. An unrecognized key stays unknown. The field's type is inferred and may also be specified explicitly. Numeric strings and boolean strings can be converted. Numeric fields apply multiply then divide before checking the final range, for example `{"path":"$.price_per_million","divide":1000000}`. A supplied `default` applies to a missing input or unknown contains result and is validated as a final value. Malformed source values get field warnings. Unknown effort tokens do not become supported efforts.

        The daily off-peak mapping reads a source block, its array of windows, hour paths relative to each window, and rate paths relative to the block. Input and output rates are required. Cache rates are optional. For example `{"path":"$.off_peak","type":"daily-off-peak","windowsPath":"$.windows","startHourPath":"$.start","endHourPath":"$.end","rates":{"input_cost_per_token":"$.prompt","output_cost_per_token":"$.completion"}}`. An end hour of 24 becomes midnight. Use 0 to 24 for a full day.

        Use `{"type":"none"}` for public catalogs. For a bearer key use `{"type":"bearer","source":"environment","value":"${CATALOG_KEY}"}`. For API-key authentication also supply a custom `header`. Validation and export leave references unresolved. LiteLLM 1.112.2 masks named provider credential values, which limits catalog authentication with that source.

        | Metadata field | Mapping result |
        | --- | --- |
        """ + "\n" + string.Concat(Metadata.Fields.Select(f => $"| `{f.Key}` | `{f.Value}` |\n"));
}
