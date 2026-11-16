using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Homebase.Core;

namespace Homebase.Host.Mcp;

/// <summary>
/// Minimal MCP server (streamable-HTTP transport, JSON responses only) bound to localhost and protected
/// by a random bearer token, serving the calendar tools to the Claude session. Adapted from CodeShift's
/// McpServer.
/// </summary>
public sealed class McpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Dictionary<string, ToolDef> _tools;
    private readonly CancellationTokenSource _cts = new();

    public string Url { get; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    /// <summary>Raised after every tool call: tool name and whether it failed.</summary>
    public event Action<string, bool>? ToolCalled;

    public McpServer(IEnumerable<ToolDef> tools)
    {
        _tools = tools.ToDictionary(t => t.Name);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Url = $"http://127.0.0.1:{port}/mcp";
        _listener.Prefixes.Add(Url + "/");
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    /// <summary>JSON for <c>claude --mcp-config</c>.</summary>
    public string BuildClientConfig(string serverName) =>
        new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [serverName] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = Url + "/",
                    ["headers"] = new JsonObject { ["Authorization"] = $"Bearer {Token}" },
                },
            },
        }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx)
    {
        try
        {
            var auth = ctx.Request.Headers["Authorization"] ?? "";
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth), Encoding.UTF8.GetBytes($"Bearer {Token}")))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            if (ctx.Request.HttpMethod != "POST") { ctx.Response.StatusCode = 405; return; }

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var request = JsonNode.Parse(body) as JsonObject;
            var id = request?["id"];
            var method = request?["method"]?.GetValue<string>();

            if (id is null) { ctx.Response.StatusCode = 202; return; } // notification

            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            try
            {
                reply["result"] = Dispatch(method, request?["params"] as JsonObject);
            }
            catch (Exception ex)
            {
                reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
            }

            var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        catch
        {
            // Client went away or sent a malformed request.
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private JsonNode Dispatch(string? method, JsonObject? p)
    {
        switch (method)
        {
            case "initialize":
                return new JsonObject
                {
                    ["protocolVersion"] = p?["protocolVersion"]?.GetValue<string>() ?? "2025-03-26",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "homebase", ["version"] = "0.1.0" },
                    ["instructions"] = "Family calendar tools. Call get_context first. Writes become proposals the user reviews.",
                };
            case "ping":
                return new JsonObject();
            case "tools/list":
                return new JsonObject
                {
                    ["tools"] = new JsonArray(_tools.Values.Select(t => (JsonNode)new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["inputSchema"] = t.InputSchema.DeepClone(),
                    }).ToArray()),
                };
            case "tools/call":
                var (text, isError) = Call(p?["name"]?.GetValue<string>(), p?["arguments"] as JsonObject);
                return ToolResult(text, isError);
            default:
                throw new InvalidOperationException($"Method '{method}' not supported.");
        }
    }

    /// <summary>The tools, for clients that call them directly (the API-based assistant in the browser).</summary>
    public IEnumerable<ToolDef> Tools => _tools.Values;

    /// <summary>Runs a tool. Bad input and store errors come back as an error result for Claude to read.</summary>
    public (string Text, bool IsError) Call(string? name, JsonObject? arguments)
    {
        if (name is null || !_tools.TryGetValue(name, out var tool)) throw new InvalidOperationException($"Unknown tool '{name}'.");
        try
        {
            var text = tool.Handler(arguments ?? new JsonObject());
            ToolCalled?.Invoke(name, false);
            return (text, false);
        }
        catch (Exception ex) when (ex is StoreException or InvalidOperationException or FormatException or System.Text.Json.JsonException or ArgumentException or KeyNotFoundException)
        {
            ToolCalled?.Invoke(name, true);
            return (ex.Message, true);
        }
    }

    private static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Close(); } catch { }
    }
}
