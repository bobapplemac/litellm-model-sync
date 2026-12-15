using System.Text.Json.Nodes;
using LiteLlmModelSync;
using Server = LiteLlmModelSync.Tests.PhaseTwoTests.Server;

namespace LiteLlmModelSync.Tests;

public sealed class PhaseFiveTests : IDisposable
{
    private const string UpstreamId = "deepseek/deepseek-v4.1-flash-1017";
    private readonly string cwd = Directory.CreateTempSubdirectory("lms-phase5-").FullName;

    public void Dispose() => Directory.Delete(cwd, recursive: true);

    [Fact]
    public void CatalogCommandsWorkWithoutManagementCredentials()
    {
        using var server = new Server();
        var listed = Cli(server, false, "list", "openrouter", "--search", "DEEPSEEK-V4.1", "--json");
        Assert.Equal(0, listed.Code);
        Assert.Contains(JsonNode.Parse(listed.Output)!.AsArray(), row => (string?)row!["id"] == UpstreamId);

        var tested = Cli(server, false, "providers", "test", "openrouter");
        Assert.Equal(0, tested.Code);
        Assert.Contains("eligible models", tested.Output);
        Assert.Equal(2, server.Calls.Count);
        Assert.All(server.Calls, call =>
        {
            Assert.Equal("openrouter.ai", call.Host);
            Assert.Null(call.Authorization);
        });
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void DoctorProbesOnlyReadsAndLabelsWriteChecksUntested(bool credentials, int expectedCode)
    {
        using var server = new Server { Credentials = credentials };
        server.AddFixture();

        var result = Cli(server, true, "doctor", "--json");
        Assert.Equal(expectedCode, result.Code);
        var checks = JsonNode.Parse(result.Output)!.AsArray();
        Assert.Equal(3, checks.Count(check => (string?)check!["status"] == "untested"));
        int enabledProviders = ProviderFiles.BuiltIns().Values.Count(manifest => manifest.Definition.Enabled);
        Assert.Equal(credentials ? 0 : enabledProviders, checks.Count(check => (string?)check!["status"] == "failed"));
        Assert.Equal(2 + enabledProviders, server.Calls.Count);
        Assert.All(server.Calls, call => Assert.Equal("GET", call.Method));
        Assert.Contains(server.Calls, call => call.Path.StartsWith("/model/info?litellm_model_id="));
        Assert.DoesNotContain(PhaseTwoTests.Key, result.Output + result.Error);
        Assert.DoesNotContain("synthetic-provider-secret", result.Output + result.Error);
    }

    [Fact]
    public void StatusReadsVerifiedOwnershipWithoutCheckingTheGatewayOrRewritingState()
    {
        using var server = new Server();
        var empty = Cli(server, false, "status", "--json");
        Assert.Equal(0, empty.Code);
        Assert.Equal(0, (int?)JsonNode.Parse(empty.Output)!["trackedDeployments"]);
        Assert.Empty(server.Calls);
        Assert.Empty(Directory.EnumerateFileSystemEntries(cwd));

        server.AddFixture();
        Assert.Equal(0, Cli(server, true, "sync", "openrouter").Code);
        server.Calls.Clear();
        string statePath = Path.Combine(cwd, "data", "state.json");
        string before = File.ReadAllText(statePath);
        var result = Cli(server, false, "status", "--json");
        Assert.Equal(0, result.Code);
        var status = JsonNode.Parse(result.Output)!;
        Assert.NotNull(status["lastSavedUtc"]);
        var deployment = Assert.Single(status["deployments"]!.AsArray())!.AsObject();
        Assert.True((int?)deployment["ownedFields"] > 0);
        Assert.Equal(TimeSpan.Zero, deployment["lastMetadataSyncUtc"]!.GetValue<DateTimeOffset>().Offset);
        Assert.Empty(server.Calls);
        Assert.Equal(before, File.ReadAllText(statePath));
    }

    [Fact]
    public void StatusLeavesOlderStateUnknownAndPreservesTheLastVerifiedWrite()
    {
        using var server = new Server();
        var deployment = server.AddFixture();
        Assert.Equal(0, Cli(server, true, "sync", "openrouter").Code);

        // Simulate a state file written before per-deployment timestamps were available.
        string statePath = Path.Combine(cwd, "data", "state.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!;
        var stored = Assert.Single(state["deployments"]!.AsObject()).Value!.AsObject();
        Assert.True(stored.Remove("lastMetadataSyncUtc"));
        File.WriteAllText(statePath, state.ToJsonString());
        var oldStatus = DeploymentStatus(server);
        Assert.True(oldStatus.ContainsKey("lastMetadataSyncUtc"));
        Assert.Null(oldStatus["lastMetadataSyncUtc"]);
        Assert.True((int?)oldStatus["ownedFields"] > 0);

        deployment["model_info"]!["max_input_tokens"] = 100;
        Assert.Equal(0, Cli(server, true, "sync", "openrouter", "--force", "--dry-run").Code);
        Assert.Null(DeploymentStatus(server)["lastMetadataSyncUtc"]);

        server.CommitPatch = false;
        Assert.Equal(1, Cli(server, true, "sync", "openrouter", "--force").Code);
        Assert.Null(DeploymentStatus(server)["lastMetadataSyncUtc"]);

        server.CommitPatch = true;
        Assert.Equal(0, Cli(server, true, "sync", "openrouter", "--force").Code);
        string writtenAt = DeploymentStatus(server)["lastMetadataSyncUtc"]!.GetValue<string>();
        Assert.Equal(0, Cli(server, true, "sync", "openrouter").Code);
        Assert.Equal(writtenAt, DeploymentStatus(server)["lastMetadataSyncUtc"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StatusRecordsVerifiedCreationWithAcknowledgedMetadata(bool acknowledgementLost)
    {
        using var server = new Server { CreateFailure = acknowledgementLost };
        Assert.Equal(0, Cli(server, true, "add", "openrouter", UpstreamId).Code);
        Assert.Equal(acknowledgementLost, DeploymentStatus(server)["lastMetadataSyncUtc"] is null);
    }

    private JsonObject DeploymentStatus(Server server)
    {
        var result = Cli(server, false, "status", "--json");
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        return Assert.Single(JsonNode.Parse(result.Output)!["deployments"]!.AsArray())!.AsObject();
    }

    private (int Code, string Output, string Error) Cli(Server handler, bool provideKey, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = Program.Run(args, output, error, cwd,
            name => provideKey && name == "LITELLM_MANAGEMENT_KEY" ? PhaseTwoTests.Key : null, handler);
        return (code, output.ToString(), error.ToString());
    }
}
