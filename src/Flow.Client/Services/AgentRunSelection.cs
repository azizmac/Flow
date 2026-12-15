namespace Flow.Client.Services;

/// <summary>Выбор для работы с ТЗ. Без явной модели оба параметра берутся из проекта.</summary>
public readonly record struct AgentRunSelection(string? Model, string? Variant);
