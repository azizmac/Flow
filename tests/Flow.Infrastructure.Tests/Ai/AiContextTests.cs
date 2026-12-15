using System.Text.Json;
using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Features.Ai;
using Flow.Application.Features.Boards.Commands.BoardCreateCommand;
using Flow.Application.Features.Tasks.Commands.TaskCreateCommand;
using Flow.Application.Features.Users.Commands.UserCreateCommand;
using Flow.Shared.Contracts.Agents;
using Flow.Shared.Contracts.Ai;
using Xunit;

namespace Flow.Infrastructure.Tests.Ai;

/// <summary>Ответ зависит от фактов в реальном промпте. Тесты не обращаются к OpenCode.</summary>
internal sealed class TestAgent : IFlowAgentClient
{
    public Task<OpenCodeAnswer> AskAsync(FlowAgentRequest request, CancellationToken cancellationToken)
    {
        var parts = request.Question.Split("\nТекущий вопрос\n", 2);
        using var context = JsonDocument.Parse(parts[0].Split("\nКонтекст JSON\n")[1]);
        var data = context.RootElement;
        var answer = parts[1] switch
        {
            "window" => $"{data.GetProperty("history").GetArrayLength()}:{data.GetProperty("summary").ValueKind}",
            "fail" => throw new HttpRequestException("fake"),
            _ => string.Join("/", data.GetProperty("memory").EnumerateArray().Select(e => e.GetProperty("fact").GetString()))
        };
        return Task.FromResult(new OpenCodeAnswer("private-opencode-id", answer.Length == 0 ? "нет данных" : answer));
    }
}

[Collection(PostgresCollection.Name)]
public sealed class AiContextTests(PostgresFixture db)
{
    private static Guid Actor => PostgresFixture.OwnerId;
    private async Task<Guid> Board(string key) => (await db.SendAsync(new BoardCreateCommand(Actor, "AI test", key))).Response!.Id;

    [Fact]
    public async Task Chat_Uses_Memory_Across_Sessions_But_Does_Not_Leak_History_Between_Actors_Or_Boards()
    {
        var board = await Board("AIMEM");
        var other = await Board("AIOTHER");
        var before = await db.SendAsync(new AskAi(Actor, new(board, "Какой префикс?")));
        Assert.Equal("нет данных", before.Answer);
        await db.SendAsync(new ChangeAiMemory(Actor, new(board, "Board", [new("Add", Content: "Префикс ABC")])));
        var after = await db.SendAsync(new AskAi(Actor, new(board, "Какой префикс?")));
        Assert.NotEqual(before.SessionId, after.SessionId);
        Assert.Equal("Префикс ABC", after.Answer);
        Assert.Equal("нет данных", (await db.SendAsync(new AskAi(Actor, new(other, "Какой префикс?")))).Answer);
        Assert.Equal("2:Null", (await db.SendAsync(new AskAi(Actor, new(board, "window", before.SessionId)))).Answer);
        Assert.Equal(2, (await db.SendAsync(new ReadAiSession(Actor, board, after.SessionId))).MessageCount);
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => db.SendAsync(new ReadAiSession(Actor, other, before.SessionId)));
        var second = (await db.SendAsync(new UserCreateCommand(Actor, "ai-user", "ai-user@example.com", "A", "B", "test-user-pass"))).Response!;
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => db.SendAsync(new ReadAiSession(second.Id, board, before.SessionId)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SendAsync(new AskAi(Actor,
            new(board, "невозможный режим", ExpectedMode: AgentMode.Subscription))));
        await Assert.ThrowsAsync<HttpRequestException>(() => db.SendAsync(new AskAi(Actor, new(board, "fail", after.SessionId))));
        Assert.Equal(2, (await db.SendAsync(new ReadAiSession(Actor, board, after.SessionId))).MessageCount);
    }

    [Fact]
    public async Task Batch_Evaluates_Final_Budget_And_Rolls_Back_Every_Change_On_Failure()
    {
        var board = await Board("AIBATCH");
        var adds = Enumerable.Range(0, 8).Select(i => new AiMemoryOperation("Add", Content: new string((char)('a' + i), 500))).ToArray();
        var full = await db.SendAsync(new ChangeAiMemory(Actor, new(board, "User", adds)));
        Assert.Equal(4000, full.Used);
        var id = full.Entries[0].Id;
        await Assert.ThrowsAsync<ArgumentException>(() => db.SendAsync(new ChangeAiMemory(Actor, new(board, "User",
            [new("Replace", id, "X"), new("Add", Content: new string('Y', 500))]))));
        var unchanged = await db.SendAsync(new ReadAiMemory(Actor, board, "User"));
        Assert.Equal(full.Entries.ToArray(), unchanged.Entries.ToArray());
        var next = await db.SendAsync(new ChangeAiMemory(Actor, new(board, "User",
            [new("Add", Content: "X"), new("Remove", id), new("Replace", full.Entries[1].Id, "Y") ])));
        Assert.Equal(3002, next.Used);
        Assert.Empty((await db.SendAsync(new ReadAiMemory(Actor, board, "Board"))).Entries);
    }

    [Fact]
    public async Task Parallel_Batches_Never_Exceed_Budget()
    {
        var board = await Board("AIPAR");
        var adds = Enumerable.Range(0, 5).Select(_ => new AiMemoryOperation("Add", Content: new string('a', 500))).ToArray();
        async Task<bool> Send()
        {
            try { await db.SendAsync(new ChangeAiMemory(Actor, new(board, "Global", adds))); return true; }
            catch (ArgumentException) { return false; }
        }
        Assert.Single(await Task.WhenAll(Send(), Send()), success => success);
        Assert.Equal(2500, (await db.SendAsync(new ReadAiMemory(Actor, board, "Global"))).Used);
    }

    [Fact]
    public async Task Task_Scope_Is_Restricted_And_Compaction_Preserves_Originals()
    {
        var board = await Board("AICOMP");
        var task = (await db.SendAsync(new TaskCreateCommand(Actor, board, "Task", null, null)))!;
        await db.SendAsync(new ChangeAiMemory(Actor, new(board, "Task", [new("Add", Content: "task-only")], task.Id)));
        Assert.Equal("нет данных", (await db.SendAsync(new AskAi(Actor, new(board, "Что известно?")))).Answer);
        var message = new string('X', 3900);
        var first = await db.SendAsync(new AskAi(Actor, new(board, message, TaskId: task.Id)));
        Assert.Equal("task-only", first.Answer);
        await Assert.ThrowsAsync<ProjectNotFoundException>(() => db.SendAsync(new AskAi(Actor, new(board, "window", first.SessionId))));
        await db.SendAsync(new AskAi(Actor, new(board, message, first.SessionId, task.Id)));
        var next = await db.SendAsync(new AskAi(Actor, new(board, "window", first.SessionId, task.Id)));
        Assert.Equal("2:String", next.Answer);
        var audit = await db.SendAsync(new ReadAiSession(Actor, board, first.SessionId));
        Assert.Equal(6, audit.Messages.Count);
        Assert.Equal(message, audit.Messages[0].Content);
        Assert.Equal(2, Assert.Single(audit.Summaries).Through);
    }
}
