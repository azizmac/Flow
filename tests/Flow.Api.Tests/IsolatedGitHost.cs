using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Flow.Shared.Contracts.GitIntegration;
using Xunit;

namespace Flow.Api.Tests;

/// <summary>Протоколы GitHub и GitLab в памяти. Сетевого обработчика нет, любой неизвестный запрос роняет тест.</summary>
internal sealed class IsolatedGitHost : HttpMessageHandler
{
    internal const string Token = "isolated-test-token";
    internal bool GitLab { get; set; }
    internal bool App { get; set; }
    internal int Exchanges { get; private set; }
    internal string? HookSecret { get; private set; }
    internal string? HookUrl { get; private set; }
    internal bool HookDeleted { get; private set; }
    internal bool Throttle { get; set; }
    internal bool RejectWrites { get; set; }
    internal int Comments { get; private set; }
    internal string? Description { get; private set; }

    internal object Pull(int number, string title, string state, bool draft = false, string target = "main", string body = "")
    {
        var url = $"https://git.example.test/team/demo/pull/{number}";
        var branch = number == 12 ? "PROJ-1-fix" : "feature";
        return GitLab
            ? new { iid = number, title, description = body, state = state == "open" ? "opened" : state, draft, url, web_url = url,
                author = new { username = "outside" }, source_branch = branch, target_branch = target, updated_at = DateTime.UtcNow }
            : new { number, title, body, state = state == "merged" ? "closed" : state, merged = state == "merged", draft,
                html_url = url, user = new { login = "outside" }, head = new { @ref = branch }, @base = new { @ref = target }, updated_at = DateTime.UtcNow };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Assert.Equal(GitLab ? "gitlab.com" : "api.github.com", uri.Host);
        var path = uri.AbsolutePath;
        if (GitLab)
        {
            Assert.StartsWith("/api/v4/", path);
            path = path["/api/v4".Length..];
        }

        if (App && path is "/app/installations/37/access_tokens" or "/app")
        {
            Assert.Equal(3, request.Headers.Authorization!.Parameter!.Split('.').Length);
            if (path == "/app")
                return Json(new { slug = "demo" });
            Assert.Equal(HttpMethod.Post, request.Method);
            Exchanges++;
            return Json(new { token = "installation", expires_at = DateTime.UtcNow.AddHours(1) });
        }

        var token = GitLab ? request.Headers.GetValues("PRIVATE-TOKEN").Single() : request.Headers.Authorization!.Parameter;
        if (token == "bad")
            return new(HttpStatusCode.Unauthorized);
        Assert.Equal(App ? "installation" : Token, token);

        object Repo(int id) => GitLab
            ? new { id, path_with_namespace = $"team/demo{id}", default_branch = "main", web_url = "https://git.example.test/team/demo" }
            : new { id, full_name = $"team/demo{id}", default_branch = "main", html_url = "https://git.example.test/team/demo" };
        var root = GitLab ? "/projects/101" : "/repos/team/demo101";
        var pulls = root + (GitLab ? "/merge_requests" : "/pulls");
        if (request.Method == HttpMethod.Get)
        {
            if (path == "/user")
                return Json(GitLab ? new { username = "developer" } : new { login = "developer" });
            if (path == (GitLab ? "/projects" : App ? "/installation/repositories" : "/user/repos"))
            {
                var repositories = new[] { Repo(101), Repo(102) };
                return Json(App ? new { repositories } : repositories);
            }
            if (path == (GitLab ? "/projects/101" : "/repositories/101"))
                return Json(Repo(101));
            if (path == (GitLab ? "/projects/102" : "/repositories/102"))
                return Json(Repo(102));
            if (path == root + "/git/ref/heads/main")
                return Json(new { @object = new { sha = "abc123" } });
            if (path == pulls)
            {
                Assert.Contains("per_page=100", uri.Query);
                if (Throttle)
                {
                    var blocked = new HttpResponseMessage(GitLab ? HttpStatusCode.TooManyRequests : HttpStatusCode.Forbidden);
                    blocked.Headers.Add("Retry-After", "90");
                    blocked.Headers.Add("X-RateLimit-Remaining", "0");
                    return blocked;
                }
                return Json(new[] { Pull(10, "PROJ-2 История", "open") });
            }
            if (path == root + (GitLab ? "/repository/commits" : "/commits"))
            {
                Assert.Contains("since=", uri.Query);
                Assert.Contains("=main", uri.Query);
                const string message = "PROJ-2 #done";
                return Json(GitLab
                    ? new[] { new { id = "abcd1234", message, author_email = "admin@flow.com", committed_date = DateTime.UtcNow } }
                    : new[] { new { sha = "abcd1234", commit = new { message, author = new { email = "admin@flow.com", date = DateTime.UtcNow } } } });
            }
        }
        if (request.Method == HttpMethod.Delete && path == root + "/hooks/32")
        {
            HookDeleted = true;
            return new(HttpStatusCode.NoContent);
        }
        if (request.Method != HttpMethod.Post)
            throw new InvalidOperationException($"Неожиданный запрос {request.Method} {path}");

        if (path == (GitLab ? "/projects/102/hooks" : "/repos/team/demo102/hooks") || RejectWrites)
            return new(HttpStatusCode.Forbidden);

        if (path == root + (GitLab ? "/repository/branches" : "/git/refs"))
        {
            var reference = GitLab ? uri.Query : await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("PROJ-1-fix", reference);
            return Json(new { });
        }

        var data = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        if (path == root + "/hooks")
        {
            var config = GitLab ? data : data.GetProperty("config");
            HookSecret = config.GetProperty(GitLab ? "token" : "secret").GetString();
            HookUrl = config.GetProperty("url").GetString();
            return Json(new { id = 32 });
        }
        if (path == pulls)
        {
            var title = data.GetProperty("title").GetString()!;
            Assert.StartsWith(GitLab ? "Draft: PROJ-1" : "PROJ-1", title);
            if (!GitLab)
                Assert.True(data.GetProperty("draft").GetBoolean());
            Description = data.GetProperty(GitLab ? "description" : "body").GetString()!;
            Assert.Contains("https://flow.example.com/tasks/PROJ-1", Description);
            return Json(Pull(12, title, "open", draft: true, body: Description));
        }
        if (path == root + (GitLab ? "/merge_requests/13/notes" : "/issues/13/comments"))
        {
            Assert.Contains("https://flow.example.com/tasks/PROJ-1", data.GetProperty("body").GetString());
            Comments++;
            return Json(new { });
        }
        throw new InvalidOperationException($"Неожиданный запрос {request.Method} {path}");
    }

    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
}
