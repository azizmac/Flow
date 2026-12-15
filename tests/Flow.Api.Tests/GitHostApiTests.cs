using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Flow.Application.Features.GitIntegration;
using Flow.Infrastructure.Persistence;
using Flow.Shared.Contracts.Boards;
using Flow.Shared.Contracts.GitIntegration;
using Flow.Shared.Contracts.Tasks;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Flow.Api.Tests;

/// <summary>ТЗ #71. Каждый прогон получает чистую БД. Настоящие входящие и исходящие протоколы остаются внутри процесса.</summary>
public sealed class GitHostApiTests : IAsyncLifetime
{
    private readonly IsolatedGitHost _host = new();
    private ApiFixture _api = null!;
    private HttpClient _owner = null!;
    private Guid _repository;
    private string Deliveries => $"/api/git/repositories/{_repository}/deliveries";
    private string Push => _host.GitLab ? "Push Hook" : "push";
    private const string Zero = "0000000000000000000000000000000000000000";

    public async Task InitializeAsync()
    {
        _api = new ApiFixture { GitTransport = _host };
        await _api.InitializeAsync();
        _owner = _api.CreateClientAs();
    }

    public async Task DisposeAsync()
    {
        _owner.Dispose();
        await _api.DisposeAsync();
        _host.Dispose();
    }

    [Theory]
    [InlineData(GitProvider.GitHub, GitAuthenticationKind.Token)]
    [InlineData(GitProvider.GitHub, GitAuthenticationKind.GitHubApp)]
    [InlineData(GitProvider.GitLab, GitAuthenticationKind.Token)]
    public async Task Hosting_Lifecycle(GitProvider provider, GitAuthenticationKind kind)
    {
        _host.GitLab = provider == GitProvider.GitLab;
        _host.App = kind == GitAuthenticationKind.GitHubApp;
        var connection = await ConnectAsync(provider, kind);
        var board = await CreateAsync<BoardResponse>("/api/boards", new CreateBoardRequest("Проект", "PROJ"));
        var other = await CreateAsync<BoardResponse>("/api/boards", new CreateBoardRequest("Другой", "OTHER"));
        var task = await TaskAsync(board);
        var history = await TaskAsync(board);
        var foreign = await TaskAsync(other);
        var initial = board.Statuses.First(s => s.IsInitial).Id;
        var progress = board.Statuses.First(s => !s.IsInitial && !s.IsFinal);
        var final = board.Statuses.First(s => s.IsFinal).Id;
        var binding = $"/api/boards/{board.Id}/repositories/{_repository}";
        await StatusAsync(_owner.PutAsJsonAsync(binding, new UpdateGitBindingRequest(other.Statuses.First().Id)), HttpStatusCode.BadRequest);
        await StatusAsync(_owner.PutAsJsonAsync(binding, new UpdateGitBindingRequest(progress.Id, final, true, true)), HttpStatusCode.OK);

        await HistoryAsync();
        var previous = await DevelopmentAsync(history.Id);
        Assert.Equal("10", Assert.Single(previous.PullRequests).ExternalId);
        Assert.Equal("abcd1234", Assert.Single(previous.Commits).ExternalId);
        Assert.Equal(initial, await StatusOfAsync(history.Id));
        await WebhooksAsync(task.Id, foreign.Id, history.Id, progress);
        await ActionsAsync(task.Id, initial, progress.Id, final);
        await StatusAsync(_owner.PutAsync($"/api/boards/{other.Id}/repositories/{_repository}", null), HttpStatusCode.OK);
        await SendHookAsync(Push, "mono", PushBody("main", "ffff0000", "OTHER-1 mono"));
        Assert.Equal("ffff0000", Assert.Single((await DevelopmentAsync(foreign.Id)).Commits).ExternalId);
        await StatusAsync(_owner.DeleteAsync($"/api/git/repositories/{_repository}"), HttpStatusCode.NoContent);
        Assert.True(_host.HookDeleted);
        Assert.Equal(2, (await DevelopmentAsync(task.Id)).PullRequests.Count);
        await SendHookAsync(Push, "disabled", new { }, HttpStatusCode.NotFound);
        await StatusAsync(_owner.DeleteAsync($"/api/git/connections/{connection}"), HttpStatusCode.NoContent);
        Assert.DoesNotContain((await _owner.GetFromJsonAsync<GitHostConnectionResponse[]>("/api/git/connections"))!, c => c.Id == connection);
    }

