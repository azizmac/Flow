namespace Flow.Domain.Entities.Ai;

/// <summary>Неизменяемое содержимое одной сохранённой версии. Номер растёт внутри документа.</summary>
public sealed class AiSpec
{
    private AiSpec() { }

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid BoardId { get; private set; }
    public Guid ActorId { get; private set; }
    public Guid? ParentId { get; private set; }
    public int Version { get; private set; }
    public string Title { get; private set; } = null!;
    public string Markdown { get; private set; } = null!;
    public string Sources { get; private set; } = null!;
    public string Remarks { get; private set; } = null!;
    public string Model { get; private set; } = null!;
    public string Template { get; private set; } = null!;
    public DateTime CreatedAt { get; private set; }

    public static AiSpec Save(Guid id, Guid boardId, Guid actorId, AiSpec? parent, string title,
        string markdown, string sources, string remarks, string model, string template)
    {
        if (parent is not null && (parent.BoardId != boardId || parent.ActorId != actorId))
            throw new InvalidOperationException("Другая область документа.");
        ArgumentException.ThrowIfNullOrWhiteSpace(markdown);
        return new AiSpec
        {
            Id = id, DocumentId = parent?.DocumentId ?? id, BoardId = boardId, ActorId = actorId,
            ParentId = parent?.Id, Version = (parent?.Version ?? 0) + 1, Title = title,
            Markdown = markdown, Sources = sources, Remarks = remarks, CreatedAt = DateTime.UtcNow,
            Model = model, Template = template
        };
    }
}

public enum AiPlanState { Reviewed, Superseded, Applied }

public sealed class AiPlan
{
    private AiPlan() { }

    public Guid Id { get; private set; }
    public Guid SpecId { get; private set; }
    public string Items { get; private set; } = null!;
    public string Model { get; private set; } = null!;
    public string Template { get; private set; } = null!;
    public DateTime CreatedAt { get; private set; }
    public AiPlanState State { get; private set; }

    public static AiPlan Review(Guid specId, string items, string model, string template) => new()
    {
        Id = Guid.NewGuid(), SpecId = specId, Items = items, Model = model, Template = template,
        State = AiPlanState.Reviewed, CreatedAt = DateTime.UtcNow
    };

    public void Supersede()
    {
        if (State == AiPlanState.Reviewed) State = AiPlanState.Superseded;
    }

    public AiPlanApplication Confirm(Guid actorId, Guid boardId, Guid operationId, string hash, string result)
    {
        if (State != AiPlanState.Reviewed || operationId == Guid.Empty)
            throw new InvalidOperationException("План недоступен для подтверждения.");
        State = AiPlanState.Applied;
        return new AiPlanApplication(Id, actorId, boardId, operationId, hash, result);
    }
}

/// <summary>Квитанция подтверждения. Содержит соответствие пунктов созданным задачам.</summary>
public sealed class AiPlanApplication
{
    private AiPlanApplication() { }

    internal AiPlanApplication(Guid planId, Guid actorId, Guid boardId, Guid operationId, string hash, string result)
    {
        PlanId = planId;
        ActorId = actorId;
        BoardId = boardId;
        OperationId = operationId;
        SelectionHash = hash;
        Result = result;
        CreatedAt = DateTime.UtcNow;
    }

    public Guid PlanId { get; private set; }
    public Guid ActorId { get; private set; }
    public Guid BoardId { get; private set; }
    public Guid OperationId { get; private set; }
    public string SelectionHash { get; private set; } = null!;
    public string Result { get; private set; } = null!;
    public DateTime CreatedAt { get; private set; }
}
