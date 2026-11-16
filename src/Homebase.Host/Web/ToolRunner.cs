using System.Text.Json.Nodes;
using Homebase.Core;

namespace Homebase.Host.Web;

/// <summary>Runs the calendar tools for the assistant, which calls them through <c>/api/assistant/tools</c>.</summary>
public sealed class ToolRunner(IEnumerable<ToolDef> tools)
{
    private readonly Dictionary<string, ToolDef> _tools = tools.ToDictionary(t => t.Name);

    /// <summary>Raised after every tool call: tool name and whether it failed.</summary>
    public event Action<string, bool>? ToolCalled;

    public IEnumerable<ToolDef> Tools => _tools.Values;

    public bool Has(string name) => _tools.ContainsKey(name);

    /// <summary>Runs a tool. Bad input and store errors come back as an error result for Claude to read.</summary>
    public (string Text, bool IsError) Call(string name, JsonObject? arguments)
    {
        if (!_tools.TryGetValue(name, out var tool)) throw new InvalidOperationException($"Unknown tool '{name}'.");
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
}
