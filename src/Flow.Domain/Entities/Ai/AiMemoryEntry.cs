namespace Flow.Domain.Entities.Ai;

public enum MemoryScope { Global, User, Board, Task }
public enum MemoryCategory { User, Environment, Convention, Lesson }

public sealed class AiMemoryEntry
{
    public const int Budget = 4000;
    public const int MaxLength = 500;
    private AiMemoryEntry() { }

    public Guid Id { get; private set; }
    public Guid ActorId { get; private set; }
    public Guid BoardId { get; private set; }
    public Guid? TaskId { get; private set; }
    public MemoryScope Scope { get; private set; }
    public MemoryCategory Category { get; private set; }
    public string Content { get; private set; } = null!;
    public int CharWeight { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    public static AiMemoryEntry Create(Guid actorId, Guid boardId, Guid? taskId, MemoryScope scope,
        string content, MemoryCategory category)
    {
        if (actorId == Guid.Empty || boardId == Guid.Empty || !Enum.IsDefined(scope) ||
            taskId == Guid.Empty || (scope == MemoryScope.Task) != taskId.HasValue)
            throw new ArgumentException("Для памяти задачи нужен taskId. Для других областей не передавайте taskId.");
        var entry = new AiMemoryEntry
        {
            Id = Guid.NewGuid(), ActorId = actorId, BoardId = boardId, TaskId = taskId, Scope = scope,
            CreatedAt = DateTime.UtcNow
        };
        entry.Replace(content, category);
        return entry;
    }

    public void Replace(string content, MemoryCategory category)
    {
        if (!Enum.IsDefined(category) || string.IsNullOrWhiteSpace(content) || content.Trim().Length > MaxLength ||
            content.Contains('\0'))
            throw new ArgumentException("Укажите категорию и факт длиной от 1 до 500 символов.");
        Content = content.Trim();
        CharWeight = Content.Length;
        Category = category;
        UpdatedAt = DateTime.UtcNow;
    }
}
