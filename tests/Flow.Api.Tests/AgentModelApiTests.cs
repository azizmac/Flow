using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Flow.Domain.Entities.GitIntegration;
using Flow.Infrastructure.Persistence;
using Flow.Infrastructure.OpenCode;
using Flow.Shared.Contracts.Agents;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Board = Flow.Domain.Entities.Board;

namespace Flow.Api.Tests;

[Collection(ApiCollection.Name)]
public sealed class AgentModelApiTests(ApiFixture api)
{
    [Fact]
    public void Legacy_Cloud_Provider_Is_Never_Advertised_As_Local()
    {
        var options = new OpenCodeOptions { ProviderId = "cloud", ModelId = "model" };
        Assert.Null(options.LocalModel);
        options.CustomLocalProvider = "office";
        Assert.Equal("office/model", options.LocalModel);
        options.SubscriptionProviderId = "cloud";
        Assert.Null(options.SubscriptionModel);
        options.SubscriptionModelId = "other";
        Assert.Equal("cloud/other", options.SubscriptionModel);
        options.Enabled = false;
        Assert.Null(options.LocalModel);
        Assert.Null(options.SubscriptionModel);
    }

    [Fact]
    public async Task Settings_Reject_Missing_Mode_And_Unconfigured_Subscription()
    {
        using var owner = api.CreateClientAs();
        var board = Board.Create("Local only", "OCLOC");
        await using var scope = api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        db.Boards.Add(board);
        await db.SaveChangesAsync();

        var path = Settings(board.Id);
        using var missing = await owner.PutAsJsonAsync(path, new { });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var unavailable = await owner.PutAsJsonAsync(path, new UpdateAgentSettingsRequest(AgentMode.Subscription));
        Assert.Equal(HttpStatusCode.BadRequest, unavailable.StatusCode);
        var settings = await owner.GetFromJsonAsync<AgentSettingsResponse>(path);
        Assert.Equal(AgentMode.Local, settings!.Mode);
        Assert.Null(settings.SubscriptionModel);
    }

