namespace Flow.Domain.Entities.Ai;

/// <summary>Диалог Flow. Внешняя сессия модели не определяет права и не используется как ключ.</summary>
public sealed class AiSession
{
    private AiSession() { }
    public Guid Id { get; private set; }
    public Guid ActorId { get; private set; }
    public Guid BoardId { get; private set; }
    public Guid? TaskId { get; private set; }
    public int TokenBudget { get; private set; }
    public int MessageCount { get; private set; }
    public int CompactedThrough { get; private set; }
    public DateTime CreatedAt { get; private set; }

    public static AiSession Create(Guid actorId, Guid boardId, Guid? taskId)
    {
        if (actorId == Guid.Empty || boardId == Guid.Empty || taskId == Guid.Empty)
            throw new ArgumentException("Неверная область диалога.");
        return new AiSession
        {
            Id = Guid.NewGuid(), ActorId = actorId, BoardId = boardId, TaskId = taskId,
            TokenBudget = 2048, CreatedAt = DateTime.UtcNow
        };
    }

    public (AiMessage Question, AiMessage Answer) Append(string question, string answer)
    {
        var first = AiMessage.Create(Id, MessageCount + 1, "user", question);
        var second = AiMessage.Create(Id, MessageCount + 2, "assistant", answer);
        MessageCount += 2;
        return (first, second);
    }

    public AiSummary Summarize(int through, string text, int saved)
    {
        if (through <= CompactedThrough || through > MessageCount || through % 2 != 0 ||
            string.IsNullOrWhiteSpace(text) || saved < 0)
            throw new ArgumentException("Сводка должна покрывать целые пары сообщений по порядку.");
        CompactedThrough = through;
        return AiSummary.Create(Id, through, text, saved);
    }
}

public sealed class AiMessage
{
    private AiMessage() { }
    public Guid SessionId { get; private set; }
    public int Sequence { get; private set; }
    public string Role { get; private set; } = null!;
    public string Content { get; private set; } = null!;
    public int Tokens { get; private set; }
    public DateTime CreatedAt { get; private set; }

    // Консервативная эвристика для окна истории. Не используется для тарификации.
    public static int EstimateTokens(string text) => 4 + (text.Length + 2) / 3;

    internal static AiMessage Create(Guid sessionId, int sequence, string role, string content)
    {
        if (string.IsNullOrWhiteSpace(content) || content.Contains('\0'))
            throw new ArgumentException("Сообщение пустое или содержит недопустимый символ.");
        return new AiMessage
        {
            SessionId = sessionId, Sequence = sequence, Role = role, Content = content,
            Tokens = EstimateTokens(content), CreatedAt = DateTime.UtcNow
        };
    }
}

/// <summary>Накопительная сводка сообщений 1…Through. Старые сводки и сообщения сохраняются.</summary>
public sealed class AiSummary
{
    private AiSummary() { }
    public Guid SessionId { get; private set; }
    public int Through { get; private set; }
    public string Text { get; private set; } = null!;
    public int TokensSaved { get; private set; }
    public DateTime CreatedAt { get; private set; }

    internal static AiSummary Create(Guid sessionId, int through, string text, int saved) => new()
    {
        SessionId = sessionId, Through = through, Text = text, TokensSaved = saved, CreatedAt = DateTime.UtcNow
    };
}