    private async Task<Guid> ConnectAsync(GitProvider provider, GitAuthenticationKind kind)
    {
        const string connections = "/api/git/connections";
        const string repos = "/api/git/repositories";
        using var key = RSA.Create(2048);
        var token = _host.App ? key.ExportPkcs8PrivateKeyPem() : IsolatedGitHost.Token;
        var request = new CreateGitHostConnectionRequest(provider, "Demo", token,
            _host.GitLab ? "https://gitlab.com" : null, kind, _host.App ? 17 : null, _host.App ? 37 : null);
        var bad = await CreateAsync<GitHostConnectionResponse>(connections, request with { Name = "Ошибка", Token = "bad" });
        Assert.NotEmpty(bad.LastError!);
        var connection = await CreateAsync<GitHostConnectionResponse>(connections, request);
        Assert.Equal(_host.App ? "demo[bot]" : "developer", connection.CheckedLogin);
        Assert.Equal(kind, connection.AuthKind);
        var path = $"{connections}/{connection.Id}";
        await StatusAsync(_owner.PostAsync($"{path}/check", null), HttpStatusCode.OK);
        var available = (await _owner.GetFromJsonAsync<GitRemoteRepositoryResponse[]>($"{path}/available-repositories?q=demo101"))!;
        Assert.Equal("101", Assert.Single(available).ExternalId);
        var manual = await CreateAsync<GitRepositoryResponse>(repos, new AddGitRepositoryRequest(connection.Id, "102"));
        Assert.False(manual.WebhookCreated);
        Assert.EndsWith($"/hooks/git/{manual.Id}", manual.ManualWebhookUrl);
        Assert.NotEmpty(manual.ManualWebhookSecret!);
        var repo = await CreateAsync<GitRepositoryResponse>(repos, new AddGitRepositoryRequest(connection.Id, "101"));
        _repository = repo.Id;
        Assert.True(repo.IsActive && repo.WebhookCreated);
        Assert.Equal($"https://flow.example.com/hooks/git/{repo.Id}", _host.HookUrl);
        Assert.Null(repo.ManualWebhookSecret);
        var json = await _owner.GetStringAsync(connections);
        Assert.DoesNotContain(IsolatedGitHost.Token, json);
        Assert.DoesNotContain("BEGIN PRIVATE KEY", json);
        Assert.DoesNotContain(manual.ManualWebhookSecret!, json);
        Assert.DoesNotContain(_host.HookSecret!, json);
        await using var scope = _api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        var stored = await db.GitHostConnections.SingleAsync(c => c.Id == connection.Id);
        Assert.NotEmpty(stored.SecretProtected);
        Assert.DoesNotContain(token, stored.SecretProtected);
        var hook = await db.GitRepositories.SingleAsync(r => r.Id == repo.Id);
        Assert.DoesNotContain(_host.HookSecret!, hook.WebhookSecretProtected);
        Assert.Equal(_host.App ? 1 : 0, _host.Exchanges);
        return connection.Id;
    }

