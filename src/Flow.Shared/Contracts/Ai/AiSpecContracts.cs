using System.Text.Json.Serialization;
using Flow.Shared.Contracts.Agents;

namespace Flow.Shared.Contracts.Ai;

public sealed record AiDraftRequest(Guid BoardId, string Question, Guid? ParentId = null, string? DraftToken = null,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AgentMode>))] AgentMode? ExpectedMode = null,
    string? Model = null, string? Variant = null);
public sealed record AiSpecSource(string Key, string Title, string Revision, string? Url);
public sealed record AiDraftResponse(string Markdown, IReadOnlyList<AiSpecSource> Sources,
    IReadOnlyList<string> Remarks, int Iteration, string DraftToken);
public sealed record AiSaveRequest(Guid BoardId, string DraftToken);
public sealed record AiSpecResponse(Guid Id, Guid BoardId, int Version, Guid? ParentId, DateTime CreatedAt,
    string Markdown, IReadOnlyList<AiSpecSource> Sources, IReadOnlyList<string> Remarks, AgentMode Mode);
public sealed record AiSpecSummary(Guid Id, int Version, Guid? ParentId, DateTime CreatedAt, string Title);
public sealed record AiPlanRequest(Guid BoardId,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AgentMode>))] AgentMode? ExpectedMode = null,
    string? Model = null, string? Variant = null);
public sealed record AiPlanItem(string Key, string Title, string Description, string Section, Guid TypeId,
    string TypeName, string? ParentKey, IReadOnlyList<string> RequiredFields, int SectionNumber);
public sealed record AiPlanResponse(Guid PlanId, Guid SpecId, int Version, IReadOnlyList<AiPlanItem> Items);
public sealed record AiDiagramRequest(Guid BoardId,
    [property: JsonConverter(typeof(JsonStringEnumConverter<AgentMode>))] AgentMode? ExpectedMode = null,
    string? Model = null, string? Variant = null);
public sealed record AiDiagramNode(string Id, string Label);
public sealed record AiDiagramEdge(string From, string To, string? Label);
public sealed record AiDiagramResponse(IReadOnlyList<AiDiagramNode> Nodes, IReadOnlyList<AiDiagramEdge> Edges);
public sealed record AiApplyRequest(Guid BoardId, int Version, Guid PlanId, IReadOnlyList<string> Selected,
    Guid OperationId, IReadOnlyDictionary<string, AiPlanValues>? Values = null);
public sealed record AiPlanValues(IReadOnlyDictionary<Guid, System.Text.Json.JsonElement?>? CustomFields = null,
    Flow.Shared.Contracts.Tasks.TaskPriority? Priority = null, Guid? AssigneeId = null);
public sealed record AiCreatedTask(string Key, Guid Id, string Code);
public sealed record AiApplyResponse(IReadOnlyList<AiCreatedTask> Tasks);
