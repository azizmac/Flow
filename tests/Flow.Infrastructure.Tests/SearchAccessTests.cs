using Flow.Application.Abstractions;
using Flow.Application.Features.Attachments.Commands.AttachmentUploadCommand;
using Flow.Application.Features.Boards.Commands.BoardCreateCommand;
using Flow.Application.Features.Boards.Commands.BoardMemberRemoveCommand;
using Flow.Application.Features.Boards.Commands.BoardMemberSetCommand;
using Flow.Application.Features.Boards.Commands.BoardVisibilitySetCommand;
using Flow.Application.Features.Search.Commands.ReindexCommand;
using Flow.Application.Features.Search.Queries.SearchQuery;
using Flow.Application.Features.Search.Queries.SimilarTasksQuery;
using Flow.Application.Features.Tasks.Commands.TaskCommentAddCommand;
using Flow.Application.Features.Tasks.Commands.TaskCreateCommand;
using Flow.Application.Features.Tasks.Commands.TaskDeleteCommand;
using Flow.Application.Features.Tasks.Restructure;
using Flow.Application.Features.Users.Commands.UserCreateCommand;
using Flow.Domain.Entities;
using Flow.Domain.Entities.GitIntegration;
using Flow.Infrastructure.Persistence;
using Flow.Shared.Contracts.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Flow.Infrastructure.Tests;

/// <summary>Во время проверки фоновая индексация остановлена, а видимость уже изменилась.</summary>
[Collection(SearchCollection.Name)]
public sealed class SearchAccessTests(SearchFixture fixture)
{
    private static readonly Guid Owner = SearchFixture.OwnerId;
    private static readonly SearchSourceType[] Types =
        [SearchSourceType.Task, SearchSourceType.Comment, SearchSourceType.Attachment, SearchSourceType.Development];

