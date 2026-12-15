namespace Flow.Shared.Contracts.Agents;

public sealed record AgentTestRequest(
    string Question, Guid RepositoryId, Guid? BoardId = null, AgentMode? ExpectedMode = null);
