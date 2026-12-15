using Flow.Application.Features.Ai;
using Flow.Domain.Entities;
using Flow.Infrastructure.Persistence;
using Flow.Infrastructure.Search.Entities;
using Flow.Shared.Contracts.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Flow.Infrastructure.Tests.Ai;

[Collection(PostgresCollection.Name)]
public sealed class AiKnowledgeTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Attachments_Require_A_Live_File_And_Current_Task_In_The_Same_Board()
    {
        var board = Board.Create("Knowledge", "AIKN");
        var task = board.CreateTask("Приём", rank: "a0");
        var file = Attachment.Create(task.Id, board.Id, "rules.txt", "text/plain", 10, new byte[32], PostgresFixture.OwnerId);
        SearchChunk Chunk(Guid id, int index, string text) => new()
        {
            BoardId = board.Id, SourceId = id, SourceType = SearchSourceType.Attachment,
            Content = text, ChunkIndex = index, ModelVersion = "qa", ContentHash = new byte[32],
            IndexedAt = DateTime.UtcNow, SourceUpdatedAt = file.UploadedAt
        };
        var obsolete = Chunk(file.Id, 0, "invoice obsolete");
        obsolete.SourceUpdatedAt = file.UploadedAt.AddMinutes(-1);
        await fixture.InScopeAsync(async services =>
        {
            var db = services.GetRequiredService<FlowDbContext>();
            db.AddRange(board, task, file, obsolete, Chunk(file.Id, 1, "invoice verified"),
                Chunk(Guid.NewGuid(), 0, "invoice orphan"));
            await db.SaveChangesAsync();
        });
        await fixture.InScopeAsync(async services =>
        {
            var knowledge = services.GetRequiredService<IAiKnowledge>();
            Assert.Empty(await knowledge.FindAsync(board.Id, "invoice", false, default));
            var hit = Assert.Single(await knowledge.FindAsync(board.Id, "invoice", true, default));
            Assert.Equal("invoice verified", hit.Text);
            Assert.Equal($"/tasks/{task.Id}", hit.Source.Url);
            var code = Assert.Single(await knowledge.FindAsync(board.Id, "AIKN-1", true, default));
            Assert.Equal($"task:{task.Id:N}", code.Source.Key);
            Assert.Empty(await knowledge.FindAsync(board.Id, "inv_ice", true, default));
            await knowledge.CheckAsync(board.Id, [hit.Source], default);
            var db = services.GetRequiredService<FlowDbContext>();
            await db.Attachments.Where(x => x.Id == file.Id).ExecuteDeleteAsync();
            Assert.Empty(await knowledge.FindAsync(board.Id, "invoice", true, default));
            await Assert.ThrowsAsync<AiSpecConflictException>(() => knowledge.CheckAsync(board.Id, [hit.Source], default));
        });
    }
}
