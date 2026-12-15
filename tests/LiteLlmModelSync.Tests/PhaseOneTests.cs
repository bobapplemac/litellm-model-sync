using System.Text.Json;
using System.Text.Json.Nodes;
using LiteLlmModelSync;

namespace LiteLlmModelSync.Tests;

public sealed class PhaseOneTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("lms-tests-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private static ProviderDefinition Definition(string id) => ProviderFiles.BuiltIns()[id].Definition;

    private static CatalogSnapshot CatalogFixture(string id)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", id + "-models.json")));
        return Catalog.Normalize(Definition(id), doc.RootElement);
    }

    [Fact]
    public void OpenRouterFixtureKeepsExactIdsAndRejectsAmbiguousCanonicalMatches()
    {
        var snapshot = CatalogFixture("openrouter");
        var provider = Definition("openrouter");
        const string name = "deepseek/deepseek-v4.1-flash-1017";
        Assert.Equal(5, snapshot.ObservedIds.Count);
        Assert.Equal(4, snapshot.Models.Count);
        var model = Assert.IsType<CatalogModel>(snapshot.Match(provider, "openrouter/" + name));
        Assert.Equal(name, model.Id);
        Assert.Equal(name, snapshot.Match(provider, name + ":floor")!.Id);
        Assert.Null(snapshot.Match(provider, name + ":batch"));
        Assert.Equal(name + ":tee", snapshot.Match(provider, name + ":tee")!.Id);
        Assert.Throws<ConfigurationError>(() => snapshot.Match(provider, "deepseek/deepseek-v4.1-flash-20261017"));
        Assert.Equal("openrouter/deepseek-v4.1-flash-1017", model.Alias);
        Assert.Equal(1_048_576, model.AdvertisedContext);
        Assert.Equal(384_000, model.ModelInfo["max_tokens"]);
        Assert.Equal(384_000, model.ModelInfo["max_output_tokens"]);
        Assert.Equal(new[] { "max", "high", "low", "none" }, model.ModelInfo["reasoning_effort_levels"]);
        Assert.Equal(false, model.ModelInfo["thinking_always_on"]);
        Assert.Equal(true, model.ModelInfo["thinking_on_by_default"]);
        Assert.Equal(0.00000002m, model.Pricing["input_cost_per_token"]);
        Assert.False(model.ModelInfo.ContainsKey("input_cost_per_token"));
        Assert.Equal(0.00000178125m, snapshot.Match(provider, "qwen/qwen4-max")!.Pricing["cache_creation_input_token_cost"]);
        Assert.False(snapshot.Match(provider, "qwen/qwen3.8-flash")!.ModelInfo.ContainsKey("reasoning_effort_levels"));
    }

    [Fact]
    public void OpenferenceFixtureKeepsContextEffortListsFreeRatesAndDailySchedules()
    {
        var snapshot = CatalogFixture("openference");
        Assert.Equal(9, snapshot.Models.Count);
        Assert.Contains("Gemini 3.1 Flash Image", snapshot.ObservedIds);
        var models = snapshot.Models.ToDictionary(m => m.Id);
        Assert.Equal(new[] { "max", "high", "medium", "low" }, models["Inkling-2-Mini-Uncensored"].ModelInfo["reasoning_effort_levels"]);
        Assert.Equal(new[] { "max", "high", "low" }, models["Qwen4-35B-A3B-Uncensored"].ModelInfo["reasoning_effort_levels"]);
        Assert.All(models.Values, m => Assert.False(m.ModelInfo.ContainsKey("default_reasoning_effort")));
        Assert.Equal(3, models.Values.Count(m => m.Expiry is not null));
        Assert.All(models.Values.Where(m => m.Expiry is not null), m =>
        {
            Assert.Equal(0m, m.Pricing["input_cost_per_token"]);
            Assert.Equal(0m, m.Pricing["output_cost_per_token"]);
            Assert.Equal(true, m.ModelInfo["supports_prompt_caching"]);
        });
        var deepSeek = Assert.IsType<Dictionary<string, object>>(models["DeepSeek-V4.1-Flash-1017"].ModelInfo["off_peak_pricing"]);
        Assert.Equal(new[] { "14:00-00:00" }, deepSeek["hours_utc"]);
        Assert.Equal(0.0000006m, deepSeek["output_cost_per_token"]);
        var llama = models["Llama 4 Scout"];
        Assert.Equal("custom_openai/Llama 4 Scout", llama.InferenceModel);
        Assert.Equal("openference/llama-4-scout", llama.Alias);
        Assert.False(llama.ModelInfo.ContainsKey("max_output_tokens"));
        Assert.False(llama.ModelInfo.ContainsKey("supports_prompt_caching"));
        var llamaSchedule = Assert.IsType<Dictionary<string, object>>(llama.ModelInfo["off_peak_pricing"]);
        Assert.Equal(new[] { "00:00-00:00" }, llamaSchedule["hours_utc"]);
        Assert.False(llamaSchedule.ContainsKey("cache_read_input_token_cost"));
        Assert.Equal(false, models["DeepSeek-V4-Pro-0813"].ModelInfo["supports_vision"]);
    }

    [Theory]
    [InlineData("openrouter", "amazon/ergo-1.0:floor", "openrouter/amazon-ergo-1.0:floor")]
    [InlineData("openrouter", "qwen/qwen4-max", "openrouter/qwen4-max")]
    [InlineData("openrouter", "z-ai/glm-5.4", "openrouter/z-ai-glm-5.4")]
    [InlineData("openference", "Qwen3.8 27b", "openference/qwen3.8-27b")]
    [InlineData("aimlapi", "aimlapi/deepseek-v4.1-flash-1214-uncensored", "aimlapi/deepseek-v4.1-flash-1214-uncensored")]
    [InlineData("aimlapi", "AIMLAPI/ergo-1.0-uncensored", "aimlapi/ergo-1.0-uncensored")]
    public void AliasPreservesRevisionSuffixAndExactInferenceIdentity(string provider, string id, string expected)
        => Assert.Equal(expected, Catalog.Alias(Definition(provider), id));

    [Theory]
    [InlineData("aimlapi", "aimlapi/deepseek-v4.1-flash-1214-uncensored", "DeepSeek V4.1 Flash 1214 Uncensored")]
    [InlineData("aimlapi", "aimlapi/ergo-1.0-uncensored", "Ergo 1.0 Uncensored")]
    [InlineData("openrouter", "deepseek/deepseek-v4.1-flash-1017", "DeepSeek V4.1 Flash 1017")]
    [InlineData("openference", "DeepSeek-V4.1-Flash-1017-Free", "DeepSeek V4.1 Flash 1017 Free")]
    [InlineData("openference", "Llama 4 Scout", null)]
    [InlineData("openuncensored", "hermes-4-405b", null)]
    public void CatalogTitlesUseOnlyAdvertisedLabels(string provider, string id, string? expected)
    {
        var model = Assert.Single(CatalogFixture(provider).Models, candidate => candidate.Id == id);
        Assert.Equal(expected, model.ModelInfo.GetValueOrDefault("display_name"));
    }

    [Theory]
    [InlineData("  deepseek: DeepSeek V4.1 Flash  ", "DeepSeek V4.1 Flash")]
    [InlineData("Qwen: Qwen4 Max", "Qwen4 Max")]
    [InlineData("OpenAI: GPT-6.3 Astra", "OpenAI: GPT-6.3 Astra")]
    public void DisplayNameDropsOnlyRepeatedPublishers(string catalogTitle, string expected)
    {
        var source = JsonSerializer.SerializeToElement(new { name = catalogTitle });
        Assert.Equal(expected, Metadata.Evaluate("display_name", new(Path: "$.name"), source));
    }

    [Fact]
    public void MappingDistinguishesUnknownFromEmptyFalseAndZero()
    {
        using var doc = JsonDocument.Parse("""
            {"values":[null,0],"enabled":false,"efforts":[],"unknown":["low","invented"],"variant":"unknown"}
            """);
        var row = doc.RootElement;
        Assert.Equal(0m, Metadata.Evaluate("input_cost_per_token", new(Coalesce: ["$.values[0]", "$.values[1]"]), row));
        Assert.Equal(false, Metadata.Evaluate("supports_reasoning", new(Path: "$.enabled"), row));
        Assert.Equal(true, Metadata.Evaluate("supports_reasoning", new(Path: "$.enabled", Exists: true), row));
        Assert.Empty(Assert.IsType<string[]>(Metadata.Evaluate("reasoning_effort_levels", new(Path: "$.efforts"), row)));
        Assert.Null(Metadata.Evaluate("supports_vision", new(Path: "$.missing", Contains: "image", Exhaustive: true), row));
        Assert.Equal(false, Metadata.Evaluate("supports_vision", new(Path: "$.efforts", Contains: "image", Exhaustive: true), row));
        Assert.Null(Metadata.Evaluate("supports_vision", new(Path: "$.efforts", Contains: "image"), row));
        Assert.Null(Metadata.Evaluate("default_reasoning_effort", new(Path: "$.variant", EnumMap: new() { ["known"] = Element("\"low\"") }), row));
        Assert.Throws<FormatException>(() => Metadata.Evaluate("reasoning_effort_levels", new(Path: "$.unknown"), row));
        Assert.Equal(0.0000015m, Metadata.Evaluate("input_cost_per_token", new(Divide: 1_000_000) { Constant = Element("\"1.5\"") }, row));
        Assert.Equal(true, Metadata.Evaluate("supports_vision", new(Path: "$.values[1]") { EqualTo = Element("0.0") }, row));
        Assert.Equal(256, Metadata.Evaluate("max_output_tokens", new(Path: "$.missing") { Default = Element("256") }, row));
    }

    [Fact]
    public void CatalogRejectsDuplicateIdsAndIsolatesMalformedFields()
    {
        var provider = Definition("openference");
        var one = Element("""{"data":[{"id":"One","output_modalities":["text"],"reasoning":{"supported_efforts":["bad"]},"pricing":{"prompt":"0","completion":"invalid"}}]}""");
        var model = Assert.Single(Catalog.Normalize(provider, one).Models);
        Assert.Equal(0m, model.Pricing["input_cost_per_token"]);
        Assert.Contains("Invalid source value for reasoning_effort_levels.", model.Warnings);
        Assert.Contains("Invalid source value for output_cost_per_token.", model.Warnings);
        var duplicate = Element("""{"data":[{"id":"One","output_modalities":["text"]},{"id":"One","output_modalities":["text"]}]}""");
        Assert.Throws<ConfigurationError>(() => Catalog.Normalize(provider, duplicate));
    }

    [Theory]
    [InlineData("path", "\"$..unsupported\"")]
    [InlineData("constant", "0")]
    [InlineData("divide", "0")]
    [InlineData("unknownOperation", "true")]
    [InlineData("type", "\"string\"")]
    [InlineData("path", "null")]
    public void ProviderRejectsMalformedRules(string property, string value)
    {
        var template = Template();
        template["metadata"]!["max_input_tokens"]![property] = JsonNode.Parse(value);
        Assert.Throws<ConfigurationError>(() => ProviderManifest.Parse(template.ToJsonString()));
    }

    [Fact]
    public void ExternalFilesReplaceByIdAndInvalidOverridesNeverFallBack()
    {
        var external = Template();
        external["id"] = "openrouter";
        external["displayName"] = "Override";
        string file = Write("override.jsonc", "// override\n" + external.ToJsonString()[..^1] + ",}");
        var loaded = ProviderFiles.Load(directory);
        Assert.Empty(loaded.Errors);
        Assert.Equal("Override", loaded.Providers["openrouter"].Definition.DisplayName);
        external["id"] = "new-provider";
        Write("custom.json", external.ToJsonString());
        Assert.Equal(ProviderFiles.BuiltIns().Count + 1, ProviderFiles.Load(directory).Providers.Count);
        external["id"] = "openrouter";
        Write("duplicate.json", external.ToJsonString());
        Assert.DoesNotContain("openrouter", ProviderFiles.Load(directory).Providers.Keys);
        File.Delete(Path.Combine(directory, "duplicate.json"));
        external["schemaVersion"] = 2;
        File.WriteAllText(file, external.ToJsonString());
        Assert.DoesNotContain("openrouter", ProviderFiles.Load(directory).Providers.Keys);
        File.Delete(file);
        Assert.Equal("OpenRouter", ProviderFiles.Load(directory).Providers["openrouter"].Definition.DisplayName);
        Write("broken.json", "{broken");
        Assert.Empty(ProviderFiles.Load(directory).Providers);
        Assert.True(ProviderFiles.Load(directory).Unidentified);
    }

    [Fact]
    public void SettingsOverlayUsesFileRelativePathsAndDefersSecretResolution()
    {
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        string file = Write("nested/app.toml", """
            [storage]
            providers_path = "./providers"
            [sync]
            model_check_interval_seconds = "${INTERVAL:-90}"
            [logging]
            console = "${CONSOLE:-false}"
            """);
        var settings = Settings.Load(file, directory, _ => null);
        Assert.Equal(Path.Combine(directory, "nested", "providers"), settings.Get<string>("storage.providers_path"));
        Assert.Equal(90, settings.Get<int>("sync.model_check_interval_seconds"));
        Assert.False(settings.Get<bool>("logging.console"));
        Assert.Equal(86400, settings.Get<int>("sync.catalog_refresh_interval_seconds"));
        Assert.Equal("Environment variable LITELLM_MANAGEMENT_KEY is required.", Assert.Throws<ConfigurationError>(() => settings.ManagementKey()).Message);
        Assert.Throws<ConfigurationError>(() => Settings.Load("missing.toml", directory, _ => null));
        Write("settings.toml", "[sync]\nmissing_model_policy = 'disable'\nmissing_model_confirmations = 1");
        Assert.Throws<ConfigurationError>(() => Settings.Load(null, directory, _ => null));
    }

    [Fact]
    public void ComposeIntervalsAreDefaultsAndEffectiveProviderSettingsAreValidated()
    {
        Assert.Equal(120, Settings.Load(null, directory, name => name == "MODEL_CHECK_INTERVAL_SECONDS" ? "120" : null)
            .Get<int>("sync.model_check_interval_seconds"));
        Write("settings.toml", """
            [storage]
            providers_path = "."
            [sync]
            missing_model_confirmations = 1
            """);
        var external = Template();
        external["sync"]!["missingModelPolicy"] = "disable";
        Write("provider.json", external.ToJsonString());
        var result = Cli("validate");
        Assert.Equal(1, result.Code);
        Assert.Contains("Effective missing model confirmations", result.Error);
        Assert.Empty(result.Output);
    }

    [Fact]
    public void ConditionalPricingProducesADiagnosticWithoutDiscardingDefaultRates()
    {
        var row = Element("""
            {"data":[{"id":"x/y","endpoints":["/api/v1/chat/completions"],
                "pricing":{"prompt":"0.000001","overrides":[{"prompt":"0.5"}]}}]}
            """);
        var model = Assert.Single(Catalog.Normalize(Definition("openrouter"), row).Models);
        Assert.Equal(0.000001m, model.Pricing["input_cost_per_token"]);
        Assert.Contains("Catalog supplies pricing that is outside the mapped default rates.", model.Warnings);
    }

    [Fact]
    public void TemplatesExpandOnlyValuesOnceAndSeparateCredentialsFromPublicFields()
    {
        var template = Template();
        template["catalog"]!["authentication"] = JsonNode.Parse("""{"type":"api-key","source":"environment","header":"X-Api-Key","value":"${CATALOG_KEY}"}""");
        template["catalog"]!["method"] = "POST";
        template["catalog"]!["body"] = JsonNode.Parse("""{"${NOT_A_KEY}":["${PUBLIC_COLOR:-red}","$${LITERAL}","${PUBLIC_NESTED}"]}""");
        template["modelDetails"] = JsonNode.Parse("""{"method":"GET","url":"https://example.com/v1/models/{modelId}"}""");
        var manifest = ProviderManifest.Parse(template.ToJsonString());
        string? Environment(string name) => name switch
        {
            "CATALOG_KEY" => "synthetic-key-value",
            "PUBLIC_NESTED" => "${NOT_RECURSED}",
            _ => null
        };
        var request = ProviderRequest.Resolve(manifest.Definition, null, Environment);
        Assert.Equal("synthetic-key-value", request.Headers["X-Api-Key"]);
        Assert.StartsWith("litellm-model-sync/", request.Headers["User-Agent"]);
        var values = request.Body!["${NOT_A_KEY}"]!.AsArray();
        Assert.Equal(new[] { "red", "${LITERAL}", "${NOT_RECURSED}" }, values.Select(v => v!.GetValue<string>()));
        Assert.Contains("/A%2FB%20C", ProviderRequest.Resolve(manifest.Definition, "A/B C", Environment).Url.AbsoluteUri);
        Assert.DoesNotContain("synthetic-key-value", manifest.Unresolved);
        Assert.Throws<ConfigurationError>(() => ProviderRequest.Resolve(manifest.Definition, "..", Environment));
        var unsafeRequest = template.DeepClone();
        unsafeRequest["catalog"]!["body"] = JsonNode.Parse("""["${CATALOG_KEY}"]""");
        Assert.Throws<ConfigurationError>(() => ProviderManifest.Parse(unsafeRequest.ToJsonString()));
        template["modelDetails"]!["url"] = "https://other.example.com/v1/{modelId}";
        Assert.Throws<ConfigurationError>(() => ProviderManifest.Parse(template.ToJsonString()));
    }

    [Fact]
    public void LocalCliAndGeneratedArtifactsDoNotDependOnOperationalSettings()
    {
        Write("settings.toml", "secret = [ \"do-not-report\"");
        var invalid = Cli("validate");
        Assert.NotEqual(0, invalid.Code);
        Assert.Empty(invalid.Output);
        Assert.DoesNotContain("do-not-report", invalid.Error);
        Assert.Equal(0, Cli("--config", "missing", "help", "--all").Code);
        Assert.Contains("providers validate", Cli("help", "--all").Output);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", JsonNode.Parse(Cli("providers", "schema").Output)!["$schema"]!.GetValue<string>());
        Assert.Contains("${LITELLM_MANAGEMENT_KEY}", Cli("config", "example").Output);
        Assert.Equal(0, Cli("docs", "generate").Code);
        Assert.Equal(0, Cli("docs", "check").Code);
        Write("examples/settings.toml", "stale");
        Assert.NotEqual(0, Cli("docs", "check").Code);
        Assert.Equal("stale", File.ReadAllText(Path.Combine(directory, "examples/settings.toml")));
    }

    private static JsonElement Element(string input) => JsonSerializer.Deserialize<JsonElement>(input);
    private JsonObject Template() => JsonNode.Parse(Cli("providers", "example").Output)!.AsObject();

    private (int Code, string Output, string Error) Cli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = Program.Run(args, output, error, directory, _ => null);
        return (code, output.ToString(), error.ToString());
    }

    private string Write(string relative, string contents)
    {
        string path = Path.Combine(directory, relative);
        File.WriteAllText(path, contents);
        return path;
    }
}
