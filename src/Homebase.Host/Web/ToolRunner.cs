using System.Text.Json.Nodes;
using Homebase.Core;

namespace Homebase.Host.Web;

/// <summary>Runs the calendar tools for the assistant, which calls them through <c>/api/assistant/tools</c>.</summary>
public sealed class ToolRunner(IEnumerable<ToolDef> tools)
{
    private readonly Dictionary<string, ToolDef> _tools = tools.ToDictionary(t => t.Name);

    public IEnumerable<ToolDef> Tools => _tools.Values;

    public bool Has(string name) => _tools.ContainsKey(name);

    /// <summary>Runs a tool. Bad input and store errors come back as an error result for Claude to read.</summary>
    public (string Text, bool IsError) Call(string name, JsonObject? arguments)
    {
        if (!_tools.TryGetValue(name, out var tool)) throw new InvalidOperationException($"Unknown tool '{name}'.");
        try
        {
            return (tool.Handler(arguments ?? new JsonObject()), false);
        }
        catch (Exception ex) when (ex is StoreException or InvalidOperationException or FormatException or System.Text.Json.JsonException or ArgumentException or KeyNotFoundException)
        {
            return (ex.Message, true);
        }
    }
}
