using System.Text.Json;
using DependencyIntelligence.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;

namespace DependencyIntelligence.McpServer;

/// <summary>
/// Serves <see cref="DependencyIntelligenceMcpTools"/> over the MCP Streamable HTTP transport, so standard MCP clients can connect.
/// </summary>
public static class McpProtocolExtensions
{
    private const string Instructions =
        "Explains how risky it is to upgrade a dependency. Only packages in the knowledge graph can be scored; use dependency_search to see "
        + "what it contains. When you report a risk level, also give the reasons (RiskFactors and the largest component risks). "
        + Disclaimer.Long;

    private static readonly List<Tool> Tools = DependencyIntelligenceMcpTools.GetManifest().Tools.Select(tool => new Tool
    {
        Name = tool.Name,
        Description = tool.Description,
        InputSchema = JsonSerializer.SerializeToElement(tool.InputSchema),
        Annotations = new ToolAnnotations { ReadOnlyHint = tool.ReadOnly, DestructiveHint = false }
    }).ToList();

    /// <summary>Registers the tools and the MCP server. Map it with <c>app.MapMcp("/mcp")</c>.</summary>
    public static IServiceCollection AddDependencyIntelligenceMcp(this IServiceCollection services)
    {
        services.AddSingleton<DependencyIntelligenceMcpTools>();
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "dependency-intelligence",
                    Title = "Dependency Intelligence",
                    Version = typeof(McpProtocolExtensions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"
                };
                options.ServerInstructions = Instructions;
            })
            .WithHttpTransport(options => options.Stateless = true) // the tools keep nothing per client
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }))
            .WithCallToolHandler(async (request, _) =>
            {
                var tools = request.Services!.GetRequiredService<DependencyIntelligenceMcpTools>();
                var arguments = JsonSerializer.SerializeToElement(request.Params!.Arguments ?? new Dictionary<string, JsonElement>());
                var result = await tools.ExecuteToolAsync(request.Params.Name, arguments);
                return new CallToolResult
                {
                    IsError = result.IsError,
                    Content = [new TextContentBlock { Text = result.Content }, new TextContentBlock { Text = result.Notice }]
                };
            });
        return services;
    }

    /// <summary>
    /// Rejects browser requests to <c>/mcp</c> from other sites, as the MCP specification requires. A web page could otherwise reach a
    /// server on the user's machine through DNS rebinding. MCP clients that are not browsers send no Origin header and are not affected.
    /// </summary>
    /// <param name="allowedOrigins">Origins to accept besides localhost, such as <c>https://tools.example.com</c>.</param>
    public static IApplicationBuilder UseMcpOriginCheck(this IApplicationBuilder app, IReadOnlyCollection<string> allowedOrigins)
        => app.Use((context, next) =>
        {
            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length == 0 || !context.Request.Path.StartsWithSegments("/mcp") || IsAllowed(origin, allowedOrigins))
                return next(context);

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });

    // The Host header is not compared: under DNS rebinding it matches the attacker's origin
    private static bool IsAllowed(string origin, IReadOnlyCollection<string> allowedOrigins)
        => (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri is { Scheme: "http" or "https", IsLoopback: true })
           || allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
}
