namespace Flow.Domain.Entities;

/// <summary>Профиль OpenCode для проекта. Идентификаторы моделей и доступ к ним настраиваются на сервере.</summary>
public enum AgentMode
{
    Local = 0,
    Subscription = 1
}

/// <summary>Без явного выбора проект следует серверной настройке своего режима.</summary>
public sealed record AgentProfile(AgentMode Mode, string? Model = null, string? Variant = null)
{
    public const int ModelMaxLength = 256;
    public const int VariantMaxLength = 64;

    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
            throw new ArgumentException("Неизвестный режим OpenCode.");
        if (Model is not null && (Model.Length > ModelMaxLength || Model.IndexOf('/') <= 0 ||
            Model.EndsWith('/') || Model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
            throw new ArgumentException("Некорректное имя модели OpenCode.");
        if (Variant is not null && (Model is null || Variant.Length is 0 or > VariantMaxLength ||
            Variant.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
            throw new ArgumentException("Выберите уровень рассуждения для конкретной модели.");
    }
}
