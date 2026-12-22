namespace Axis.Platform.MacOS;

/// <summary>Breadth-first walk of an accessibility tree, bounded so a large or cyclic tree cannot run away.</summary>
internal static class AccessibilityTree
{
    /// <param name="MaxResults">Described elements to return.</param>
    /// <param name="MaxVisited">Elements to describe, including those that yield no result.</param>
    /// <param name="MaxDepth">Levels below the root.</param>
    internal sealed record Limits(int MaxResults, int MaxVisited, int MaxDepth);

    /// <summary>
    /// Collects what <paramref name="describe"/> returns for the descendants of <paramref name="root"/>.
    /// A null description skips that element but still walks its children: controls usually sit inside
    /// unnamed containers. <paramref name="children"/> gets the most children it may return, so an
    /// application cannot make the walk hold far more elements than it visits. When a limit is reached or time runs out, the results so far are returned.
    /// </summary>
    internal static List<TResult> Collect<TNode, TResult>(TNode root, Func<TNode, int, IReadOnlyList<TNode>> children,
        Func<TNode, TResult?> describe, Limits limits, Func<bool> outOfTime, CancellationToken token)
        where TResult : class
    {
        var results = new List<TResult>();
        var pending = new Queue<(TNode Node, int Depth)>();
        pending.Enqueue((root, 0));
        int visited = 0;
        while (pending.TryDequeue(out var parent))
        {
            if (parent.Depth >= limits.MaxDepth) continue;
            token.ThrowIfCancellationRequested();
            if (visited >= limits.MaxVisited || outOfTime()) return results;
            foreach (TNode child in children(parent.Node, limits.MaxVisited - visited))
            {
                token.ThrowIfCancellationRequested();
                if (visited >= limits.MaxVisited || results.Count >= limits.MaxResults || outOfTime()) return results;
                visited++;
                if (describe(child) is { } result) results.Add(result);
                pending.Enqueue((child, parent.Depth + 1));
            }
        }
        return results;
    }
}
