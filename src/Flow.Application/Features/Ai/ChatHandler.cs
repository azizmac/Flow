using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Features.Agents.Commands;
using Flow.Domain.Entities.Ai;
using Flow.Shared.Contracts.Ai;
using MediatR;

namespace Flow.Application.Features.Ai;

public sealed record AskAi(Guid ActorId, AiChatRequest Request) : IRequest<AiChatResponse>;
public sealed record ReadAiSession(Guid ActorId, Guid BoardId, Guid SessionId, int After = 0)
    : IRequest<AiSessionResponse>;

internal sealed class ChatHandler(AiAccess access, ISessionStore sessions, IMemoryStore memory,
    IFlowAgentClient agent, IUnitOfWork work)
    : IRequestHandler<AskAi, AiChatResponse>, IRequestHandler<ReadAiSession, AiSessionResponse>
{
    public async Task<AiChatResponse> Handle(AskAi command, CancellationToken token)
    {
        var request = command.Request;
        var partition = new AiPartition(command.ActorId, request.BoardId);
        var profile = await access.CheckAsync(partition, request.TaskId, token);
        AgentRequestGuard.CheckMode(profile.Mode, request.ExpectedMode);
        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 4000 || request.Message.Contains('\0'))
            throw new ArgumentException("Введите вопрос до 4000 символов.");

        var session = request.SessionId is { } id
            ? await sessions.SessionAsync(partition, id, token) ?? throw new ProjectNotFoundException()
            : AiSession.Create(partition.ActorId, partition.BoardId, request.TaskId);
        if (session.TaskId != request.TaskId) throw new ProjectNotFoundException();

        var facts = await memory.MemoryAsync(partition, request.TaskId, null, token);
        var through = session.CompactedThrough;
        var summary = through == 0 ? null : (await sessions.SummariesAsync(session, through - 1, through, token)).Single();
        var messages = session.MessageCount == through ? [] :
            await sessions.MessagesAsync(session, through, session.MessageCount - through, token);
        var prompt = ContextAssembler.Assemble(facts, summary, messages, request.Message);
        var reply = await agent.AskAsync(new FlowAgentRequest(prompt, profile), token);
        if (string.IsNullOrWhiteSpace(reply.Text) || reply.Text.Length > 65536 || reply.Text.Contains('\0'))
            throw new HttpRequestException("Агент вернул некорректный ответ.");

        await work.InTransactionAsync(async () =>
        {
            if (request.SessionId is null) sessions.Add(session);
            else await sessions.CheckVersionAsync(session, token);
            var (question, answer) = session.Append(request.Message, reply.Text);
            sessions.Add(question);
            sessions.Add(answer);
            messages.Add(question);
            messages.Add(answer);
            if (SessionCompactor.Compact(session, summary, messages) is { } compacted)
                sessions.Add(compacted);
            await work.SaveChangesAsync(token);
        }, token);
        return new AiChatResponse(session.Id, reply.Text);
    }

    public async Task<AiSessionResponse> Handle(ReadAiSession query, CancellationToken token)
    {
        if (query.After < 0) throw new ArgumentException("Номер сообщения должен быть неотрицательным.");
        var partition = new AiPartition(query.ActorId, query.BoardId);
        var session = await sessions.SessionAsync(partition, query.SessionId, token) ?? throw new ProjectNotFoundException();
        await access.CheckAsync(partition, session.TaskId, token);
        var messages = await sessions.MessagesAsync(session, query.After, 100, token);
        var summaries = await sessions.SummariesAsync(session, query.After, messages.LastOrDefault()?.Sequence ?? 0, token);
        return new AiSessionResponse(session.Id, session.TaskId, session.MessageCount,
            messages.Select(x => new AiMessageResponse(x.Sequence, x.Role, x.Content, x.CreatedAt)).ToList(),
            summaries.Select(x => new AiSummaryResponse(x.Through, x.Text, x.TokensSaved)).ToList());
    }
}
