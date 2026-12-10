using Axis.Core.Contracts;

namespace Axis.Core.Infrastructure;

/// <summary>A live tool set shared by the orchestrator and gateway as plugins start and stop.</summary>
public sealed class MutableToolSet : IToolRegistry, IReadOnlyList<ITool>
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ITool> _ordered = [];
    private readonly IReadOnlyList<ITool> _definitionOnlyView;

    public MutableToolSet() => _definitionOnlyView = new DefinitionOnlyCatalog(this);
    public IReadOnlyList<ITool> DefinitionOnlyView => _definitionOnlyView;

    public int Count
    {
        get { lock (_gate) return _ordered.Count; }
    }

    public ITool this[int index]
    {
        get { lock (_gate) return _ordered[index]; }
    }

    public void RegisterRange(IEnumerable<ITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var batch = tools.ToArray();
        lock (_gate)
        {
            var names = new HashSet<string>(_tools.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var tool in batch)
            {
                if (tool is null || string.IsNullOrWhiteSpace(tool.Definition.Name))
                    throw new ArgumentException("Tool names cannot be empty.", nameof(tools));
                if (!names.Add(tool.Definition.Name))
                    throw new ArgumentException($"Duplicate tool name '{tool.Definition.Name}'.", nameof(tools));
            }
            foreach (var tool in batch)
            {
                _tools.Add(tool.Definition.Name, tool);
                _ordered.Add(tool);
            }
        }
    }

    public int RemoveRange(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var removed = 0;
        lock (_gate)
        {
            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_tools.Remove(name, out var tool))
                {
                    _ordered.Remove(tool);
                    removed++;
                }
            }
        }
        return removed;
    }

    public int RemoveRange(IEnumerable<ITool> expectedTools)
    {
        ArgumentNullException.ThrowIfNull(expectedTools);
        var removed = 0;
        lock (_gate)
        {
            foreach (var expected in expectedTools.Distinct<ITool>(ReferenceEqualityComparer.Instance))
            {
                if (_tools.TryGetValue(expected.Definition.Name, out var current) && ReferenceEquals(current, expected))
                {
                    _tools.Remove(expected.Definition.Name);
                    _ordered.Remove(expected);
                    removed++;
                }
            }
        }
        return removed;
    }

    public bool TryGet(string name, out ITool? tool)
    {
        lock (_gate)
            return _tools.TryGetValue(name, out tool);
    }

    public IEnumerator<ITool> GetEnumerator()
    {
        ITool[] snapshot;
        lock (_gate)
            snapshot = _ordered.ToArray();
        return ((IEnumerable<ITool>)snapshot).GetEnumerator();
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class DefinitionOnlyCatalog(MutableToolSet source) : IReadOnlyList<ITool>
    {
        public int Count => source.Count;
        public ITool this[int index] => new DefinitionOnlyTool(source[index].Definition);
        public IEnumerator<ITool> GetEnumerator() => source.Select(tool => (ITool)new DefinitionOnlyTool(tool.Definition)).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class DefinitionOnlyTool(ToolDefinition definition) : ITool
    {
        public ToolDefinition Definition { get; } = definition;
        public Task<ToolResult> InvokeAsync(System.Text.Json.JsonElement arguments, CancellationToken cancellationToken) =>
            Task.FromResult(ToolResult.Failure("gateway_required", "Tools can only be invoked through Axis's execution gateway."));
    }
}
