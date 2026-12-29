using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DependencyIntelligence.Api;
using DependencyIntelligence.Core;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.McpServer;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace DependencyIntelligence.Tests;

/// <summary>
/// Connects the MCP SDK's own client to the API in memory, so the tests cover the protocol and not only the tools.
/// </summary>
public sealed class McpProtocolTests : IAsyncLifetime
{
    private readonly WebApplicationFactory<GraphSnapshotSaver> _factory = new WebApplicationFactory<GraphSnapshotSaver>()
        .WithWebHostBuilder(builder => builder
            .UseSetting("DependencyIntelligence:GraphStoragePath", "")
            .UseSetting("DependencyIntelligence:SeedDemoData", "false")
            .UseSetting("DependencyIntelligence:ApiDiffEnabled", "false")
            .UseSetting("DependencyIntelligence:McpAllowedOrigins:0", "https://tools.example.com"));

    private HttpClient _http = null!;
    private McpClient _client = null!;

    public async Task InitializeAsync()
    {
        _http = _factory.CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            _http, loggerFactory: null, ownsHttpClient: false);
        _client = await McpClient.CreateAsync(transport);

        // An ecosystem without vulnerability data, so scoring makes no network call
        await _factory.Services.GetRequiredService<IKnowledgeGraphService>().AddNodeAsync(new DependencyNode
        {
            Id = "conan:zlib@1.2.0", Name = "zlib", Version = "1.2.0", Ecosystem = "Conan", LastUpdated = DateTimeOffset.UtcNow
        });
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        _http.Dispose();
        await _factory.DisposeAsync();
    }

    private static string TextOf(CallToolResult result, int block = 0)
        => result.Content[block].Should().BeOfType<TextContentBlock>().Subject.Text;

    [Fact]
    public async Task Client_ConnectsAndSeesEveryTool()
    {
        var tools = await _client.ListToolsAsync();

        _client.ServerInfo!.Name.Should().Be("dependency-intelligence");
        _client.ServerInstructions.Should().Contain("dependency_search").And.Contain(Disclaimer.Long);
        tools.Select(t => t.Name).Should().BeEquivalentTo(DependencyIntelligenceMcpTools.GetManifest().Tools.Select(t => t.Name));
        var riskCheck = tools.Single(t => t.Name == "dependency_risk_check").ProtocolTool;
        riskCheck.InputSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().Equal("packageId", "targetVersion");
        tools.Where(t => t.ProtocolTool.Annotations?.ReadOnlyHint != true).Select(t => t.Name).Should().Equal("rollout_plan_create");
    }

    [Fact]
    public async Task RiskCheck_ReturnsTheReasoningAndTheNotice()
    {
        var result = await _client.CallToolAsync("dependency_risk_check",
            new Dictionary<string, object?> { ["packageId"] = "zlib", ["targetVersion"] = "2.0.0" });

        result.IsError.Should().NotBe(true);
        var risk = JsonSerializer.Deserialize<JsonElement>(TextOf(result));
        risk.GetProperty("RiskFactors").EnumerateArray().Select(f => f.GetString()).Should().Contain("Major version bump detected");
        risk.GetProperty("Weights").GetProperty("BreakingChange").GetDouble().Should().BeGreaterThan(0);
        TextOf(result, block: 1).Should().Be(Disclaimer.Short);
    }

    [Fact]
    public async Task Agent_CanSearchCheckAndPlan_AcrossSeparateCalls()
    {
        async Task<JsonElement> CallAsync(string tool, Dictionary<string, object?>? arguments = null)
        {
            var result = await _client.CallToolAsync(tool, arguments);
            result.IsError.Should().NotBe(true, TextOf(result));
            return JsonSerializer.Deserialize<JsonElement>(TextOf(result));
        }

        var found = await CallAsync("dependency_search", new() { ["query"] = "zli" });
        var packageId = found.EnumerateArray().Should().ContainSingle().Subject.GetProperty("Id").GetString();
        var risk = await CallAsync("dependency_risk_check", new() { ["packageId"] = packageId, ["targetVersion"] = "2.0.0" });
        var history = await CallAsync("dependency_risk_history", new() { ["packageId"] = packageId, ["count"] = 5 });
        var plan = await CallAsync("rollout_plan_create", new() { ["packageId"] = packageId, ["targetVersion"] = "2.0.0", ["strategy"] = "Canary" });
        var active = await CallAsync("rollout_status");

        history.EnumerateArray().Should().ContainSingle().Which.GetProperty("Id").GetString().Should().Be(risk.GetProperty("Id").GetString());
        plan.GetProperty("Strategy").GetString().Should().Be("Canary");
        active.EnumerateArray().Should().ContainSingle().Which.GetProperty("Id").GetString().Should().Be(plan.GetProperty("Id").GetString());
    }

    // The same requests as in DependencyIntelligence.Api.http, for each protocol version that clients in use may ask for
    [Theory]
    [InlineData("2024-11-05")]
    [InlineData("2025-03-26")]
    [InlineData("2025-06-18")]
    public async Task RawJsonRpc_WorksWithOlderProtocolVersions(string protocolVersion)
    {
        async Task<JsonElement> SendAsync(string method, object parameters)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters })
            };
            request.Headers.Add("Accept", "application/json, text/event-stream");
            if (method != "initialize") request.Headers.Add("MCP-Protocol-Version", protocolVersion);

            var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var data = body.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal));
            return JsonSerializer.Deserialize<JsonElement>(data["data: ".Length..]).GetProperty("result");
        }

        var server = await SendAsync("initialize", new { protocolVersion, capabilities = new { }, clientInfo = new { name = "test", version = "1.0" } });
        var list = await SendAsync("tools/list", new { });
        var call = await SendAsync("tools/call", new { name = "dependency_risk_check", arguments = new { packageId = "zlib", targetVersion = "2.0.0" } });

        server.GetProperty("protocolVersion").GetString().Should().Be(protocolVersion);
        list.GetProperty("tools").GetArrayLength().Should().Be(DependencyIntelligenceMcpTools.GetManifest().Tools.Count);
        call.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("Major version bump detected");
    }

    [Fact]
    public async Task MistakesByTheAgent_AreToolErrorsThatSayWhatToFix()
    {
        async Task<string> ErrorOfAsync(string tool, Dictionary<string, object?>? arguments)
        {
            var result = await _client.CallToolAsync(tool, arguments);
            result.IsError.Should().BeTrue();
            return TextOf(result);
        }

        (await ErrorOfAsync("dependency_risk_check", new() { ["packageId"] = "left-pad", ["targetVersion"] = "2.0.0" })).Should().Contain("not in the knowledge graph");
        (await ErrorOfAsync("dependency_risk_check", new() { ["packageId"] = "zlib" })).Should().Be("Argument 'targetVersion' is required.");
        (await ErrorOfAsync("dependency_risk_check", new() { ["packageId"] = "zlib", ["targetVersion"] = 2 })).Should().Be("Argument 'targetVersion' must be a string.");
        (await ErrorOfAsync("dependency_search", null)).Should().Be("Argument 'query' is required.");
        (await ErrorOfAsync("no_such_tool", null)).Should().Contain("Unknown tool");
    }

    [Fact]
    public async Task PlainHttp_ReportsAMissingArgumentAsABadRequest()
    {
        var response = await _http.PostAsJsonAsync("/mcp/tools/dependency_risk_check/execute", new { packageId = "zlib" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("is required");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://localhost:3000", true)]
    [InlineData("http://127.0.0.1:6274", true)]
    [InlineData("https://tools.example.com", true)]
    [InlineData("https://evil.example", false)]
    [InlineData("http://localhost.evil.example", false)]
    [InlineData("null", false)]
    public async Task BrowserRequests_AreOnlyAcceptedFromLocalhostAndAllowedOrigins(string? origin, bool accepted)
    {
        foreach (var (method, path) in new[] { (HttpMethod.Post, "/mcp"), (HttpMethod.Get, "/mcp/tools") })
        {
            using var request = new HttpRequestMessage(method, path);
            if (origin is not null) request.Headers.Add("Origin", origin);

            var response = await _http.SendAsync(request);

            (response.StatusCode != HttpStatusCode.Forbidden).Should().Be(accepted, "{0} was sent to {1}", origin, path);
        }
    }

    [Fact]
    public async Task OriginCheck_DoesNotAffectTheRestApi()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", "https://evil.example");

        (await _http.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
