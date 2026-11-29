namespace Axis.Core.Contracts;

public enum MemoryCategory
{
    Fact,
    Preference,
    Routine,
    Procedure
}

public sealed record MemoryEntry(long Id, MemoryCategory Category, string Content, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

public interface IMemoryStore
{
    MemoryEntry Add(MemoryCategory category, string content);
    IReadOnlyList<MemoryEntry> Search(string query, int limit = 8);
    IReadOnlyList<MemoryEntry> List(int limit = 100);
    MemoryEntry? Update(long id, string content);
    bool Delete(long id);
}
