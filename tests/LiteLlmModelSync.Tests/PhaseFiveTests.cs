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
        Assert.Equal(credentials ? 0 : 2, checks.Count(check => (string?)check!["status"] == "failed"));
        Assert.Equal(4, server.Calls.Count);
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
        Assert.True((int?)Assert.Single(status["deployments"]!.AsArray())!["ownedFields"] > 0);
        Assert.Empty(server.Calls);
        Assert.Equal(before, File.ReadAllText(statePath));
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