    [Theory]
    [InlineData(true, "MV", "спектрометр")]
    [InlineData(false, "DEL", "тахеометр")]
    public async Task Stale_Chunks_Cannot_Reach_Ranking_Paging_Or_Similar(bool move, string key, string query)
    {
        var board = (await fixture.SendAsync(new BoardCreateCommand(Owner, "Общий", "ACL" + key))).Response!;
        var hidden = (await fixture.SendAsync(new BoardCreateCommand(Owner, "Закрытый", "HID" + key))).Response!;
        var username = "reader." + key.ToLowerInvariant();
        var reader = (await fixture.SendAsync(new UserCreateCommand(Owner, username, $"{username}@example.com",
            "Имя", "Фамилия", "password123", UserRole.Developer))).Response!.Id;
        await fixture.SendAsync(new BoardVisibilitySetCommand(Owner, hidden.Id, BoardVisibility.Private));
        var removed = (await fixture.SendAsync(new TaskCreateCommand(Owner, board.Id, $"{query} секрет", null, null)))!;
        var comment = (await fixture.SendAsync(new TaskCommentAddCommand(Owner, removed.Id, $"{query} секрет"))).Response!;
        var image = await UploadImageAsync(removed.Id, $"{query} секрет.png");
        var link = await AddPullRequestAsync(removed.Id, $"{query} секрет");
        await fixture.SendAsync(new ReindexCommand(Owner, [SearchSourceType.Development], board.Id));

        var first = (await fixture.SendAsync(new TaskCreateCommand(Owner, board.Id, $"{query} доставка", null, null)))!;
        var second = (await fixture.SendAsync(new TaskCreateCommand(Owner, board.Id, $"{query} проверка", null, null)))!;
        var visibleImage = await UploadImageAsync(first.Id, $"{query} фото.png");
        await fixture.DrainIndexingAsync();
        var request = new SearchQuery(reader, query, Types, board.Id, false, SearchMode.Text, 20, 0);
        Guid[] removedIds = [removed.Id, comment.Id, image, link];
        var before = (await fixture.SendAsync(request))!;
        Assert.All(removedIds, id => Assert.Contains(before.Items, item => item.SourceId == id));

        if (move)
            Assert.NotNull(await fixture.SendAsync(new TaskMoveCommand(Owner, removed.Id, hidden.Id)));
        else
            Assert.True(await fixture.SendAsync(new TaskDeleteCommand(Owner, removed.Id)));

        // Пять чанков, включая картинку в обоих векторных пространствах, всё ещё в старом проекте.
        Assert.Equal(5, await fixture.QueryAsync(db => db.SearchChunks
            .CountAsync(c => removedIds.Contains(c.SourceId) && c.BoardId == board.Id)));
        var expected = new[] { first.Id, second.Id, visibleImage }.Order().ToArray();
        foreach (var mode in new[] { SearchMode.Text, SearchMode.Semantic, SearchMode.Hybrid })
        {
            var response = (await fixture.SendAsync(request with { Mode = mode }))!;
            Assert.Equal(expected, response.Items.Select(i => i.SourceId).Order());
            Assert.Equal(expected.Length, response.Total);
        }

        var global = (await fixture.SendAsync(request with { BoardId = null }))!;
        Assert.Equal(expected, global.Items.Select(i => i.SourceId).Order());
        Assert.Equal(expected.Length, global.Total);
        var similar = await fixture.SendAsync(new SimilarTasksQuery(reader, first.Id, 10));
        Assert.Equal(second.Id, Assert.Single(similar!).SourceId);
        Assert.Null(await fixture.SendAsync(new SimilarTasksQuery(reader, removed.Id, 10)));

        await using var scope = fixture.CreateScope();
        var search = scope.ServiceProvider.GetRequiredService<ISearchQueryRepository>();
        var vision = await fixture.Vision.EmbedQueryAsync(query, CancellationToken.None);
        var images = await search.SearchAsync(new SearchCriteria(query, null, false, [SearchSourceType.Attachment],
            board.Id, false, 10, 10, 60, 10, 0, VisionQueryEmbedding: vision, VisibleBoardIds: [board.Id]), CancellationToken.None);
        Assert.Equal(visibleImage, Assert.Single(images.Items).SourceId);
        Assert.Equal(1, images.Total);

        var previous = fixture.Options.Rerank.Enabled;
        try
        {
            fixture.Options.Rerank.Enabled = true;
            var reranked = (await fixture.SendAsync(request with { Rerank = true, Limit = 1 }))!;
            Assert.Single(reranked.Items);
            Assert.Equal(expected.Length, reranked.Total);
            Assert.True(reranked.Reranked);
            Assert.Equal(expected.Length, fixture.Reranker.LastDocuments.Count);
            Assert.DoesNotContain(fixture.Reranker.LastDocuments, d => d.Contains("секрет"));
            var remaining = (await fixture.SendAsync(request with { Rerank = true, Limit = 2, Offset = 1 }))!;
            Assert.Equal(expected, reranked.Items.Concat(remaining.Items).Select(x => x.SourceId).Order());
            Assert.Equal(expected.Length, remaining.Total);
        }
        finally
        {
            fixture.Options.Rerank.Enabled = previous;
        }

        await fixture.DrainIndexingAsync();
        if (move)
        {
            await fixture.SendAsync(new BoardMemberSetCommand(Owner, hidden.Id, reader, ProjectRole.Member));
            var allowed = (await fixture.SendAsync(request with { BoardId = hidden.Id }))!;
            Assert.Equal(removedIds.Order(), allowed.Items.Select(i => i.SourceId).Order());
            Assert.Equal(removedIds.Length, allowed.Total);

            await fixture.SendAsync(new BoardMemberRemoveCommand(Owner, hidden.Id, reader));
            var denied = (await fixture.SendAsync(request with { BoardId = hidden.Id, Mode = SearchMode.Hybrid }))!;
            Assert.Empty(denied.Items);
            Assert.Equal(0, denied.Total);
            Assert.Null(await fixture.SendAsync(new SimilarTasksQuery(reader, removed.Id, 10)));
        }
    }

    private async Task<Guid> UploadImageAsync(Guid taskId, string name)
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        using var stream = new MemoryStream(png);
        return (await fixture.SendAsync(new AttachmentUploadCommand(Owner, taskId, name, png.Length, stream))).Response!.Id;
    }

    private async Task<Guid> AddPullRequestAsync(Guid taskId, string title)
    {
        var connection = GitHostConnection.Create(GitProvider.GitHub, $"Test {taskId:N}", null, "fake", Owner);
        var repo = GitRepository.Create(connection.Id, "1", "demo/code", "https://example.org/demo/code", "main", "fake");
        var link = GitDevelopmentLink.Create(taskId, repo.Id, GitDevelopmentLinkKind.PullRequest, "42");
        link.Apply("https://example.org/demo/code/pull/42", title, GitDevelopmentLinkState.Open, "dev", null, "branch", "main", DateTime.UtcNow);
        await using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        db.AddRange(connection, repo, link);
        await db.SaveChangesAsync();
        return link.Id;
    }
}
