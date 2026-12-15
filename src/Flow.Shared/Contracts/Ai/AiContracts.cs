using System.Text.Json.Serialization;
using Flow.Shared.Contracts.Agents;

namespace Flow.Shared.Contracts.Ai;

public sealed record AiChatRequest(Guid BoardId, string Message, Guid? SessionId = null, Guid? TaskId = null,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AgentMode>))] AgentMode? ExpectedMode = null);

public sealed record AiChatResponse(Guid SessionId, string Answer);

public sealed record AiMemoryRequest(Guid BoardId, string Scope, IReadOnlyList<AiMemoryOperation> Operations, Guid? TaskId = null);
public sealed record AiMemoryOperation(string Op, Guid? Id = null, string? Content = null, string? Category = null);
public sealed record AiMemoryItem(Guid Id, string Content, string Category, int CharWeight);
public sealed record AiMemoryResponse(IReadOnlyList<AiMemoryItem> Entries, int Used, int Budget);

public sealed record AiMessageResponse(int Sequence, string Role, string Content, DateTime CreatedAt);
public sealed record AiSummaryResponse(int Through, string Text, int TokensSaved);
public sealed record AiSessionResponse(Guid SessionId, Guid? TaskId, int MessageCount,
    IReadOnlyList<AiMessageResponse> Messages, IReadOnlyList<AiSummaryResponse> Summaries);
