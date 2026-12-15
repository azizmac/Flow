using System.Text;
using Flow.Application.Features.Boards.Commands.BoardCreateCommand;
using Flow.Application.Features.GitIntegration;
using Flow.Application.Features.Tasks.Commands.TaskCreateCommand;
using Flow.Application.Features.Tasks.Commands.TaskDeleteCommand;
using Flow.Application.Features.Tasks.Queries.TaskSearchQuery;
using Flow.Application.Features.Boards.Commands.StatusDeleteCommand;
using Flow.Domain.Entities;
using Flow.Domain.Entities.GitIntegration;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Flow.Infrastructure.Tests;

/// <summary>
/// Интеграция с Git на реальном Postgres (этап 5A): доставка ложится в очередь с jsonb-payload и разбирается, повтор
/// с тем же Id не пишется, связи уникальны и уходят с задачей, отключение репозитория оставляет связи.
/// </summary>
[Collection(PostgresCollection.Name)]
public class GitPersistenceTests(PostgresFixture db)
{
    private static readonly Guid Owner = PostgresFixture.OwnerId;

    [Fact]
    public async Task Delivery_Is_Queued_Processed_And_Links_Follow_The_Task()
    {
        var board = (await db.SendAsync(new BoardCreateCommand(Owner, "Git", "GITP"))).Response!;
        var task = (await db.SendAsync(new TaskCreateCommand(Owner, board.Id, "Связать", null, null)))!;
        var connection = GitHostConnection.Create(GitProvider.Gitea, "Gitea", "https://git.example.com", "p:tok", Owner);
        var repository = GitRepository.Create(connection.Id, "9", "acme/gitp", "https://git.example.com/acme/gitp", "main", "p:hooksecret");
        await db.QueryAsync(async ctx =>
        {
            ctx.GitHostConnections.Add(connection);
            ctx.GitRepositories.Add(repository);
            ctx.GitRepositoryBoards.Add(GitRepositoryBoard.Create(repository.Id, board.Id, Owner));
            return await ctx.SaveChangesAsync();
        });

        var body = Encoding.UTF8.GetBytes("""{"ref":"refs/heads/main","after":"x","commits":[{"id":"s1","message":"GITP-1 done","url":"https://git.example.com/c/s1","timestamp":"2026-09-20T10:00:00Z","author":{"email":"a@b.c"}}]}""");
        var headers = new Dictionary<string, string> { ["X-Gitea-Event"] = "push", ["X-Gitea-Delivery"] = "g-1", ["X-Gitea-Signature"] = GitSignatures.Sign(body, "hooksecret") };

        Assert.Equal(GitWebhookResult.Accepted, await db.SendAsync(new GitWebhookReceiveCommand(repository.Id, headers, body)));
        Assert.Equal(GitWebhookResult.Duplicate, await db.SendAsync(new GitWebhookReceiveCommand(repository.Id, headers, body)));

        var deliveryId = await db.QueryAsync(ctx => ctx.GitIntegrationJobs.Where(d => d.RepositoryId == repository.Id).Select(d => d.Id).SingleAsync());
        Assert.Contains(deliveryId, await db.SendAsync(new GitDueIntegrationJobsQuery(DateTime.UtcNow.AddSeconds(1))));
        await db.SendAsync(new GitIntegrationJobProcessCommand(deliveryId));
        // Повторная обработка той же доставки не плодит связь.
        Assert.Equal(1, await db.QueryAsync(ctx => ctx.GitDevelopmentLinks.CountAsync(l => l.TaskId == task.Id)));
        Assert.Equal(GitIntegrationJobStatus.Done, await db.QueryAsync(ctx => ctx.GitIntegrationJobs.Where(d => d.RepositoryId == repository.Id).Select(d => d.Status).SingleAsync()));

        await db.SendAsync(new TaskDeleteCommand(Owner, task.Id));
        Assert.False(await db.QueryAsync(ctx => ctx.GitDevelopmentLinks.AnyAsync(l => l.TaskId == task.Id)));
    }