    private async Task HistoryAsync()
    {
        var path = $"/api/git/repositories/{_repository}/backfill";
        await StatusAsync(_owner.PostAsync(path, null), HttpStatusCode.Accepted);
        var job = Assert.Single(await JobsAsync());
        Assert.True(job.IsBackfill);
        Assert.Equal(GitIntegrationJobStatus.Pending, job.Status);
        _host.Throttle = true;
        var start = DateTime.UtcNow;
        await ProcessAsync(job.Id);
        job = Assert.Single(await JobsAsync());
        Assert.Equal(GitIntegrationJobStatus.Pending, job.Status);
        Assert.Equal(0, job.Attempts);
        Assert.InRange(job.NextAttemptAt!.Value, start.AddSeconds(88), DateTime.UtcNow.AddSeconds(92));

        // Ускоряем восемь неудачных попыток без ожидания между запусками воркера.
        for (var i = 0; i < 8; i++)
        {
            await using var scope = _api.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new GitIntegrationJobFailCommand(job.Id, "Отказ хостинга"));
        }
        var failed = Assert.Single((await _owner.GetFromJsonAsync<GitIntegrationJobResponse[]>(Deliveries + "?status=Failed"))!);
        Assert.Equal(8, failed.Attempts);
        Assert.Contains("Отказ", failed.LastError);
        var retry = $"/api/git/deliveries/{job.Id}/retry";
        await StatusAsync(_owner.PostAsync(retry, null), HttpStatusCode.OK);
        Assert.Equal(0, Assert.Single(await JobsAsync()).Attempts);
        await StatusAsync(_owner.PostAsync(retry, null), HttpStatusCode.BadRequest);
        _host.Throttle = false;
        await ProcessAsync(job.Id);
        Assert.Equal(GitIntegrationJobStatus.Done, Assert.Single(await JobsAsync()).Status);
    }

    private async Task WebhooksAsync(Guid task, Guid foreign, Guid history, StatusResponse progress)
    {
        var body = PushBody("PROJ-1-fix", "11111111", "PROJ-1 исправить");
        await SendHookAsync(Push, "invalid", body, HttpStatusCode.Unauthorized, invalid: true);
        await SendHookAsync(_host.GitLab ? "Issue Hook" : "issues", "ignored", new { }, ignored: true);
        await SendHookAsync(Push, "push", body);
        await SendHookAsync(Push, "push", body, HttpStatusCode.OK);
        var linked = await DevelopmentAsync(task);
        Assert.Equal("PROJ-1-fix", Assert.Single(linked.Branches).ExternalId);
        Assert.Equal(ApiFixture.BootstrapId, Assert.Single(linked.Commits).AuthorUserId);
        await SendHookAsync(Push, "force", PushBody("PROJ-1-fix", "22222222", "без кода"));
        Assert.Equal(2, (await DevelopmentAsync(task)).CommitCount);
        await SendHookAsync(Push, "other", PushBody("main", "33333333", "OTHER-1 #done NOPE-99"));
        Assert.Empty((await DevelopmentAsync(foreign)).Commits);
        await SendHookAsync(Push, "new", new { @ref = "refs/heads/PROJ-2-test", before = Zero, after = "123", commits = Array.Empty<object>() });
        Assert.Contains((await DevelopmentAsync(history)).Branches, b => b.ExternalId == "PROJ-2-test");
        await SendHookAsync(Push, "del", new { @ref = "refs/heads/PROJ-2-test", before = "123", after = Zero, deleted = true });
        Assert.Contains((await DevelopmentAsync(history)).Branches, b => b.State == GitDevelopmentLinkState.Closed);

        await SendHookAsync(Push, "unknown", PushBody("main", "44444444", "PROJ-2 #done", "other@example.test"));
        Assert.Contains((await DevelopmentAsync(history)).Commits, c => c.ExternalId == "44444444" && c.Note != null);
        await SendHookAsync(Push, "status", PushBody("main", "55555555", $"PROJ-2 #status \"{progress.Name.ToUpperInvariant()}\""));
        Assert.Equal(progress.Id, await StatusOfAsync(history));
        var feature = PushBody("PROJ-2-feature", "66666666", "PROJ-2 #comment Проверено");
        await SendHookAsync(Push, "feature-first", feature);
        await using var scope = _api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        Assert.False(await db.TaskComments.AnyAsync(c => c.TaskId == history));
        var smart = PushBody("main", "66666666", "PROJ-2 #comment Проверено");
        await SendHookAsync(Push, "comment", smart);
        Assert.Equal(1, await db.TaskComments.CountAsync(c => c.TaskId == history));
        await SendHookAsync(Push, "feature-repeat", feature);
        await SendHookAsync(Push, "repeat", smart);
        await SendHookAsync(Push, "done", PushBody("main", "77777777", "PROJ-2 #done"));
        var comment = await db.TaskComments.SingleAsync(c => c.TaskId == history);
        Assert.Equal("Проверено", comment.Body);
        var status = await StatusOfAsync(history);
        Assert.True(await db.Statuses.AnyAsync(s => s.IsFinal && s.Id == status));
    }

    private async Task ActionsAsync(Guid task, Guid initial, Guid progress, Guid final)
    {
        var path = $"/api/tasks/{task}/development";
        const string branch = "PROJ-1-fix";
        await StatusAsync(_owner.PostAsJsonAsync(path + "/branch", new CreateGitBranchRequest(_repository, "a..b")), HttpStatusCode.BadRequest);
        _host.RejectWrites = true;
        await StatusAsync(_owner.PostAsJsonAsync(path + "/branch", new CreateGitBranchRequest(_repository, branch)), HttpStatusCode.BadRequest);
        _host.RejectWrites = false;
        await StatusAsync(_owner.PostAsJsonAsync(path + "/branch", new CreateGitBranchRequest(_repository, branch)), HttpStatusCode.OK);
        await StatusAsync(_owner.PostAsJsonAsync(path + "/pull-request", new CreateGitPullRequestRequest(_repository, branch, Draft: true)), HttpStatusCode.OK);
        Assert.Equal(GitDevelopmentLinkState.Draft, Assert.Single((await DevelopmentAsync(task)).PullRequests).State);
        Assert.Equal(initial, await StatusOfAsync(task));
        await PullAsync(12, "open", "ready", body: _host.Description!);
        Assert.Equal(GitDevelopmentLinkState.Open, Assert.Single((await DevelopmentAsync(task)).PullRequests).State);
        Assert.Equal(progress, await StatusOfAsync(task));
        Assert.Equal(0, _host.Comments);
        await PullAsync(13, "open", "opened");
        await PullAsync(13, "closed", "closed");
        var outside = Assert.Single((await DevelopmentAsync(task)).PullRequests, p => p.ExternalId == "13");
        Assert.Equal(GitDevelopmentLinkState.Closed, outside.State);
        Assert.Equal("outside", outside.AuthorLogin);
        Assert.Null(outside.AuthorUserId);
        await PullAsync(13, "open", "reopened");
        await PullAsync(13, "merged", "staging", target: "staging");
        Assert.Equal(progress, await StatusOfAsync(task));
        Assert.Equal(1, _host.Comments);
        await PullAsync(12, "merged", "merged");
        await PullAsync(12, "merged", "merged", expected: HttpStatusCode.OK);
        var pr = Assert.Single((await DevelopmentAsync(task)).PullRequests, p => p.ExternalId == "12");
        Assert.Equal(GitDevelopmentLinkState.Merged, pr.State);
        Assert.Equal("main", pr.TargetBranch);
        Assert.Equal("outside", pr.AuthorLogin);
        // PR 12 создан из Flow. Вебхук без сопоставленного автора не стирает инициатора.
        Assert.Equal(ApiFixture.BootstrapId, pr.AuthorUserId);
        Assert.Equal(final, await StatusOfAsync(task));
        await using var scope = _api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        var log = await db.TaskActivities.Where(a => a.TaskId == task && a.Source != null).ToListAsync();
        Assert.Equal(2, log.Count);
        Assert.All(log, a => Assert.EndsWith("/pull/12", a.SourceUrl));
    }

    private Task PullAsync(int number, string state, string delivery, string target = "main", string body = "", HttpStatusCode expected = HttpStatusCode.Accepted)
    {
        var pr = _host.Pull(number, $"PROJ-1 {delivery}", state, target: target, body: body);
        return _host.GitLab
            ? SendHookAsync("Merge Request Hook", delivery, new { user = new { username = "outside" }, object_attributes = pr }, expected)
            : SendHookAsync("pull_request", delivery, new { pull_request = pr }, expected);
    }

    private static object PushBody(string branch, string sha, string message, string email = "admin@flow.com") =>
        new { @ref = "refs/heads/" + branch, after = sha, forced = true, commits = new[] {
            new { id = sha, message, author = new { email, name = "Test" }, timestamp = DateTime.UtcNow } } };

    private async Task SendHookAsync(string eventName, string delivery, object payload, HttpStatusCode expected = HttpStatusCode.Accepted,
        bool invalid = false, bool ignored = false)
    {
        using var client = _api.CreateClient();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/hooks/git/{_repository}") { Content = new ByteArrayContent(bytes) };
        var secret = invalid ? "wrong" : _host.HookSecret!;
        if (_host.GitLab)
        {
            request.Headers.Add("X-Gitlab-Event", eventName);
            request.Headers.Add("X-Gitlab-Event-UUID", delivery);
            request.Headers.Add("X-Gitlab-Token", secret);
        }
        else
        {
            request.Headers.Add("X-GitHub-Event", eventName);
            request.Headers.Add("X-GitHub-Delivery", delivery);
            request.Headers.Add("X-Hub-Signature-256", "sha256=" + GitSignatures.Sign(bytes, secret));
        }
        await StatusAsync(client.SendAsync(request), expected);
        if (expected != HttpStatusCode.Accepted)
            return;
        var job = Assert.Single(await JobsAsync(), j => j.DeliveryId == delivery);
        if (ignored)
            Assert.Equal(GitIntegrationJobStatus.Ignored, job.Status);
        else
        {
            Assert.Equal(GitIntegrationJobStatus.Pending, job.Status);
            await ProcessAsync(job.Id);
            Assert.Equal(GitIntegrationJobStatus.Done, Assert.Single(await JobsAsync(), j => j.Id == job.Id).Status);
        }
    }

    private async Task ProcessAsync(Guid id)
    {
        await using var scope = _api.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new GitIntegrationJobProcessCommand(id)));
    }

    private Task<TaskResponse> TaskAsync(BoardResponse board) =>
        CreateAsync<TaskResponse>($"/api/boards/{board.Id}/tasks", new CreateTaskRequest("Сверка", null, null));

    private async Task<GitIntegrationJobResponse[]> JobsAsync() =>
        (await _owner.GetFromJsonAsync<GitIntegrationJobResponse[]>(Deliveries))!;

    private async Task<TaskDevelopmentResponse> DevelopmentAsync(Guid task) =>
        (await _owner.GetFromJsonAsync<TaskDevelopmentResponse>($"/api/tasks/{task}/development"))!;

    private async Task<Guid> StatusOfAsync(Guid task) =>
        (await _owner.GetFromJsonAsync<TaskResponse>($"/api/tasks/{task}"))!.StatusId;

    private async Task<T> CreateAsync<T>(string path, object payload)
    {
        using var result = await _owner.PostAsJsonAsync(path, payload);
        result.EnsureSuccessStatusCode();
        return (await result.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task StatusAsync(Task<HttpResponseMessage> call, HttpStatusCode expected)
    {
        using var result = await call;
        Assert.Equal(expected, result.StatusCode);
    }
}
