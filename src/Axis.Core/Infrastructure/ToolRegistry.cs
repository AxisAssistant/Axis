using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure;

public sealed class ToolRegistry : IToolRegistry
{
    private readonly IReadOnlyDictionary<string, ITool> _tools;

    public ToolRegistry(IEnumerable<ITool> tools)
    {
        var map = new Dictionary<string, ITool>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Definition.Name))
                throw new ArgumentException("Tool names cannot be empty.", nameof(tools));
            if (!map.TryAdd(tool.Definition.Name, tool))
                throw new ArgumentException($"Duplicate tool name '{tool.Definition.Name}'.", nameof(tools));
        }
        _tools = map;
    }

    public bool TryGet(string name, out ITool? tool) => _tools.TryGetValue(name, out tool);
}