    /// <summary>FQL development (этап 5B): открытый — Open или Draft, смёрженный, ни одного PR; очередь — «есть ли дозагрузка» и счётчик ошибок.</summary>
    [Fact]
    public async Task Development_Filter_And_Delivery_Diagnostics()
    {
        var board = (await db.SendAsync(new BoardCreateCommand(Owner, "Разработка", "GITD"))).Response!;
        var draft = (await db.SendAsync(new TaskCreateCommand(Owner, board.Id, "Черновик", null, null)))!;
        var merged = (await db.SendAsync(new TaskCreateCommand(Owner, board.Id, "Смёржена", null, null)))!;
        var none = (await db.SendAsync(new TaskCreateCommand(Owner, board.Id, "Без PR", null, null)))!;
        var branchOnly = (await db.SendAsync(new TaskCreateCommand(Owner, board.Id, "Только ветка", null, null)))!;
        var connection = GitHostConnection.Create(GitProvider.GitHub, "GitHub", null, "p:tok", Owner);
        var repository = GitRepository.Create(connection.Id, "77", "acme/gitd", "https://github.com/acme/gitd", "main", "p:s");

        GitDevelopmentLink Pr(Guid taskId, string number, GitDevelopmentLinkState state)
        {
            var link = GitDevelopmentLink.Create(taskId, repository.Id, GitDevelopmentLinkKind.PullRequest, number);
            link.Apply("https://github.com/acme/gitd/pull/" + number, "PR", state, "octocat", null, "b", "main", DateTime.UtcNow);
            return link;
        }

        var failed = GitIntegrationJob.Create(repository.Id, "f-1", "push", "{}");
        for (var i = 0; i < GitIntegrationJob.MaxAttempts; i++)
            failed.MarkFailed("сбой", DateTime.UtcNow);
        await db.QueryAsync(async ctx =>
        {
            ctx.GitHostConnections.Add(connection);
            ctx.GitRepositories.Add(repository);
            ctx.GitDevelopmentLinks.AddRange(Pr(draft.Id, "1", GitDevelopmentLinkState.Draft), Pr(merged.Id, "2", GitDevelopmentLinkState.Merged), Pr(merged.Id, "3", GitDevelopmentLinkState.Closed),
                GitDevelopmentLink.Create(branchOnly.Id, repository.Id, GitDevelopmentLinkKind.Branch, "gitd-4"));
            ctx.GitIntegrationJobs.AddRange(failed, GitIntegrationJob.CreateBackfill(repository.Id));
            return await ctx.SaveChangesAsync();
        });

        async Task<Guid[]> Find(string fql) =>
            (await db.SendAsync(new TaskSearchQuery(Owner, board.Id, Fql: fql))).Items.Select(t => t.Id).Order().ToArray();

        Assert.Equal([draft.Id], await Find("development = openPR"));
        Assert.Equal([merged.Id], await Find("development = mergedPR"));
        Assert.Equal(new[] { none.Id, branchOnly.Id }.Order().ToArray(), await Find("development = noPR"));
        Assert.Equal(new[] { draft.Id, none.Id, branchOnly.Id }.Order().ToArray(), await Find("development != mergedPR"));
        Assert.Equal(new[] { draft.Id, merged.Id }.Order().ToArray(), await Find("development IN (openPR, mergedPR)"));
        Assert.Equal(new[] { none.Id, branchOnly.Id }.Order().ToArray(), await Find("development NOT IN (openPR, mergedPR)"));

        await db.QueryAsync(async ctx =>
        {
            var store = new Flow.Infrastructure.Persistence.Repositories.GitIntegrationJobRepository(ctx);
            Assert.True(await store.HasPendingAsync(repository.Id, GitIntegrationJob.BackfillEvent, CancellationToken.None));
            Assert.False(await store.HasPendingAsync(repository.Id, "push", CancellationToken.None));
            Assert.Equal(1, (await store.GetFailedCountsAsync(CancellationToken.None))[repository.Id]);
            // Обе доставки старше срока хранения, но ожидающую обработки удалять нельзя.
            await ctx.GitIntegrationJobs.Where(job => job.RepositoryId == repository.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.ReceivedAt, DateTime.UtcNow.AddDays(-31)));
            Assert.Equal(1, await store.PurgeProcessedAsync(DateTime.UtcNow.AddDays(-30), CancellationToken.None));
            Assert.True(await store.HasPendingAsync(repository.Id, GitIntegrationJob.BackfillEvent, CancellationToken.None));
            Assert.False((await store.GetFailedCountsAsync(CancellationToken.None)).ContainsKey(repository.Id));
            return 0;
        });
    }

    /// <summary>
    /// Этап 5C на Postgres: автопереход от flow-bot — профиль бота создаётся в той же транзакции, что и запись журнала
    /// (FK Restrict на Users), источник записи сохраняется; удалённый статус автоперехода обнуляет настройку (SetNull).
    /// </summary>
    [Fact]
    public async Task Bot_Transition_Persists_And_Deleted_Status_Turns_Automation_Off()
    {
        var board = (await db.SendAsync(new BoardCreateCommand(Owner, "Автопереходы", "GITA"))).Response!;
        var task = (await db.SendAsync(new TaskCreateCommand(Owner, board.Id, "Перейти", null, null)))!;
        var review = board.Statuses.Single(s => s.Name == "На проверке").Id;
        var connection = GitHostConnection.Create(GitProvider.Gitea, "Gitea", "https://git.example.com", "p:tok", Owner);
        var repository = GitRepository.Create(connection.Id, "31", "acme/gita", "https://git.example.com/acme/gita", "main", "p:hooksecret");
        var binding = GitRepositoryBoard.Create(repository.Id, board.Id, Owner);
        binding.Configure(review, null, false);
        await db.QueryAsync(async ctx =>
        {
            ctx.GitHostConnections.Add(connection);
            ctx.GitRepositories.Add(repository);
            ctx.GitRepositoryBoards.Add(binding);
            return await ctx.SaveChangesAsync();
        });

        var body = Encoding.UTF8.GetBytes("""{"action":"opened","pull_request":{"number":5,"title":"GITA-1","state":"open","html_url":"https://git.example.com/acme/gita/pulls/5","user":{"login":"nobody"},"head":{"ref":"f"},"base":{"ref":"main"}}}""");
        var headers = new Dictionary<string, string> { ["X-Gitea-Event"] = "pull_request", ["X-Gitea-Delivery"] = "a-1", ["X-Gitea-Signature"] = GitSignatures.Sign(body, "hooksecret") };
        Assert.Equal(GitWebhookResult.Accepted, await db.SendAsync(new GitWebhookReceiveCommand(repository.Id, headers, body)));
        foreach (var id in await db.SendAsync(new GitDueIntegrationJobsQuery(DateTime.UtcNow.AddSeconds(1))))
            await db.SendAsync(new GitIntegrationJobProcessCommand(id));

        Assert.Equal(review, await db.QueryAsync(ctx => ctx.TaskItems.Where(t => t.Id == task.Id).Select(t => t.StatusId).SingleAsync()));
        var entry = await db.QueryAsync(ctx => ctx.TaskActivities.SingleAsync(a => a.TaskId == task.Id && a.Type == TaskActivityType.StatusChanged));
        Assert.Equal((GitIntegrationBot.Id, "PR #5"), (entry.ActorId, entry.Source));
        Assert.Equal(UserStatus.Deactivated, await db.QueryAsync(ctx => ctx.Users.Where(u => u.Id == GitIntegrationBot.Id).Select(u => u.Status).SingleAsync()));

        await db.SendAsync(new StatusDeleteCommand(Owner, board.Id, review, board.Statuses.Single(s => s.Name == "В работе").Id));
        Assert.Null(await db.QueryAsync(ctx => ctx.GitRepositoryBoards.Where(b => b.BoardId == board.Id).Select(b => b.OnPullRequestOpenedStatusId).SingleAsync()));
    }

    /// <summary>Этап 5D: флаг «комментарий в новом PR» — колонка привязки, по умолчанию выключен.</summary>
    [Fact]
    public async Task Comment_On_Pull_Requests_Flag_Is_Stored_On_The_Binding()
    {
        var board = (await db.SendAsync(new BoardCreateCommand(Owner, "Комментарии PR", "GitPC"))).Response!;
        var connection = GitHostConnection.Create(GitProvider.GitHub, "GitHub", null, "p:tok", Owner);
        var repository = GitRepository.Create(connection.Id, "41", "acme/gitd", "https://github.com/acme/gitd", "main", "p:hooksecret");
        var plain = GitRepositoryBoard.Create(repository.Id, board.Id, Owner);
        await db.QueryAsync(async ctx =>
        {
            ctx.GitHostConnections.Add(connection);
            ctx.GitRepositories.Add(repository);
            ctx.GitRepositoryBoards.Add(plain);
            return await ctx.SaveChangesAsync();
        });
        Assert.False(await db.QueryAsync(ctx => ctx.GitRepositoryBoards.Where(b => b.RepositoryId == repository.Id).Select(b => b.CommentOnPullRequests).SingleAsync()));

        await db.QueryAsync(async ctx =>
        {
            var binding = await ctx.GitRepositoryBoards.AsTracking().SingleAsync(b => b.RepositoryId == repository.Id);
            binding.Configure(null, null, false, commentOnPullRequests: true);
            return await ctx.SaveChangesAsync();
        });
        Assert.True(await db.QueryAsync(ctx => ctx.GitRepositoryBoards.Where(b => b.RepositoryId == repository.Id).Select(b => b.CommentOnPullRequests).SingleAsync()));
    }
}
