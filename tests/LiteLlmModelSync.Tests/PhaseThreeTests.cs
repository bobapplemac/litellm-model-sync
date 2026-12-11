using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using NLog;
using NLog.Config;
using NLog.Targets;
using Server = LiteLlmModelSync.Tests.PhaseTwoTests.Server;

namespace LiteLlmModelSync.Tests;

public sealed class PhaseThreeTests : IDisposable
{
    private const string RouterId = "deepseek/deepseek-v4.1-flash-1017";
    private const string Key = PhaseTwoTests.Key;

    private readonly string cwd = Directory.CreateTempSubdirectory("lms-phase3-").FullName;

    public void Dispose() => Directory.Delete(cwd, recursive: true);

    private string StateFile => Path.Combine(cwd, "data", "state.json");
    private Settings SettingsForTest => Settings.Load(null, cwd, EnvironmentVariable);
    private static string? EnvironmentVariable(string name) => name == "LITELLM_MANAGEMENT_KEY" ? Key : null;

    [Fact]
    public void SyncTracksVerifiedFieldsAndPreservesManualEditsAndClearsUntilForce()
    {
        using var server = new Server();
        var row = server.AddFixture();
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        var stored = OnlyDeploymentState();
        Assert.Equal(384000, stored["written"]!["max_output_tokens"]!.GetValue<int>());
        Assert.Empty(stored["pending"]!.AsObject());

        RaiseRouterOutput(server, 400000);
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal(400000, row["model_info"]!["max_output_tokens"]!.GetValue<int>());

        row["model_info"]!["max_output_tokens"] = null;
        row["model_info"]!["supports_vision"] = false;
        row["litellm_params"]!.AsObject().Remove("input_cost_per_token");
        // A discovery mirror can survive clearing the explicit deployment price.
        row["model_info"]!["input_cost_per_token"] = 0.00000002m;
        int writes = PatchCount(server);
        var manual = Cli(server, "sync", "openrouter");
        Assert.Equal(0, manual.Code);
        Assert.Equal(writes, PatchCount(server));
        Assert.Contains("external edit", manual.Error);
        Assert.Contains("max_output_tokens", OnlyDeploymentState()["overrides"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("input_cost_per_token", OnlyDeploymentState()["overrides"]!.AsArray().Select(x => x!.GetValue<string>()));
        string state = File.ReadAllText(StateFile);
        Assert.DoesNotContain(Key, state);

        Assert.Equal(0, Cli(server, "sync", "openrouter", "--force").Code);
        Assert.Equal(400000, row["model_info"]!["max_output_tokens"]!.GetValue<int>());
        Assert.True(row["model_info"]!["supports_vision"]!.GetValue<bool>());
        Assert.Equal(0.00000002m, row["litellm_params"]!["input_cost_per_token"]!.GetValue<decimal>());
        Assert.DoesNotContain("max_output_tokens", OnlyDeploymentState()["overrides"]!.AsArray().Select(x => x!.GetValue<string>()));

        RaiseRouterOutput(server, 410000);
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal(410000, row["model_info"]!["max_output_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void ForceCanRestoreOwnershipOfTheSameObservedValueWithoutPatch()
    {
        using var server = new Server();
        var row = server.AddFixture();
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        row["model_info"]!["max_output_tokens"] = 10;
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        row["model_info"]!["max_output_tokens"] = 384000;
        int previous = PatchCount(server);
        Assert.Equal(0, Cli(server, "sync", "openrouter", "--force").Code);
        Assert.Equal(previous, PatchCount(server));

        RaiseRouterOutput(server, 99000);
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal(99000, row["model_info"]!["max_output_tokens"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartRecoversPendingPatchOrCreateFromVerifiedReadBack(bool create)
    {
        using var server = new Server();
        if (!create)
            server.AddFixture();
        bool stagedBeforeMutation = false;
        void DropReadBack()
        {
            stagedBeforeMutation = OnlyDeploymentState()["pending"]!.AsObject().Count > 0;
            server.BeforeTargetRead = () => throw new HttpRequestException("unavailable " + Key);
        }
        if (create)
            server.AfterCreate = DropReadBack;
        else
            server.AfterPatch = DropReadBack;

        File.WriteAllText(Path.Combine(cwd, "settings.toml"), "[sync]\nhttp_retries = 0\n");
        var result = create ? Cli(server, "add", "openrouter", RouterId) : Cli(server, "sync", "openrouter");
        Assert.Equal(1, result.Code);
        Assert.True(stagedBeforeMutation);
        Assert.NotEmpty(OnlyDeploymentState()["pending"]!.AsObject());
        Assert.DoesNotContain(Key, result.Error);

        server.BeforeTargetRead = null;
        server.AfterCreate = null;
        server.AfterPatch = null;
        RaiseRouterOutput(server, 55000);
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal(55000, Assert.Single(server.Rows.Values)["model_info"]!["max_output_tokens"]!.GetValue<int>());
        Assert.Equal(55000, OnlyDeploymentState()["written"]!["max_output_tokens"]!.GetValue<int>());
        Assert.Empty(OnlyDeploymentState()["pending"]!.AsObject());
        Assert.Equal(create ? 1 : 0, server.Calls.Count(c => c.Method == "POST"));
    }

    [Fact]
    public void RecoveryKeepsAnExternalClearAfterAnUnverifiedWrite()
    {
        using var server = new Server();
        var row = server.AddFixture();
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        RaiseRouterOutput(server, 60000);
        File.WriteAllText(Path.Combine(cwd, "settings.toml"), "[sync]\nhttp_retries = 0\n");
        server.AfterPatch = () => server.BeforeTargetRead = () => throw new HttpRequestException();
        Assert.Equal(1, Cli(server, "sync", "openrouter").Code);
        row["model_info"]!["max_output_tokens"] = null;
        server.AfterPatch = null;
        server.BeforeTargetRead = null;
        int previous = PatchCount(server);

        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal(previous, PatchCount(server));
        Assert.Null(row["model_info"]!["max_output_tokens"]);
        Assert.Contains("max_output_tokens", OnlyDeploymentState()["overrides"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public void DryRunDoesNotRepairOrAlterStateAndCorruptionFallsBackConservatively()
    {
        using var server = new Server();
        var row = server.AddFixture();
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        string previous = File.ReadAllText(StateFile);
        row["model_info"]!["max_output_tokens"] = null;
        var read = Cli(server, "sync", "openrouter", "--dry-run", "--json");
        Assert.Equal(0, read.Code);
        Assert.Equal(previous, File.ReadAllText(StateFile));
        Assert.Equal("unchanged", JsonNode.Parse(read.Output)![0]!["action"]!.GetValue<string>());

        File.WriteAllText(StateFile, "{ invalid state " + Key);
        row["model_info"]!["supports_vision"] = false;
        var repair = Cli(server, "sync", "openrouter");
        Assert.Equal(0, repair.Code);
        Assert.Contains("ownership state is invalid", repair.Error);
        Assert.DoesNotContain(Key, repair.Error);
        Assert.DoesNotContain(Key, File.ReadAllText(StateFile));
        Assert.Equal(384000, row["model_info"]!["max_output_tokens"]!.GetValue<int>());
        Assert.False(row["model_info"]!["supports_vision"]!.GetValue<bool>());
    }

    [Fact]
    public void ChangedDeploymentIdentityCannotInheritOldOwnership()
    {
        using var server = new Server();
        var row = server.AddFixture();
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        row["model_name"] = "new-manual-alias";
        RaiseRouterOutput(server, 77000);
        int previous = PatchCount(server);
        Assert.Equal(0, Cli(server, "sync", "openrouter").Code);
        Assert.Equal(previous, PatchCount(server));
        Assert.Equal(384000, row["model_info"]!["max_output_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task LockIsExclusiveAcrossProcessesAndAutomaticallyReleased()
    {
        File.WriteAllText(Path.Combine(cwd, "settings.toml"), "[sync]\nlock_timeout_seconds = 0\n");
        var store = new StateStore(SettingsForTest, TimeProvider.System);
        using (var lease = await store.Acquire(wait: false, CancellationToken.None))
        {
            Assert.NotNull(lease);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = cwd,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("sync");
            start.Environment["LITELLM_MANAGEMENT_KEY"] = Key;
            start.Environment["LITELLM_BASE_URL"] = "http://127.0.0.1:1";
            using var child = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await child.WaitForExitAsync(timeout.Token); }
            finally { if (!child.HasExited) child.Kill(); }
            Assert.Equal(1, child.ExitCode);
            Assert.Contains("local state lock is busy", await child.StandardError.ReadToEndAsync());
        }
        Assert.True(File.Exists(Path.Combine(cwd, "data", "sync.lock")));
        using var next = await store.Acquire(wait: false, CancellationToken.None);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task WorkerReusesCatalogAndRefreshesOnNewMissScheduleAndDefinitionChange()
    {
        using var server = new Server();
        server.AddFixture();
        var time = new Clock();
        using var factory = new LogFactory();
        var memory = new MemoryTarget { Layout = "${level} ${message}" };
        var logging = new LoggingConfiguration(factory);
        logging.AddRule(LogLevel.Info, LogLevel.Fatal, memory);
        factory.Configuration = logging;
        using var http = ModelApi.OpenClient(server);
        var settings = SettingsForTest;
        using var worker = new WorkerService(settings, new ModelApi(http, settings, EnvironmentVariable), time, factory.GetLogger("test"));

        await worker.Poll(CancellationToken.None);
        await worker.Poll(CancellationToken.None);
        Assert.Equal(1, CatalogCount(server));
        Assert.Single(memory.Logs, s => s.Contains("Verified metadata updates", StringComparison.Ordinal));
        Assert.Single(memory.Logs, s => s.Contains("Refreshed the openrouter catalog", StringComparison.Ordinal));

        var unknown = server.AddFixture("newly-registered");
        unknown["litellm_params"]!["model"] = "openrouter/unknown/model";
        time.Advance(60);
        await worker.Poll(CancellationToken.None);
        await worker.Poll(CancellationToken.None);
        Assert.Equal(2, CatalogCount(server));

        time.Advance(86400);
        await worker.Poll(CancellationToken.None);
        Assert.Equal(3, CatalogCount(server));

        string dir = Path.Combine(cwd, "providers");
        Directory.CreateDirectory(dir);
        var manifest = JsonNode.Parse(ProviderFiles.BuiltIns()["openrouter"].Unresolved)!;
        manifest["metadata"]!["max_output_tokens"] = JsonNode.Parse("""{"constant":58000}""");
        File.WriteAllText(Path.Combine(dir, "router.json"), manifest.ToJsonString());
        await worker.Poll(CancellationToken.None);
        Assert.Equal(4, CatalogCount(server));
        Assert.Equal(58000, server.Rows.Values.First()["model_info"]!["max_output_tokens"]!.GetValue<int>());

        File.WriteAllText(Path.Combine(dir, "router.json"), """{"id":"openrouter","schemaVersion":100}""");
        await worker.Poll(CancellationToken.None);
        Assert.Equal(4, CatalogCount(server));
    }

    [Fact]
    public async Task WorkerSkipsBusyCycleAndRecoversFromAnUnavailableCatalogAfterCooldown()
    {
        using var server = new Server { RouterStatus = HttpStatusCode.Unauthorized };
        server.AddFixture();
        var time = new Clock();
        var settings = SettingsForTest;
        using var http = ModelApi.OpenClient(server);
        using var factory = new LogFactory();
        using var worker = new WorkerService(settings, new ModelApi(http, settings, EnvironmentVariable), time, factory.GetLogger("test"));
        var store = new StateStore(settings, time);
        using (var lease = await store.Acquire(wait: false, CancellationToken.None))
        {
            Assert.NotNull(lease);
            await worker.Poll(CancellationToken.None);
            Assert.Empty(server.Calls);
        }
        await worker.Poll(CancellationToken.None);
        await worker.Poll(CancellationToken.None);
        Assert.Equal(1, CatalogCount(server));
        Assert.Equal(0, PatchCount(server));

        server.RouterStatus = HttpStatusCode.OK;
        time.Advance(30);
        await worker.Poll(CancellationToken.None);
        Assert.Equal(2, CatalogCount(server));
        Assert.Equal(1, PatchCount(server));
    }

    private JsonObject OnlyDeploymentState()
        => Assert.Single(JsonNode.Parse(File.ReadAllText(StateFile))!["deployments"]!.AsObject()).Value!.AsObject();

    private (int Code, string Output, string Error) Cli(Server handler, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = Program.Run(args, output, error, cwd, EnvironmentVariable, handler);
        return (code, output.ToString(), error.ToString());
    }

    private static int PatchCount(Server server) => server.Calls.Count(x => x.Method == "PATCH");
    private static int CatalogCount(Server server) => server.Calls.Count(x => x.Host == "openrouter.ai");

    private static void RaiseRouterOutput(Server server, int limit)
    {
        var catalog = JsonNode.Parse(Server.Fixture("openrouter-models"))!;
        var model = catalog["data"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == RouterId)!;
        model["top_provider"]!["max_completion_tokens"] = limit;
        server.RouterJson = catalog.ToJsonString();
    }

    private sealed class Clock : TimeProvider
    {
        private long stamp;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => stamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(stamp);
        public void Advance(int seconds) => stamp += seconds;
    }
}
