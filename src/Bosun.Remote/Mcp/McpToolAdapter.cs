using System.Text.Json;
using Bosun.Remote.Tools;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace Bosun.Remote.Mcp;

/// <summary>
/// Maps a <see cref="ToolRegistry"/> onto the MCP SDK's tools/list and tools/call (ADR-024). The
/// registry stays the single list of what the remote surface can do; nothing here adds a tool.
/// </summary>
internal sealed class McpToolAdapter
{
    /// <summary>What a caller sees when a tool throws. The exception goes to the log, not the wire.</summary>
    public const string GenericFailureText = "The tool failed unexpectedly. See the Bosun log.";

    private readonly ToolRegistry _registry;
    private readonly ILogger _logger;

    public McpToolAdapter(ToolRegistry registry, ILogger logger)
    {
        _registry = registry;
        _logger = logger;
    }

    public ListToolsResult List()
    {
        var tools = new List<Tool>(_registry.Tools.Count);
        foreach (var tool in _registry.Tools)
        {
            tools.Add(new Tool
            {
                Name = tool.Name,
                Description = tool.Description,
                InputSchema = tool.InputSchema.Clone(),
            });
        }

        return new ListToolsResult { Tools = tools };
    }

    public async ValueTask<CallToolResult> CallAsync(CallToolRequestParams? request, CancellationToken cancellationToken)
    {
        var name = request?.Name;

        // The registry wants a JSON object; MCP lets a caller omit "arguments" for a tool with none.
        var arguments = request?.Arguments is { Count: > 0 } supplied
            ? JsonSerializer.SerializeToElement(supplied)
            : JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement>());

        ToolResult result;
        try
        {
            result = await _registry.InvokeAsync(name, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remote tool {Tool} threw.", name);
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = GenericFailureText }],
            };
        }

        var mapped = new CallToolResult
        {
            IsError = result.IsError,
            Content = [new TextContentBlock { Text = result.Text }],
        };
        if (result.StructuredContent is { } structured)
        {
            mapped.StructuredContent = JsonSerializer.SerializeToElement(structured);
        }

        return mapped;
    }
}
