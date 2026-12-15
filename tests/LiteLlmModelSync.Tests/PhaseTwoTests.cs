using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteLlmModelSync;

namespace LiteLlmModelSync.Tests;

public sealed class PhaseTwoTests : IDisposable
{
    private const string RouterId = "deepseek/deepseek-v4.1-flash-1017";
    private const string RouterAlias = "openrouter/deepseek-v4.1-flash-1017";
    private const string FreeId = "DeepSeek-V4.1-Flash-1017-Free";
    internal const string Key = "synthetic-management-secret";
    private const string ProviderKey = "synthetic-provider-secret";
    private readonly string cwd = Directory.CreateTempSubdirectory("lms-phase2-").FullName;

    public void Dispose() => Directory.Delete(cwd, recursive: true);

    [Fact]
    public void InspectComparesSafeFieldsAndAcceptsRegisteredAliasWithoutMutating()
    {
        using var server = new Server();
        var row = server.AddFixture();
        row["litellm_params"]!["api_key"] = ProviderKey;
        row["model_info"]!["default_reasoning_effort"] = ProviderKey;

        var result = Cli(server, "inspect", "openrouter", RouterAlias, "--json");
        Assert.Equal(0, result.Code);
        var report = JsonNode.Parse(result.Output)!;
        Assert.Equal(RouterId, report["source"]!["id"]!.GetValue<string>());
        Assert.Equal(1048576, report["mapped"]!["modelInfo"]!["max_input_tokens"]!.GetValue<int>());
        Assert.True(report["current"]!["modelInfo"]!["supports_reasoning"]!.GetValue<bool>());
        Assert.Equal("[unrecognized value]", report["current"]!["modelInfo"]!["default_reasoning_effort"]!.GetValue<string>());
        Assert.Null(report["changes"]!["modelInfo"]!["default_reasoning_effort"]);
        Assert.All(server.Calls, c => Assert.Equal("GET", c.Method));
        AssertNoSecrets(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DryRunsNeverMutateLiteLlmOrCreateAStateDirectory(bool existing)
    {
        using var server = new Server();
        if (existing)
            server.AddFixture();

        var result = existing
            ? Cli(server, "sync", "openrouter", RouterId, "--dry-run", "--json")
            : Cli(server, "add", "openrouter", RouterId, "--dry-run", "--json");
        Assert.Equal(0, result.Code);
        var parsed = JsonNode.Parse(result.Output)!;
        var report = existing ? parsed[0]! : parsed;
        Assert.Equal(existing ? "update" : "create", report["action"]!.GetValue<string>());
        Assert.True(report["dryRun"]!.GetValue<bool>());
        Assert.True(report["changes"]!["pricing"]!.AsObject().Count > 0);
        Assert.All(server.Calls, c => Assert.NotEqual("PATCH", c.Method));
        Assert.All(server.Calls, c => Assert.NotEqual("POST", c.Method));
        Assert.Empty(Directory.EnumerateFileSystemEntries(cwd));
    }

    [Fact]
    public void AddWritesVerifiedNamedReferenceExactModelAliasAndZeroPricingWithoutInlineSecrets()
    {
        using var server = new Server();
        const string alias = "Openference/My preferred alias";
        var result = Cli(server, "add", "openference", FreeId, "--alias", alias, "--json");
        Assert.Equal(0, result.Code);
        var create = Assert.Single(server.Calls, c => c.Method == "POST");
        var payload = create.Body!;
        Assert.Equal("/model/new", create.Path);
        Assert.Equal(alias, payload["model_name"]!.GetValue<string>());
        Assert.Equal("custom_openai/" + FreeId, payload["litellm_params"]!["model"]!.GetValue<string>());
        Assert.Equal("https://api.openference.com/v1", payload["litellm_params"]!["api_base"]!.GetValue<string>());
        Assert.Equal("openference", payload["litellm_params"]!["litellm_credential_name"]!.GetValue<string>());
        Assert.Equal(0m, payload["litellm_params"]!["input_cost_per_token"]!.GetValue<decimal>());
        Assert.Null(payload["litellm_params"]!["api_key"]);
        Assert.Null(payload["model_info"]!["input_cost_per_token"]);
        Assert.Equal(384000, payload["model_info"]!["max_output_tokens"]!.GetValue<int>());
        Assert.Contains(server.Calls, call => call.Path == "/credentials/by_name/openference");
        Assert.Contains(server.Calls, call => call.Path.StartsWith("/model/info?litellm_model_id="));
        AssertNoSecrets(result);

        result = Cli(server, "add", "openference", FreeId, "--alias", "Different alias", "--json");
        Assert.Equal(0, result.Code);
        Assert.Equal("unchanged", JsonNode.Parse(result.Output)!["action"]!.GetValue<string>());
        Assert.Single(server.Calls, c => c.Method == "POST");
        Assert.DoesNotContain(server.Calls, c => c.Method == "PATCH");
        Assert.Equal(alias, Assert.Single(server.Rows.Values)["model_name"]!.GetValue<string>());
    }

    [Fact]
    public void AddReconcilesExistingWithUnprefixedRouteAndKeepsAlias()
    {
        using var server = new Server();
        var row = server.AddFixture();
        row["model_name"] = "manually-named";
        row["litellm_params"]!["model"] = RouterId;
        var result = Cli(server, "add", "openrouter", RouterId, "--json");
        Assert.Equal(0, result.Code);
        Assert.Equal("manually-named", JsonNode.Parse(result.Output)!["alias"]!.GetValue<string>());
        Assert.Single(server.Calls, c => c.Method == "PATCH");
        Assert.DoesNotContain(server.Calls, c => c.Method == "POST");
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("missing-credential")]
    [InlineData("fallback-id")]
    public void AddRejectsUnsafeRegistration(string problem)
    {
        using var server = new Server();
        if (problem == "collision")
            server.AddFixture()["litellm_params"]!["model"] = "openrouter/different/model";
        if (problem == "missing-credential")
            server.Credentials = false;

        var result = Cli(server, "add", "openrouter", problem == "fallback-id" ? RouterId + ":floor" : RouterId);
        Assert.NotEqual(0, result.Code);
        Assert.All(server.Calls, c => Assert.Equal("GET", c.Method));
        AssertNoSecrets(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddReadsBackAmbiguousCreateAndNeverSendsASecondPost(bool committed)
    {
        using var server = new Server { CreateFailure = true, CommitCreate = committed };
        var result = Cli(server, "add", "openrouter", RouterId, "--json");
        Assert.Equal(committed ? 0 : 1, result.Code);
        Assert.Single(server.Calls, c => c.Method == "POST");
        Assert.Contains(server.Calls, c => c.Path.StartsWith("/model/info?litellm_model_id="));
        if (!committed)
            Assert.Contains("outcome is uncertain", result.Error);
        AssertNoSecrets(result);
    }

    [Fact]
    public void SyncFillsOnlyMissingFieldsAndUsesNarrowPatchContract()
    {
        using var server = new Server();
        var row = server.AddFixture();
        row["model_info"]!["max_output_tokens"] = 21;
        row["model_info"]!["supports_vision"] = false;
        row["model_info"]!["unknown"] = "operator value";
        row["model_info"]!["input_cost_per_token"] = 0.1m;
        string id = row["model_info"]!["id"]!.GetValue<string>();

        var result = Cli(server, "sync", "openrouter", "--json");
        Assert.Equal(0, result.Code);
        var patch = Assert.Single(server.Calls, c => c.Method == "PATCH");
        var body = patch.Body!;
        Assert.Equal("/model/" + id + "/update", patch.Path);
        Assert.Equal(id, body["model_info"]!["id"]!.GetValue<string>());
        Assert.Null(body["model_info"]!["max_output_tokens"]);
        Assert.Null(body["model_info"]!["supports_vision"]);
        Assert.Null(body["litellm_params"]!["input_cost_per_token"]);
        Assert.Null(body["litellm_params"]!["model"]);
        Assert.Equal(0.0000002m, body["litellm_params"]!["output_cost_per_token"]!.GetValue<decimal>());
        Assert.Equal("operator value", row["model_info"]!["unknown"]!.GetValue<string>());
        Assert.Equal(2, server.Calls.Count(c => c.Path.Contains("?litellm_model_id")));
        Assert.True(File.Exists(Path.Combine(cwd, "data", "state.json")));

        result = Cli(server, "sync", "openrouter", "--json");
        Assert.Equal(0, result.Code);
        Assert.Equal("unchanged", JsonNode.Parse(result.Output)![0]!["action"]!.GetValue<string>());
        Assert.Single(server.Calls, c => c.Method == "PATCH");
    }

    [Fact]
    public void ForceChangesOnlyMappedValuesAndTreatsReorderedEffortsAsEqual()
    {
        using var server = new Server();
        var row = server.AddFixture();
        row["model_info"]!["supports_vision"] = false;
        row["model_info"]!["reasoning_effort_levels"] = JsonNode.Parse("""["none","low","max","high"]""");
        row["model_info"]!["cache_creation_input_token_cost"] = 0.1m;
        var result = Cli(server, "sync", "openrouter", "--force");
        Assert.Equal(0, result.Code);
        var body = Assert.Single(server.Calls, c => c.Method == "PATCH").Body!;
        Assert.True(body["model_info"]!["supports_vision"]!.GetValue<bool>());
        Assert.Null(body["model_info"]!["reasoning_effort_levels"]);
        Assert.Null(body["litellm_params"]!["cache_creation_input_token_cost"]);
    }

    [Fact]
    public void TargetedSyncRequiresDeploymentIdForSharedAliasAndProtectsFallbackPrices()
    {
        using var server = new Server();
        var exact = server.AddFixture();
        var variant = server.AddFixture("variant");
        variant["litellm_params"]!["model"] = "openrouter/" + RouterId + ":floor";
        var result = Cli(server, "sync", "openrouter", RouterAlias);
        Assert.Equal(1, result.Code);
        Assert.Contains("--deployment-id", result.Error);
        Assert.DoesNotContain(server.Calls, c => c.Method == "PATCH");

        result = Cli(server, "sync", "openrouter", RouterAlias, "--deployment-id", "variant", "--force", "--json");
        Assert.Equal(0, result.Code);
        var body = Assert.Single(server.Calls, c => c.Method == "PATCH").Body!;
        Assert.Null(body["litellm_params"]);
        Assert.Equal("variant", body["model_info"]!["id"]!.GetValue<string>());
        Assert.Null(exact["model_info"]!["max_output_tokens"]);
        Assert.False(JsonNode.Parse(result.Output)![0]!["source"]!["exactMatch"]!.GetValue<bool>());
    }

    [Fact]
    public void SyncRefusesConcurrentFieldEditsAndFailsOnUnverifiedReadBack()
    {
        using var server = new Server();
        var row = server.AddFixture();
        server.BeforeTargetRead = () => row["model_info"]!["max_output_tokens"] = 5;
        var result = Cli(server, "sync", "openrouter", "--force");
        Assert.Equal(1, result.Code);
        Assert.DoesNotContain(server.Calls, c => c.Method == "PATCH");

        server.BeforeTargetRead = null;
        server.CommitPatch = false;
        result = Cli(server, "sync", "openrouter", "--force");
        Assert.Equal(1, result.Code);
        Assert.Contains("read-back did not verify", result.Error);
        Assert.Single(server.Calls, c => c.Method == "PATCH");
    }

    [Fact]
    public void SyncIsolatesCatalogFailuresAndKeepsSecretsOutOfOutput()
    {
        using var server = new Server { RouterStatus = HttpStatusCode.Unauthorized };
        server.AddFixture();
        var row = server.AddFixture("openference-test");
        row["model_name"] = "openference/free";
        row["litellm_params"]!["model"] = FreeId;
        row["litellm_params"]!["litellm_credential_name"] = "openference";
        row["litellm_params"]!["custom_llm_provider"] = "custom_openai";

        var result = Cli(server, "sync", "--json");
        Assert.Equal(1, result.Code);
        Assert.Contains("HTTP 401", result.Error);
        Assert.Single(JsonNode.Parse(result.Output)!.AsArray());
        Assert.Single(server.Calls, c => c.Method == "PATCH");
        Assert.Equal(0m, row["litellm_params"]!["input_cost_per_token"]!.GetValue<decimal>());
        AssertNoSecrets(result);
    }

    [Fact]
    public void SyncOmitsUnsupportedDeploymentScopesAndUnconfirmedAbsence()
    {
        using var server = new Server();
        var absent = server.AddFixture("absent");
        absent["litellm_params"]!["model"] = "openrouter/unknown/model";
        var yaml = server.AddFixture("yaml");
        yaml["model_info"]!["db_model"] = false;
        var team = server.AddFixture("team");
        team["model_info"]!["team_id"] = "a-team";
        var result = Cli(server, "sync", "--json");
        Assert.Equal(0, result.Code);
        Assert.Empty(JsonNode.Parse(result.Output)!.AsArray());
        Assert.All(server.Calls, call => Assert.Equal("GET", call.Method));
        Assert.Contains("no eligible upstream match", result.Error);
    }

    [Fact]
    public void NamedCatalogAuthenticationUsesEnvironmentAtItsOriginAndDeniesRedirectResponses()
    {
        using var server = new Server();
        const string dir = "providers";
        Directory.CreateDirectory(Path.Combine(cwd, dir));
        var definition = JsonNode.Parse(ProviderFiles.BuiltIns()["openrouter"].Unresolved)!;
        definition["catalog"]!["authentication"] = JsonNode.Parse("""{"type":"bearer","source":"environment","value":"${ROUTER_TEST_KEY}"}""");
        File.WriteAllText(Path.Combine(cwd, dir, "router.json"), definition.ToJsonString());
        server.RouterStatus = HttpStatusCode.TemporaryRedirect;
        var result = Cli(server, "inspect", "openrouter", RouterId, "--json");
        Assert.Equal(1, result.Code);
        Assert.Contains("HTTP 307", result.Error);
        Assert.Equal("Bearer " + ProviderKey, Assert.Single(server.Calls, c => c.Host == "openrouter.ai").Authorization);
        Assert.DoesNotContain(server.Calls, c => c.Host == "other.example.invalid");
        AssertNoSecrets(result);
    }

    [Fact]
    public void SyncRetriesOnlyTransientReadsAndReportsConcretePatchGrantFailure()
    {
        using var server = new Server { RouterTransientFailures = 1, PatchStatus = HttpStatusCode.Forbidden };
        server.AddFixture();
        var result = Cli(server, "sync", "openrouter", "--json");
        Assert.Equal(1, result.Code);
        Assert.Equal(2, server.Calls.Count(c => c.Host == "openrouter.ai"));
        Assert.Single(server.Calls, c => c.Method == "PATCH");
        Assert.Contains("concrete deployment update grant", result.Error);
        AssertNoSecrets(result);
    }

    [Fact]
    public void SyncRejectsEmptyCatalogWithoutMutation()
    {
        using var server = new Server { EmptyRouterCatalog = true };
        server.AddFixture();
        var result = Cli(server, "sync", "openrouter");
        Assert.Equal(1, result.Code);
        Assert.Contains("catalog is empty", result.Error);
        Assert.All(server.Calls, call => Assert.Equal("GET", call.Method));
    }

    [Fact]
    public void SyncWritesNativeOffPeakScheduleAndLeavesUnrelatedManualBaseRatesAlone()
    {
        using var server = new Server();
        var row = server.AddFixture();
        row["model_name"] = "openference/paid";
        row["litellm_params"]!["model"] = "DeepSeek-V4.1-Flash-1017";
        row["litellm_params"]!["litellm_credential_name"] = "openference";
        row["litellm_params"]!["custom_llm_provider"] = "custom_openai";
        row["litellm_params"]!["input_cost_per_token"] = 0.01m;

        var result = Cli(server, "sync", "openference");
        Assert.Equal(0, result.Code);
        var first = Assert.Single(server.Calls, c => c.Method == "PATCH").Body!;
        Assert.Null(first["model_info"]!["off_peak_pricing"]);
        Assert.Null(first["litellm_params"]!["input_cost_per_token"]);

        result = Cli(server, "sync", "openference", "--force");
        Assert.Equal(0, result.Code);
        var forced = server.Calls.Last(c => c.Method == "PATCH").Body!;
        Assert.Equal("14:00-00:00", forced["model_info"]!["off_peak_pricing"]!["hours_utc"]![0]!.GetValue<string>());
        Assert.Equal(0.0000003m, forced["litellm_params"]!["input_cost_per_token"]!.GetValue<decimal>());
    }

    [Theory]
    [InlineData("input_cost_per_token", true)]
    [InlineData("input_cost_per_token_above_128k_tokens", false)]
    public void DiscoveryOverrideStampsDistinguishBaseRatesFromUnsupportedPricing(string stamp, bool updatesPrice)
    {
        using var server = new Server();
        var row = server.AddFixture();
        row["model_info"]!["pricing_overrides"] = new JsonArray(JsonValue.Create(stamp));
        row["litellm_params"]!["input_cost_per_token"] = 0m;

        var result = Cli(server, "sync", "openrouter", "--force");
        Assert.Equal(0, result.Code);
        var body = Assert.Single(server.Calls, c => c.Method == "PATCH").Body!;
        Assert.Equal(updatesPrice, body["litellm_params"]?["input_cost_per_token"] is not null);
    }

    [Fact]
    public void DetailsAreFetchedOnlyForTheSelectedModelAndSupplementItsFields()
    {
        using var server = new Server();
        Directory.CreateDirectory(Path.Combine(cwd, "providers"));
        var definition = JsonNode.Parse(ProviderFiles.BuiltIns()["openrouter"].Unresolved)!;
        definition["modelDetails"] = JsonNode.Parse("""{"url":"https://openrouter.ai/api/v1/details/{modelId}","method":"GET"}""");
        File.WriteAllText(Path.Combine(cwd, "providers", "router.json"), definition.ToJsonString());
        var result = Cli(server, "inspect", "openrouter", RouterId, "--json");
        Assert.Equal(0, result.Code);
        var details = Assert.Single(server.Calls, c => c.Path.Contains("/details/"));
        Assert.Contains("%2F", details.Path);
        Assert.Equal(777, JsonNode.Parse(result.Output)!["mapped"]!["modelInfo"]!["max_output_tokens"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("aimlapi", "openai/gpt-4o", "aiml/openai/gpt-4o", "https://api.aimlapi.com/v1", "/v1/models?type=openai%2Fchat-completions&include=modalities,capabilities", 128_000, true)]
    [InlineData("openuncensored", "hermes-4-405b", "hermes-4-405b", "https://api.openuncensored.com/v1", "/v1/models", 131_072, false)]
    public void AdditionalProviderRegistersAndSyncsCatalogMetadata(string provider, string id, string inferenceModel,
        string apiBase, string catalogPath, int context, bool vision)
    {
        using var server = new Server();
        var added = Cli(server, "add", provider, id);
        Assert.True(added.Code == 0, added.Error);
        var catalog = Assert.Single(server.Calls, c => c.Host == new Uri(apiBase).Host);
        Assert.Equal(catalogPath, catalog.Path);
        Assert.Null(catalog.Authorization);
        Assert.Contains(server.Calls, c => c.Path == "/credentials/by_name/" + provider);
        var row = Assert.Single(server.Rows.Values);
        var parameters = row["litellm_params"]!;
        Assert.Equal(inferenceModel, (string?)parameters["model"]);
        Assert.Equal(provider == "openuncensored" ? "custom_openai" : null, (string?)parameters["custom_llm_provider"]);
        Assert.Equal(apiBase, (string?)parameters["api_base"]);
        Assert.Equal(provider, (string?)parameters["litellm_credential_name"]);
        Assert.Null(parameters["input_cost_per_token"]);
        Assert.Equal(provider == "aimlapi" ? "GPT-4o" : null, (string?)row["model_info"]!["display_name"]);
        Assert.Equal(context, (int?)row["model_info"]!["max_input_tokens"]);
        Assert.Equal(vision, (bool?)row["model_info"]!["supports_vision"]);
        Assert.Equal(provider == "aimlapi" ? 16_384 : (int?)null, (int?)row["model_info"]!["max_output_tokens"]);
        Assert.Equal(0, Cli(server, "sync", provider).Code);
        Assert.DoesNotContain(server.Calls, c => c.Method == "PATCH");
    }

    [Fact]
    public void SyncRefreshesOwnedDisplayNamesAndPreservesManualLabelsAndClears()
    {
        using var server = new Server();
        var row = server.AddFixture();
        var info = row["model_info"]!;
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal("DeepSeek V4.1 Flash 1017", (string?)info["display_name"]);

        var catalog = JsonNode.Parse(Server.Fixture("openrouter-models"))!;
        var source = catalog["data"]![0]!;
        source["name"] = "DeepSeek: DeepSeek Flash";
        server.RouterJson = catalog.ToJsonString();
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal("DeepSeek Flash", (string?)info["display_name"]);

        source.AsObject().Remove("name");
        server.RouterJson = catalog.ToJsonString();
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal("DeepSeek Flash", (string?)info["display_name"]);

        source["name"] = "DeepSeek: DeepSeek Flash";
        server.RouterJson = catalog.ToJsonString();
        info["display_name"] = "My DeepSeek";
        Assert.Equal(0, Cli(server, "sync", "openrouter", "--force").Code);
        Assert.Equal("My DeepSeek", (string?)info["display_name"]);
        info.AsObject().Remove("display_name");
        Assert.Equal(0, Cli(server, "sync", "openrouter", "--force").Code);
        Assert.Null(info["display_name"]);
    }

    [Fact]
    public void OpenUncensoredRecognizesExistingPrefixedDeploymentWithoutChangingRouting()
    {
        using var server = new Server();
        var row = server.AddFixture();
        row["model_name"] = "openuncensored/hermes-4-405b";
        var parameters = row["litellm_params"]!;
        parameters["model"] = "custom_openai/hermes-4-405b";
        parameters["custom_llm_provider"] = "custom_openai";
        parameters["api_base"] = "https://api.openuncensored.com/v1";
        parameters["litellm_credential_name"] = "openuncensored";

        var inspected = Cli(server, "inspect", "openuncensored", "hermes-4-405b", "--json");
        Assert.True(inspected.Code == 0, inspected.Error);
        Assert.True((bool?)JsonNode.Parse(inspected.Output)!["source"]!["exactMatch"]);
        var added = Cli(server, "add", "openuncensored", "hermes-4-405b");
        Assert.True(added.Code == 0, added.Error);
        Assert.DoesNotContain(server.Calls, c => c.Method == "POST");
        Assert.Equal("custom_openai/hermes-4-405b", (string?)parameters["model"]);
    }

    [Fact]
    public void AimlApiSyncsAnUpstreamAliasWithoutRegisteringADuplicate()
    {
        using var server = new Server();
        var row = server.AddFixture();
        var parameters = row["litellm_params"]!;
        parameters["model"] = "aiml/gpt-4o";
        parameters["custom_llm_provider"] = "aiml";
        parameters["api_base"] = "https://api.aimlapi.com/v1";
        parameters["litellm_credential_name"] = "aimlapi";
        row["model_info"]!.AsObject().Remove("max_output_tokens");
        Assert.Equal(1, Cli(server, "add", "aimlapi", "openai/gpt-4o").Code);
        Assert.DoesNotContain(server.Calls, c => c.Method == "POST");
        Assert.Equal(0, Cli(server, "sync", "aimlapi").Code);
        var patch = Assert.Single(server.Calls, c => c.Method == "PATCH");
        Assert.Equal(16_384, (int?)patch.Body!["model_info"]!["max_output_tokens"]);
        Assert.Null(patch.Body["litellm_params"]);
        Assert.Equal("aiml/gpt-4o", (string?)parameters["model"]);
    }

    private (int Code, string Output, string Error) Cli(Server handler, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = Program.Run(args, output, error, cwd, name => name switch
        {
            "LITELLM_MANAGEMENT_KEY" => Key,
            "ROUTER_TEST_KEY" => ProviderKey,
            _ => null
        }, handler);
        return (code, output.ToString(), error.ToString());
    }

    private static void AssertNoSecrets((int Code, string Output, string Error) result)
    {
        Assert.DoesNotContain(Key, result.Output + result.Error);
        Assert.DoesNotContain(ProviderKey, result.Output + result.Error);
    }

    internal sealed record Call(string Method, string Host, string Path, string? Authorization, JsonNode? Body);

    internal sealed class Server : HttpMessageHandler
    {
        public Dictionary<string, JsonNode> Rows { get; } = new();
        public List<Call> Calls { get; } = new();
        public bool Credentials { get; set; } = true;
        public bool CreateFailure { get; init; }
        public bool CommitCreate { get; init; } = true;
        public bool CommitPatch { get; set; } = true;
        public HttpStatusCode RouterStatus { get; set; } = HttpStatusCode.OK;
        public bool ExposeBlockAudit { get; set; } = true;
        public bool LoseBlockAcknowledgement { get; set; }
        public int BlockAuditCounter { get; private set; }
        public TimeSpan? RouterAge { get; set; }
        public Action<JsonNode>? BeforeRowRead { get; set; }
        public int RouterTransientFailures { get; set; }
        public bool EmptyRouterCatalog { get; init; }
        public string? RouterJson { get; set; }
        public string? OpenferenceJson { get; set; }
        public Action? AfterPatch { get; set; }
        public Action? AfterCreate { get; set; }
        public HttpStatusCode PatchStatus { get; init; } = HttpStatusCode.OK;
        public Action? BeforeTargetRead { get; set; }

        public JsonNode AddFixture(string? id = null)
        {
            var row = JsonNode.Parse(Fixture("litellm-model-info"))!["data"]![0]!.DeepClone();
            if (id is not null)
                row["model_info"]!["id"] = id;
            Rows.Add(row["model_info"]!["id"]!.GetValue<string>(), row);
            return row;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            string method = request.Method.Method;
            string path = uri.AbsolutePath;
            string? authorization = request.Headers.Authorization?.ToString();
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            Calls.Add(new(method, uri.Host, uri.PathAndQuery, authorization, body));

            if (uri.Host == "openrouter.ai")
            {
                Assert.NotEqual("Bearer " + Key, authorization);
                if (RouterTransientFailures > 0)
                {
                    RouterTransientFailures--;
                    return Response(HttpStatusCode.TooManyRequests, ProviderKey);
                }
                if (RouterStatus != HttpStatusCode.OK)
                    return Response(RouterStatus, ProviderKey);
                if (EmptyRouterCatalog)
                    return Response(HttpStatusCode.OK, """{"data":[]}""");
                if (path.Contains("/details/"))
                    return Response(HttpStatusCode.OK, """{"top_provider":{"max_completion_tokens":777}}""");
                var catalog = Response(HttpStatusCode.OK, RouterJson ?? Fixture("openrouter-models"));
                if (RouterAge is { } age)
                    catalog.Headers.Age = age;
                return catalog;
            }
            if (uri.Host == "api.openference.com")
            {
                Assert.Null(authorization);
                return Response(HttpStatusCode.OK, OpenferenceJson ?? Fixture("openference-models"));
            }
            if (uri.Host is "api.aimlapi.com" or "api.openuncensored.com")
            {
                Assert.Null(authorization);
                return Response(HttpStatusCode.OK, Fixture(uri.Host == "api.aimlapi.com"
                    ? "aimlapi-models" : "openuncensored-models"));
            }

            Assert.Equal("localhost", uri.Host);
            Assert.Equal("Bearer " + Key, authorization);
            if (path.StartsWith("/credentials/by_name/"))
                return Credentials
                    ? Response(HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        credential_name = path.Split('/')[^1],
                        credential_values = new { api_key = ProviderKey }
                    }))
                    : Response(HttpStatusCode.NotFound, ProviderKey);
            if (path == "/model/info")
            {
                if (uri.Query.Length == 0)
                    return RowsResponse(Rows.Values);
                BeforeTargetRead?.Invoke();
                string id = Uri.UnescapeDataString(uri.Query["?litellm_model_id=".Length..]);
                if (!Rows.TryGetValue(id, out var row))
                    return RowsResponse([]);
                BeforeRowRead?.Invoke(row);
                return RowsResponse([row]);
            }
            if (path == "/model/new")
            {
                if (CommitCreate)
                {
                    JsonNode row = body!.DeepClone();
                    row["model_info"]!["db_model"] = true;
                    Rows.Add(row["model_info"]!["id"]!.GetValue<string>(), row);
                }
                AfterCreate?.Invoke();
                return Response(CreateFailure ? HttpStatusCode.InternalServerError : HttpStatusCode.OK, ProviderKey);
            }
            if (method == "PATCH" && path.EndsWith("/update"))
            {
                string id = Uri.UnescapeDataString(path.Split('/')[2]);
                var row = Rows[id];
                if (body!["blocked"] is JsonValue blockValue)
                {
                    Assert.Single(body.AsObject());
                    if (PatchStatus != HttpStatusCode.OK)
                        return Response(PatchStatus, ProviderKey);

                    bool block = blockValue.GetValue<bool>();
                    var time = DateTimeOffset.UnixEpoch.AddSeconds(++BlockAuditCounter);
                    row["model_info"]!["blocked"] = block;
                    if (ExposeBlockAudit)
                    {
                        row["model_info"]!["updated_by"] = "app";
                        row["model_info"]!["updated_at"] = time.ToString("O");
                    }
                    if (LoseBlockAcknowledgement)
                        throw new HttpRequestException("Synthetic failure: " + ProviderKey);
                    return Response(HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        model_id = id,
                        blocked = block,
                        updated_by = "app",
                        updated_at = time
                    }));
                }

                if (CommitPatch && PatchStatus == HttpStatusCode.OK)
                    foreach (string name in new[] { "litellm_params", "model_info" })
                        if (body![name] is JsonObject values)
                            foreach (var (key, value) in values)
                                row[name]![key] = value!.DeepClone();
                AfterPatch?.Invoke();
                return Response(PatchStatus, ProviderKey);
            }
            throw new InvalidOperationException("Unexpected test route.");
        }

        private static HttpResponseMessage RowsResponse(IEnumerable<JsonNode> rows) =>
            Response(HttpStatusCode.OK, JsonSerializer.Serialize(new { data = rows }));

        private static HttpResponseMessage Response(HttpStatusCode status, string body)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (status == HttpStatusCode.TemporaryRedirect)
                response.Headers.Location = new Uri("https://other.example.invalid/target");
            return response;
        }

        internal static string Fixture(string name) =>
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".json"));
    }
}
