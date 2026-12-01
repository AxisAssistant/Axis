using System.Collections.Concurrent;
using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure;

public sealed class ToolRegistry : IToolRegistry
{
    private readonly ConcurrentDictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);

    public ToolRegistry(IEnumerable<ITool> tools)
    {
        foreach (var tool in tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Definition.Name))
                throw new ArgumentException("Tool names cannot be empty.", nameof(tools));
            if (!_tools.TryAdd(tool.Definition.Name, tool))
                throw new ArgumentException($"Duplicate tool name '{tool.Definition.Name}'.", nameof(tools));
        }
    }

    public bool TryGet(string name, out ITool? tool) => _tools.TryGetValue(name, out tool);

    public void Register(ITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool.Definition.Name);
        if (!_tools.TryAdd(tool.Definition.Name, tool))
            throw new InvalidOperationException($"A tool named '{tool.Definition.Name}' is already registered.");
    }

    public bool Unregister(string name) => _tools.TryRemove(name, out _);
}
