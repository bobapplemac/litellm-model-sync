using System.Net;
using System.Text.Json.Nodes;
using LiteLlmModelSync;
using NLog;
using Server = LiteLlmModelSync.Tests.PhaseTwoTests.Server;

namespace LiteLlmModelSync.Tests;

public sealed class PhaseFourTests : IDisposable
{
    private const string RouterId = "deepseek/deepseek-v4.1-flash-1017";
    private const string Target = "phase4-original";
    private readonly string cwd = Directory.CreateTempSubdirectory("lms-phase4-").FullName;

    public void Dispose() => Directory.Delete(cwd, recursive: true);

    [Fact]
    public void TwoFreshConfirmationsBlockOnlyTheMissingDeploymentAndDryRunIsReadOnly()
    {
        using var server = Warm();
        var other = AddRow(server, "phase4-other", "qwen/qwen4-max");
        other["model_name"] = server.Rows[Target]["model_name"]!.GetValue<string>();
        server.RouterJson = Catalog(missing: RouterId);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(1, Evidence(Target)["confirmations"]!.GetValue<int>());
        string before = File.ReadAllText(StateFile);
        var dry = Cli(server, "sync", "openrouter", "--dry-run", "--json");
        Assert.Equal(0, dry.Code);
        Assert.Contains(JsonNode.Parse(dry.Output)!.AsArray(), row => row!["action"]!.GetValue<string>() == "block");
        Assert.Equal(before, File.ReadAllText(StateFile));
        Assert.Equal(0, ToggleCount(server));
        Assert.Equal(0, Sync(server).Code);
        var request = Assert.Single(server.Calls, call => call.Body?["blocked"] is not null);
        Assert.Equal($"/model/{Target}/update", request.Path);
        Assert.True(request.Body!["blocked"]!.GetValue<bool>());
        Assert.True(IsBlocked(server));
        Assert.False(other["model_info"]!["blocked"]!.GetValue<bool>());
        Assert.True(Evidence(Target)["blockedByApp"]!.GetValue<bool>());
        Assert.NotNull(Evidence(Target)["blockVersion"]);
    }

    [Fact]
    public void FreshPresenceResetsTheStreakAndWarnPolicyNeverBlocks()
    {
        using var server = Warm(policy: "warn");
        server.RouterJson = Catalog(missing: RouterId);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(1, Evidence(Target)["confirmations"]!.GetValue<int>());
        server.RouterJson = Catalog();
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, Evidence(Target)["confirmations"]!.GetValue<int>());
        server.RouterJson = Catalog(missing: RouterId);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(2, Evidence(Target)["confirmations"]!.GetValue<int>());
        Assert.Equal(0, ToggleCount(server));