    [Fact]
    public async Task Shared_Repository_Uses_Explicit_Project_And_Rejects_Stale_Or_Ambiguous_Requests()
    {
        var workspaces = Directory.CreateTempSubdirectory("flow-agent-");
        try
        {
            var server = new OpenCodeServer();
            await using var factory = api.Factory.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Repositories:WorkspaceRoot", workspaces.FullName);
                builder.UseSetting("Repositories:AgentWorkspaceRoot", "/workspaces");
                builder.UseSetting("OpenCode:CustomLocalProvider", "local");
                builder.UseSetting("OpenCode:ModelId", "small");
                builder.UseSetting("OpenCode:SubscriptionProviderId", "cloud");
                builder.UseSetting("OpenCode:SubscriptionModelId", "large");
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient("flow-opencode").ConfigurePrimaryHttpMessageHandler(() => server));
            });
            using var owner = factory.CreateClient();
            owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", ApiFixture.CreateToken(ApiFixture.BootstrapId));
            var first = Board.Create("Internal", "OCINT");
            var second = Board.Create("Partner", "OCPART");
            var unrelated = Board.Create("Other", "OCOTHER");
            var reader = Flow.Domain.Entities.User.Create("oc.reader", "oc.reader@example.com", "Test", "Reader");
            reader.MarkActive();
            var host = GitHostConnection.Create(GitProvider.GitHub, "Test agent", null, "fake", ApiFixture.BootstrapId);
            var repository = GitRepository.Create(host.Id, "123", "test/code", "https://example.org/test/code", "main", "fake");
            repository.CompleteSync(new string('a', 40));
            var checkout = workspaces.CreateSubdirectory(Path.Combine(repository.Id.ToString("N"), repository.LastSyncedCommit!));
            await File.WriteAllTextAsync(Path.Combine(checkout.FullName, "README.md"), "public");
            await File.WriteAllTextAsync(Path.Combine(checkout.FullName, ".env"), "excluded");
            await File.WriteAllTextAsync(Path.Combine(checkout.FullName, "other.txt"), "excluded unrelated text");
            var otherRepo = GitRepository.Create(host.Id, "124", "test/private", "https://example.org/test/private", "main", "fake");
            otherRepo.CompleteSync(new string('b', 40));
            var other = workspaces.CreateSubdirectory(Path.Combine(otherRepo.Id.ToString("N"), otherRepo.LastSyncedCommit!));
            var privateFile = Path.Combine(other.FullName, "README.md");
            await File.WriteAllTextAsync(privateFile, "excluded Question Task Requirements");
            if (!OperatingSystem.IsWindows())
                File.CreateSymbolicLink(Path.Combine(checkout.FullName, "Question.md"), privateFile);
            await using (var scope = api.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
                db.AddRange(first, second, unrelated, reader, host, repository, otherRepo,
                    GitRepositoryBoard.Create(otherRepo.Id, unrelated.Id, ApiFixture.BootstrapId),
                    GitRepositoryBoard.Create(repository.Id, first.Id, ApiFixture.BootstrapId),
                    GitRepositoryBoard.Create(repository.Id, second.Id, ApiFixture.BootstrapId));
                await db.SaveChangesAsync();
            }

            var settingsPath = Settings(second.Id);
            using var update = await owner.PutAsJsonAsync(settingsPath, new UpdateAgentSettingsRequest(AgentMode.Subscription));
            update.EnsureSuccessStatusCode();
            var saved = await owner.GetFromJsonAsync<AgentSettingsResponse>(settingsPath);
            Assert.Equal(new AgentSettingsResponse(AgentMode.Subscription, "local/small", "cloud/large", true), saved);

            var ask = new AgentTestRequest("Question", repository.Id);
            var subscribed = ask with { BoardId = second.Id, ExpectedMode = AgentMode.Subscription };
            using var member = factory.CreateClient();
            member.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFixture.CreateToken(reader.Id));
            using var forbidden = await member.PostAsJsonAsync("/api/agents/test", subscribed);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var forbiddenLocal = await member.PostAsJsonAsync("/api/agents/test", ask with { BoardId = first.Id });
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenLocal.StatusCode);
            using var forbiddenDraft = await member.PostAsJsonAsync("/api/agents/task-requirements",
                new TaskRequirementsRequest(first.Id, "Task", "Requirements"));
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenDraft.StatusCode);
            using var wrongRepo = await owner.PostAsJsonAsync("/api/agents/test",
                subscribed with { RepositoryId = otherRepo.Id });
            Assert.Equal(HttpStatusCode.BadRequest, wrongRepo.StatusCode);
            foreach (var invalid in new[]
            {
                ask, ask with { BoardId = unrelated.Id }, ask with { BoardId = second.Id },
                ask with { BoardId = second.Id, ExpectedMode = AgentMode.Local },
                ask with { BoardId = first.Id, ExpectedMode = AgentMode.Subscription }
            })
            {
                using var result = await owner.PostAsJsonAsync("/api/agents/test", invalid);
                Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            }
            var draft = new TaskRequirementsRequest(second.Id, "Task", "Requirements");
            using var stale = await owner.PostAsJsonAsync("/api/agents/task-requirements", draft);
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
            Assert.Empty(server.Models);

            using var local = await owner.PostAsJsonAsync("/api/agents/test", ask with { BoardId = first.Id });
            local.EnsureSuccessStatusCode();
            using var cloud = await owner.PostAsJsonAsync("/api/agents/test", subscribed);
            cloud.EnsureSuccessStatusCode();
            using var review = await owner.PostAsJsonAsync("/api/agents/task-requirements",
                draft with { ExpectedMode = AgentMode.Subscription });
            review.EnsureSuccessStatusCode();
            Assert.Equal(["local/small", "cloud/large", "cloud/large"], server.Models);

            var snapshots = Path.Combine(workspaces.FullName, ".agent-analyses");
            Assert.Single(Directory.GetFiles(snapshots, "README.md", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(snapshots, ".env", SearchOption.AllDirectories));

            server.Reject = true;
            using var denied = await owner.PostAsJsonAsync("/api/agents/test", subscribed);
            Assert.Equal(HttpStatusCode.BadGateway, denied.StatusCode);
            Assert.DoesNotContain("private details", await denied.Content.ReadAsStringAsync());
            Assert.Equal(["local/small", "cloud/large", "cloud/large", "cloud/large"], server.Models);

            server.Reject = false;
            server.Empty = true;
            using var noAnswer = await owner.PostAsJsonAsync("/api/agents/test", subscribed);
            Assert.Equal(HttpStatusCode.BadGateway, noAnswer.StatusCode);
            using var noReview = await owner.PostAsJsonAsync("/api/agents/task-requirements",
                draft with { ExpectedMode = AgentMode.Subscription });
            Assert.Equal(HttpStatusCode.BadGateway, noReview.StatusCode);

            var grant = Flow.Domain.Entities.PermissionSet.Create("Run only", null, Flow.Domain.Entities.ProjectRole.Member,
                [Flow.Domain.Entities.ProjectPermission.RunAgent, Flow.Domain.Entities.ProjectPermission.CreateTask]);
            await using (var scope = api.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
                db.AddRange(grant, Flow.Domain.Entities.BoardMember.Create(first.Id, reader.Id, grant.BaseRole,
                    ApiFixture.BootstrapId, grant.Id));
                await db.SaveChangesAsync();
            }
            server.Empty = false;
            using var run = await member.PostAsJsonAsync("/api/agents/test", ask with { BoardId = first.Id });
            run.EnsureSuccessStatusCode();
            using var runReview = await member.PostAsJsonAsync("/api/agents/task-requirements", draft with { BoardId = first.Id });
            runReview.EnsureSuccessStatusCode();
            using var change = await member.PutAsJsonAsync(Settings(first.Id), new UpdateAgentSettingsRequest(AgentMode.Subscription));
            Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
            using var otherBoard = await member.PostAsJsonAsync("/api/agents/test", subscribed);
            Assert.Equal(HttpStatusCode.Forbidden, otherBoard.StatusCode);

            using var forbiddenModels = await member.GetAsync($"/api/agents/boards/{first.Id}/models");
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenModels.StatusCode);
            using var forbiddenRunModels = await member.GetAsync($"/api/agents/boards/{second.Id}/run-models");
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenRunModels.StatusCode);
            Assert.Equal(0, server.CatalogReads);
            // Участник может запускать модель в первом проекте. Подписка второго ему недоступна.
            var localOnly = await member.GetFromJsonAsync<AgentModelCatalogResponse>($"/api/agents/boards/{first.Id}/run-models");
            Assert.Empty(localOnly!.Models);
            var cloudOnly = await owner.GetFromJsonAsync<AgentModelCatalogResponse>($"/api/agents/boards/{second.Id}/run-models");
            Assert.Equal("cloud/other", Assert.Single(cloudOnly!.Models).Model);
            var catalog = await owner.GetFromJsonAsync<AgentModelCatalogResponse>($"/api/agents/boards/{second.Id}/models");
            Assert.False(catalog!.IsFallback);
            var option = Assert.Single(catalog.Models);
            Assert.Equal("cloud/other", option.Model);
            Assert.Equal(["low", "high"], option.Variants);
            var selection = new UpdateAgentSettingsRequest(AgentMode.Subscription, option.Model, "high");
            using var selected = await owner.PutAsJsonAsync(settingsPath, selection);
            selected.EnsureSuccessStatusCode();
            using var unsupported = await owner.PutAsJsonAsync(settingsPath, selection with { Variant = "max" });
            Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
            Assert.Equal(saved! with { Model = "cloud/other", Variant = "high" },
                await owner.GetFromJsonAsync<AgentSettingsResponse>(settingsPath));
            Assert.Null((await owner.GetFromJsonAsync<AgentSettingsResponse>(Settings(first.Id)))!.Model);

            using var customTest = await owner.PostAsJsonAsync("/api/agents/test", subscribed);
            using var customReview = await owner.PostAsJsonAsync("/api/agents/task-requirements",
                draft with { ExpectedMode = AgentMode.Subscription });
            customTest.EnsureSuccessStatusCode();
            customReview.EnsureSuccessStatusCode();
            Assert.Equal(["cloud/other", "cloud/other"], server.Models.TakeLast(2));
            Assert.Equal(["high", "high"], server.Variants.TakeLast(2));
        }
        finally
        {
            workspaces.Delete(true);
        }
    }

    private static string Settings(Guid id) => $"/api/agents/boards/{id}/settings";

    private sealed class OpenCodeServer : HttpMessageHandler
    {
        public List<string> Models { get; } = [];
        public List<string?> Variants { get; } = [];
        public int CatalogReads { get; private set; }
        public bool Reject { get; set; }
        public bool Empty { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/model":
                    CatalogReads++;
                    var variants = new[] { new { id = "low" }, new { id = "high" } };
                    return new HttpResponseMessage { Content = JsonContent.Create(new { data = new[]
                    {
                        new { providerID = "cloud", id = "other", enabled = true, status = "active", variants },
                        new { providerID = "unconfigured", id = "other", enabled = true, status = "active", variants }
                    } }) };
                case "/api/session":
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                    var model = body.GetProperty("model");
                    Models.Add($"{model.GetProperty("providerID")}/{model.GetProperty("id")}");
                    Variants.Add(model.TryGetProperty("variant", out var variant) ? variant.GetString() : null);
                    Assert.Equal("plan", body.GetProperty("agent").GetString());
                    Assert.Equal("/workspaces", body.GetProperty("location").GetProperty("directory").GetString());
                    Assert.Equal(1, body.GetProperty("permissions").GetArrayLength());
                    Assert.Equal("deny", body.GetProperty("permissions")[0].GetProperty("effect").GetString());
                    return Reject
                        ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("private details") }
                        : new HttpResponseMessage { Content = JsonContent.Create(new { data = new
                            { id = "test", agent = "plan", model, permissions = body.GetProperty("permissions") } }) };
                case "/api/session/test/prompt":
                    var prompt = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                    var text = prompt.GetProperty("text").GetString()!;
                    Assert.Contains("README.md", text);
                    Assert.Contains("public", text);
                    Assert.DoesNotContain("excluded", text);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "/api/session/test/wait":
                case "/api/session/test/interrupt":
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "/api/session/test/message":
                    if (Empty)
                        return new HttpResponseMessage { Content = JsonContent.Create(new { data = Array.Empty<object>() }) };
                    var data = new[] { new { content = new[] { new { type = "text", text = "answer" } } } };
                    return new HttpResponseMessage { Content = JsonContent.Create(new { data }) };
                default:
                    throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }
    }
}