        WriteSettings("ignore");
        var ignored = Sync(server);
        Assert.DoesNotContain("no eligible upstream match", ignored.Error);
        Assert.Equal(0, Evidence(Target)["confirmations"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("next")]
    [InlineData("count")]
    [InlineData("missing-envelope")]
    [InlineData("cached-http")]
    [InlineData("auth")]
    [InlineData("empty")]
    [InlineData("invalid")]
    [InlineData("shrink")]
    public void IncompleteOrUnsuccessfulResponsesCannotAdvanceConfirmation(string scenario)
    {
        using var server = Warm();
        server.RouterJson = Catalog(missing: RouterId);
        Assert.Equal(0, Sync(server).Code);
        server.RouterJson = scenario switch
        {
            "next" => Catalog(missing: RouterId, next: "/next"),
            "count" => Catalog(missing: RouterId, extraTotal: 1),
            "missing-envelope" => Catalog(missing: RouterId, contract: false),
            "empty" => """{"data":[],"total_count":0,"links":{"next":null}}""",
            "invalid" => """{"data":[{"id":false}],"total_count":1,"links":{"next":null}}""",
            "shrink" => Catalog(missing: RouterId, truncate: true),
            _ => Catalog(missing: RouterId)
        };
        if (scenario == "auth")
            server.RouterStatus = HttpStatusCode.Unauthorized;
        if (scenario == "cached-http")
            server.RouterAge = TimeSpan.FromSeconds(30);

        Sync(server);
        Assert.Equal(1, Evidence(Target)["confirmations"]!.GetValue<int>());
        Assert.False(IsBlocked(server));
        Assert.Equal(0, ToggleCount(server));
    }

    [Fact]
    public void OpenferenceCannotBlockFromItsUnverifiedCatalogEnvelope()
    {
        WriteSettings("disable");
        using var server = new Server();
        var row = AddRow(server);
        const string upstream = "DeepSeek-V4.1-Flash-1017-Free";
        row["litellm_params"]!["model"] = upstream;
        row["litellm_params"]!["custom_llm_provider"] = "custom_openai";
        row["litellm_params"]!["litellm_credential_name"] = "openference";
        Assert.Equal(0, Cli(server, "sync", "openference").Code);
        var catalog = JsonNode.Parse(Server.Fixture("openference-models"))!;
        var models = catalog["data"]!.AsArray();
        models.Remove(models.Single(x => x!["id"]!.GetValue<string>() == upstream));
        server.OpenferenceJson = catalog.ToJsonString();

        Assert.Contains("completeness could not be verified", Cli(server, "sync", "openference").Error);
        Assert.Equal(0, Cli(server, "sync", "openference").Code);
        Assert.False(IsBlocked(server));
        Assert.Equal(0, ToggleCount(server));
    }

    [Fact]
    public void UnknownAndSuffixFallbackDeploymentsDoNotAcquireAbsenceEvidence()
    {
        WriteSettings("disable");
        using var server = new Server { RouterJson = Catalog(missing: RouterId) };
        AddRow(server);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, ToggleCount(server));

        var variant = AddRow(server, "variant", RouterId + ":floor");
        server.RouterJson = Catalog(addVariant: true);
        Assert.Equal(0, Sync(server).Code);
        Assert.True(Evidence("variant")["seenExactly"]!.GetValue<bool>());
        server.RouterJson = Catalog();
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, Evidence("variant")["confirmations"]!.GetValue<int>());
        Assert.False(variant["model_info"]!["blocked"]!.GetValue<bool>());
        Assert.Equal(0, ToggleCount(server));
    }

    [Fact]
    public void SeparateReenableOptInUsesAnUnchangedAuditVersionAndDoesNotTouchAdminBlocks()
    {
        using var server = AppBlocked();
        var admin = AddRow(server, "admin-block", "qwen/qwen4-max");
        admin["model_info"]!["blocked"] = true;
        server.RouterJson = Catalog();
        var returned = Sync(server);
        Assert.Equal(0, returned.Code);
        Assert.Contains("requires manual re-enabling", returned.Error);
        Assert.True(IsBlocked(server));

        WriteSettings("warn", reenable: true);
        Assert.Equal(0, Sync(server).Code);
        Assert.False(IsBlocked(server));
        Assert.True(admin["model_info"]!["blocked"]!.GetValue<bool>());
        Assert.Equal(2, ToggleCount(server));
        Assert.False(Evidence(Target)["blockedByApp"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("no-audit")]
    [InlineData("manual-audit")]
    [InlineData("read-race")]
    [InlineData("lost-state")]
    public void ReturningDeploymentStaysBlockedWhenOwnershipCannotBeVerified(string scenario)
    {
        using var server = AppBlocked(exposeAudit: scenario != "no-audit");
        var row = server.Rows[Target];
        if (scenario == "manual-audit")
            row["model_info"]!["updated_by"] = "an operator";
        if (scenario == "read-race")
            server.BeforeRowRead = observed => observed["model_info"]!["updated_by"] = "changed during the operation";
        if (scenario == "lost-state")
            File.Delete(StateFile);
        server.RouterJson = Catalog();
        WriteSettings("disable", reenable: true);

        Sync(server);
        Assert.True(IsBlocked(server));
        Assert.Equal(1, ToggleCount(server));
        if (scenario != "lost-state")
            Assert.True(Evidence(Target)["review"]!.GetValue<bool>());
    }

    [Fact]
    public void LostMutationAcknowledgementCannotClaimAnOperatorVisibleBlock()
    {
        using var server = Warm(reenable: true);
        server.LoseBlockAcknowledgement = true;
        server.RouterJson = Catalog(missing: RouterId);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(1, Sync(server).Code);
        Assert.True(IsBlocked(server));
        Assert.True(Evidence(Target)["pendingBlock"]!.GetValue<bool>());
        Assert.False(Evidence(Target)["blockedByApp"]!.GetValue<bool>());

        server.LoseBlockAcknowledgement = false;
        server.RouterJson = Catalog();
        Assert.Equal(0, Sync(server).Code);
        Assert.True(IsBlocked(server));
        Assert.Equal(1, ToggleCount(server));
        Assert.True(Evidence(Target)["review"]!.GetValue<bool>());
    }

    [Fact]
    public void ManualUnblockIsNotUndoneWhileTheSameModelRemainsAbsent()
    {
        using var server = AppBlocked();
        server.Rows[Target]["model_info"]!["blocked"] = false;
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, Sync(server).Code);
        Assert.False(IsBlocked(server));
        Assert.Equal(1, ToggleCount(server));
    }

    [Fact]
    public async Task WorkerDoesNotCountCachedPollsOrResetNewerManualEvidence()
    {
        using var server = Warm();
        var time = new Clock();
        using var factory = new LogFactory();
        using var http = ModelApi.OpenClient(server);
        using var worker = new WorkerService(Settings.Load(null, cwd, EnvironmentVariable),
            new ModelApi(http, Settings.Load(null, cwd, EnvironmentVariable), EnvironmentVariable), time, factory.GetLogger("test"));

        await worker.Poll(CancellationToken.None); // Cache the full catalog, including the target.
        server.RouterJson = Catalog(missing: RouterId);
        Assert.Equal(0, Sync(server).Code); // A different CLI process sees the first absence.
        await worker.Poll(CancellationToken.None);
        Assert.Equal(1, Evidence(Target)["confirmations"]!.GetValue<int>());
        Assert.Equal(0, ToggleCount(server));

        time.Advance(86400);
        await worker.Poll(CancellationToken.None);
        Assert.True(IsBlocked(server));
        Assert.Equal(1, ToggleCount(server));
        await worker.Poll(CancellationToken.None);
        Assert.Equal(1, ToggleCount(server));
    }

    private Server Warm(string policy = "disable", bool reenable = false, bool exposeAudit = true)
    {
        WriteSettings(policy, reenable);
        var server = new Server { RouterJson = Catalog(), ExposeBlockAudit = exposeAudit };
        AddRow(server);
        Assert.Equal(0, Sync(server).Code);
        Assert.True(Evidence(Target)["seenExactly"]!.GetValue<bool>());
        return server;
    }

    private Server AppBlocked(bool exposeAudit = true)
    {
        var server = Warm(exposeAudit: exposeAudit);
        server.RouterJson = Catalog(missing: RouterId);
        Assert.Equal(0, Sync(server).Code);
        Assert.Equal(0, Sync(server).Code);
        Assert.True(IsBlocked(server));
        return server;
    }

    private static JsonNode AddRow(Server server, string id = Target, string upstream = RouterId)
    {
        var row = server.AddFixture(id);
        row["litellm_params"]!["model"] = "openrouter/" + upstream;
        return row;
    }

    private static string Catalog(string? missing = null, string? next = null, int extraTotal = 0,
        bool contract = true, bool truncate = false, bool addVariant = false)
    {
        var catalog = JsonNode.Parse(Server.Fixture("openrouter-models"))!.AsObject();
        var rows = catalog["data"]!.AsArray();
        if (missing is not null)
            rows.Remove(rows.Single(x => x!["id"]!.GetValue<string>() == missing));
        if (truncate)
            while (rows.Count > 1)
                rows.RemoveAt(rows.Count - 1);
        if (addVariant)
        {
            var variant = rows[0]!.DeepClone();
            variant["id"] = RouterId + ":floor";
            rows.Add(variant);
        }
        if (contract)
        {
            catalog["total_count"] = rows.Count + extraTotal;
            catalog["links"] = new JsonObject { ["next"] = next };
        }
        return catalog.ToJsonString();
    }

    private (int Code, string Output, string Error) Sync(Server server) => Cli(server, "sync", "openrouter", "--json");
    private (int Code, string Output, string Error) Cli(Server server, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int code = Program.Run(args, stdout, stderr, cwd, EnvironmentVariable, server);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private void WriteSettings(string policy, bool reenable = false)
    {
        File.WriteAllText(Path.Combine(cwd, "settings.toml"), $"""
            [sync]
            http_retries = 0
            missing_model_policy = "{policy}"
            auto_reenable_missing_models = {(reenable ? "true" : "false")}
            """);
    }

    private string StateFile => Path.Combine(cwd, "data", "state.json");
    private JsonNode Evidence(string id) => JsonNode.Parse(File.ReadAllText(StateFile))!["deployments"]!.AsObject()
        .Single(row => row.Key.EndsWith("/" + id, StringComparison.Ordinal)).Value!["availability"]!;
    private static int ToggleCount(Server server) => server.Calls.Count(call => call.Body?["blocked"] is not null);
    private static bool IsBlocked(Server server) => server.Rows[Target]["model_info"]!["blocked"]!.GetValue<bool>();
    private static string? EnvironmentVariable(string name) => name == "LITELLM_MANAGEMENT_KEY" ? PhaseTwoTests.Key : null;

    private sealed class Clock : TimeProvider
    {
        private long stamp;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => stamp;
        public void Advance(int seconds) => stamp += seconds;
    }
}
