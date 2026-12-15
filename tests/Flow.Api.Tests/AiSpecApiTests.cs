using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Flow.Application.Abstractions;
using Flow.Domain.Entities;
using Flow.Domain.Entities.Ai;
using Flow.Domain.Entities.GitIntegration;
using Flow.Infrastructure.Persistence;
using Flow.Shared.Contracts.Ai;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AgentModelCatalogResponse = Flow.Shared.Contracts.Agents.AgentModelCatalogResponse;
using Expected = Flow.Shared.Contracts.Agents.AgentMode;

namespace Flow.Api.Tests;

[Collection(ApiCollection.Name)]
public sealed class AiSpecApiTests(ApiFixture api)
{
    private sealed class Model : IFlowAgentClient, IAgentModelCatalog
    {
        public List<FlowAgentRequest> Calls { get; } = [];
        public string? Override { get; set; }
        public Task<AgentModelCatalogResponse> GetAsync(CancellationToken token) =>
            Task.FromResult(new AgentModelCatalogResponse([
                new(Expected.Local, "local/small", ["low"]),
                new(Expected.Subscription, "cloud/large", ["low"]),
                new(Expected.Subscription, "cloud/selected", ["low", "high"])
            ], false));

        public Task<OpenCodeAnswer> AskAsync(FlowAgentRequest request, CancellationToken token)
        {
            Calls.Add(request);
            var text = Override ?? (request.Question switch
            {
                var s when s.StartsWith("Построй") => """
                    {"nodes":[{"id":"a","label":"Заявка"},{"id":"b","label":"Проверка"}],
                     "edges":[{"from":"a","to":"b","label":null},{"from":"b","to":"a","label":"Уточнить"}]}
                    """,
                var s when s.StartsWith("Разложи") => """
                    {"items":[
                      {"key":"parent","title":"Приём","description":"Доступен оператору","section":2,"type":1},
                      {"key":"child","title":"Проверка","description":"Уточнить адрес","section":2,"type":3,"parentKey":"parent"},
                      {"key":"other","title":"Доставка","description":"Рассчитать срок","section":2,"type":3}]}
                    """,
                _ => """
                    {"title":"Возврат","sections":[{"heading":"Сценарий","text":"Сохранить номер.","sources":[1]}],"remarks":["Как проверить адрес?"]}
                    """
            });
            return Task.FromResult(new OpenCodeAnswer("test", text));
        }
    }

    private WebApplicationFactory<Program> Server(Model model, string? root = null) =>
        api.Factory.WithWebHostBuilder(builder =>
        {
            if (root != null) builder.UseSetting("Repositories:WorkspaceRoot", root);
            builder.UseSetting("OpenCode:CustomLocalProvider", "local");
            builder.UseSetting("OpenCode:ModelId", "small");
            builder.UseSetting("OpenCode:SubscriptionProviderId", "cloud");
            builder.UseSetting("OpenCode:SubscriptionModelId", "large");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IFlowAgentClient>(model);
                services.AddSingleton<IAgentModelCatalog>(model);
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> server, Guid? actor = null)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", ApiFixture.CreateToken(actor ?? ApiFixture.BootstrapId));
        return client;
    }

    private async Task Change(Action<FlowDbContext> change)
    {
        await using var scope = api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private async Task<Board> Project(string key, Action<Board>? configure = null)
    {
        var board = Board.Create("Тест", key);
        var task = board.CreateTask("Возврат", "SOURCE-" + key, rank: "a0");
        configure?.Invoke(board);
        await Change(db => db.AddRange(board, task));
        return board;
    }

    private static async Task<T> Post<T>(HttpClient client, string path, object request)
    {
        using var response = await client.PostAsJsonAsync(path, request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private const string Specs = "/api/ai/specs";
    private static async Task<AiSpecResponse> Version(HttpClient client, Guid board, Guid? parent = null)
    {
        var draft = await Post<AiDraftResponse>(client, Specs, new AiDraftRequest(board, "Возврат", parent));
        return await Post<AiSpecResponse>(client, Specs + "/save", new AiSaveRequest(board, draft.DraftToken));
    }

    [Fact]
    public async Task Selection_Applies_To_Each_Spec_Action_And_Audit_Records_The_Effective_Model()
    {
        var model = new Model();
        await using var server = Server(model);
        using var client = Client(server);
        var profile = new AgentProfile(AgentMode.Subscription, "cloud/selected", "high");
        var board = (await Project("AISELECT", b => b.SetAgentProfile(profile))).Id;
        var ask = new AiDraftRequest(board, "Возврат", ExpectedMode: Expected.Subscription, Model: profile.Model);
        var draft = await Post<AiDraftResponse>(client, Specs, ask);
        var refined = await Post<AiDraftResponse>(client, Specs, ask with
        {
            Question = "Уточнить", DraftToken = draft.DraftToken, Model = "cloud/large", Variant = "low"
        });
        var saved = await Post<AiSpecResponse>(client, Specs + "/save", new AiSaveRequest(board, refined.DraftToken));
        var path = $"{Specs}/{saved.Id}";
        var plan = await Post<AiPlanResponse>(client, path + "/decompose",
            new AiPlanRequest(board, Expected.Subscription, Variant: "low"));
        var graph = await Post<AiDiagramResponse>(client, path + "/diagram",
            new AiDiagramRequest(board, Expected.Subscription, "cloud/large"));

        Assert.Equal(["a", "b"], graph.Nodes.Select(n => n.Id));
        Assert.Equal(new AiDiagramEdge("a", "b", null), graph.Edges[0]);
        Assert.Equal(new AiDiagramEdge("b", "a", "Уточнить"), graph.Edges[1]);
        Assert.Contains("Сохранить номер.", model.Calls.Last().Question);
        Assert.All(model.Calls, call => Assert.Equal(AgentMode.Subscription, call.Mode));
        Assert.Equal(["cloud/selected", "cloud/large", "cloud/selected", "cloud/large"], model.Calls.Select(c => c.Model));
        Assert.Equal([null, "low", "low", null], model.Calls.Select(c => c.Variant));
        await using var scope = api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        Assert.Equal(profile, (await db.Boards.SingleAsync(b => b.Id == board)).GetAgentProfile());
        Assert.Equal("cloud/large [low]", (await db.AiSpecs.SingleAsync(s => s.BoardId == board)).Model);
        var storedPlan = await db.AiPlans.SingleAsync(p => p.SpecId == saved.Id);
        Assert.Equal(plan.PlanId, storedPlan.Id);
        Assert.Equal("cloud/selected [low]", storedPlan.Model);
        Assert.Equal(AiPlanState.Reviewed, storedPlan.State);
        Assert.Single(await db.TaskItems.Where(t => t.BoardId == board).ToListAsync());
    }

    [Fact]
    public async Task Invalid_Model_Variant_Or_Mode_Is_Rejected_Before_Contacting_The_Agent()
    {
        var model = new Model();
        await using var server = Server(model);
        using var client = Client(server);
        var board = (await Project("AIREJECT")).Id;
        var saved = await Version(client, board);
        var path = $"{Specs}/{saved.Id}";
        var ask = new AiDraftRequest(board, "Возврат", Model: "cloud/large", Variant: "low");
        using var crossMode = await client.PostAsJsonAsync(Specs, ask);
        using var unknown = await client.PostAsJsonAsync(Specs, ask with { Model = "local/missing" });
        using var badPlan = await client.PostAsJsonAsync(path + "/decompose", new AiPlanRequest(board, Variant: "high"));
        using var badGraph = await client.PostAsJsonAsync(path + "/diagram",
            new AiDiagramRequest(board, Model: "local/small", Variant: "high"));
        using var stale = await client.PostAsJsonAsync(path + "/diagram", new AiDiagramRequest(board, Expected.Subscription));
        Assert.All(new[] { crossMode, unknown, badPlan, badGraph, stale }, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Single(model.Calls);
    }

    [Fact]
    public async Task Chat_Draft_And_Plan_Use_Project_Model_And_Changing_Variant_Invalidates_Draft()
    {
        var model = new Model();
        await using var server = Server(model);
        using var client = Client(server);
        var profile = new AgentProfile(AgentMode.Subscription, "cloud/selected", "high");
        var board = (await Project("AIMODEL", b => b.SetAgentProfile(profile))).Id;
        await Post<AiChatResponse>(client, "/api/ai/chat",
            new AiChatRequest(board, "Возврат", ExpectedMode: Expected.Subscription));
        var draft = await Post<AiDraftResponse>(client, Specs,
            new AiDraftRequest(board, "Возврат", ExpectedMode: Expected.Subscription));
        var saved = await Post<AiSpecResponse>(client, Specs + "/save", new AiSaveRequest(board, draft.DraftToken));
        await Post<AiPlanResponse>(client, $"{Specs}/{saved.Id}/decompose", new AiPlanRequest(board, Expected.Subscription));
        Assert.Equal(3, model.Calls.Count);
        Assert.All(model.Calls, call =>
        {
            Assert.Equal(profile.Model, call.Model);
            Assert.Equal(profile.Variant, call.Variant);
        });

        var pending = await Post<AiDraftResponse>(client, Specs,
            new AiDraftRequest(board, "Уточнить возврат", saved.Id, ExpectedMode: Expected.Subscription));
        await Change(db => db.Boards.Single(b => b.Id == board).SetAgentProfile(profile with { Variant = "low" }));
        using var stale = await client.PostAsJsonAsync(Specs + "/save", new AiSaveRequest(board, pending.DraftToken));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task Draft_Is_Private_And_Stateless_And_Refinement_Invalidates_Previous_Plan()
    {
        var model = new Model();
        await using var server = Server(model);
        using var client = Client(server);
        var board = (await Project("AIVER")).Id;
        var other = (await Project("AIOUT")).Id;
        var draft = await Post<AiDraftResponse>(client, Specs, new AiDraftRequest(board, "Возврат"));
        Assert.Single(draft.Sources);
        Assert.Contains("SOURCE-AIVER", model.Calls.Single().Question);
        Assert.DoesNotContain("SOURCE-AIOUT", model.Calls.Single().Question);
        Assert.Empty((await client.GetFromJsonAsync<AiSpecSummary[]>($"{Specs}?boardId={board}"))!);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync(Specs + "/save", new AiSaveRequest(board, draft.DraftToken + "x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync(Specs + "/save", new AiSaveRequest(other, draft.DraftToken))).StatusCode);
        for (var i = 1; i <= 3; i++)
        {
            draft = await Post<AiDraftResponse>(client, Specs, new AiDraftRequest(board, "Уточнить", DraftToken: draft.DraftToken));
            Assert.Equal(i, draft.Iteration);
            Assert.Contains("Сохранить номер", model.Calls.Last().Question);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Specs,
            new AiDraftRequest(board, "Ещё", DraftToken: draft.DraftToken))).StatusCode);

        var save = new AiSaveRequest(board, draft.DraftToken);
        var first = await Post<AiSpecResponse>(client, Specs + "/save", save);
        Assert.Equal(first.Id, (await Post<AiSpecResponse>(client, Specs + "/save", save)).Id);
        var plan = await Post<AiPlanResponse>(client, $"{Specs}/{first.Id}/decompose", new AiPlanRequest(board));
        var second = await Version(client, board, first.Id);
        Assert.Equal(2, second.Version);
        Assert.Equal(first.Id, second.ParentId);
        using var staleDiagram = await client.PostAsJsonAsync($"{Specs}/{first.Id}/diagram", new AiDiagramRequest(board));
        Assert.Equal(HttpStatusCode.Conflict, staleDiagram.StatusCode);
        Assert.Equal(first.Markdown, (await client.GetFromJsonAsync<AiSpecResponse>($"{Specs}/{first.Id}?boardId={board}"))!.Markdown);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{Specs}/{first.Id}/apply",
            new AiApplyRequest(board, 1, plan.PlanId, ["parent"], Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Specs}/{first.Id}?boardId={other}")).StatusCode);
    }

    [Fact]
    public async Task Confirm_Is_Atomic_And_Concurrent_Retries_Reuse_The_Receipt()
    {
        await using var server = Server(new Model());
        using var client = Client(server);
        var project = await Project("AICON", b => b.AddCustomField("reason", "Причина", CustomFieldType.Text,
            isRequired: true, taskTypeIds: [b.TaskTypes.Single(t => t.Kind == TaskTypeKind.Task).Id]));
        var board = project.Id;
        var spec = await Version(client, board);
        var path = $"{Specs}/{spec.Id}";
        var old = await Post<AiPlanResponse>(client, path + "/decompose", new AiPlanRequest(board));
        var plan = await Post<AiPlanResponse>(client, path + "/decompose", new AiPlanRequest(board));
        Assert.Contains("Причина", plan.Items[1].RequiredFields);
        var apply = new AiApplyRequest(board, 1, plan.PlanId, ["child", "parent"], Guid.NewGuid());
        var url = path + "/apply";
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, apply with { PlanId = old.PlanId })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, apply with { Selected = ["child"] })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, apply)).StatusCode);

        await using var scope = api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        Assert.Single(await db.TaskItems.Where(t => t.BoardId == board).ToListAsync());
        Assert.False(await db.AiPlanApplications.AnyAsync(a => a.BoardId == board));
        Assert.Equal(1, await db.Boards.Where(b => b.Id == board).Select(b => b.NextTaskNumber).SingleAsync());
        var values = new Dictionary<Guid, JsonElement?> { [project.CustomFields.Single().Id] = JsonSerializer.SerializeToElement("Сбой") };
        apply = apply with { Values = new Dictionary<string, AiPlanValues> { ["child"] = new(values) } };
        var results = await Task.WhenAll(Post<AiApplyResponse>(client, url, apply), Post<AiApplyResponse>(client, url, apply));
        Assert.Equal(results[0].Tasks.ToArray(), results[1].Tasks.ToArray());
        var tasks = await db.TaskItems.Where(t => t.BoardId == board).OrderBy(t => t.Rank).ToArrayAsync();
        Assert.Equal(3, tasks.Length);
        Assert.Equal("AICON-2", tasks[1].Code.Value);
        Assert.Equal(tasks[1].Id, tasks[2].ParentId);
        Assert.Contains($"/boards/{board}/specs/{spec.Id}#section-2", tasks[2].Description);
        Assert.Equal(3, await db.TaskActivities.CountAsync(a => a.TaskId == tasks[1].Id || a.TaskId == tasks[2].Id));
        Assert.Single(await db.AiPlanApplications.Where(a => a.BoardId == board).ToArrayAsync());
        Assert.Equal(AiPlanState.Applied, (await db.AiPlans.SingleAsync(p => p.Id == plan.PlanId)).State);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url,
            apply with { Selected = ["parent"], Values = null })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url,
            apply with { OperationId = Guid.NewGuid() })).StatusCode);
    }

    [Fact]
    public async Task Sources_Are_Revision_Checked_And_Local_Material_Never_Reaches_Subscription()
    {
        var model = new Model();
        var root = Directory.CreateTempSubdirectory("flow-specs-");
        try
        {
            await using var server = Server(model, root.FullName);
            using var client = Client(server);
            var board = (await Project("AISRC")).Id;
            var host = GitHostConnection.Create(GitProvider.GitHub, "QA", null, "fake", ApiFixture.BootstrapId);
            var repo = GitRepository.Create(host.Id, "1", "test/docs", "https://example.org/test/docs", "main", "fake");
            repo.CompleteSync(new string('f', 40));
            var checkout = root.CreateSubdirectory(Path.Combine(repo.Id.ToString("N"), repo.LastSyncedCommit!));
            await File.WriteAllTextAsync(Path.Combine(checkout.CreateSubdirectory("docs").FullName, "flow.md"),
                "# Возврат\nDOC-LOCAL");
            await File.WriteAllTextAsync(Path.Combine(checkout.FullName, "other.md"), "# Возврат\nEXCLUDED");
            await Change(db => db.AddRange(host, repo, GitRepositoryBoard.Create(repo.Id, board, ApiFixture.BootstrapId)));
            var first = await Version(client, board);
            Assert.Contains("DOC-LOCAL", model.Calls.Single().Question);
            Assert.DoesNotContain("EXCLUDED", model.Calls.Single().Question);
            await Change(db => db.Boards.Single(b => b.Id == board).SetAgentMode(AgentMode.Subscription));
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Specs, new AiDraftRequest(board, "Возврат"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{Specs}/{first.Id}/decompose",
                new AiPlanRequest(board, Expected.Subscription))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{Specs}/{first.Id}/diagram",
                new AiDiagramRequest(board, Expected.Subscription, "cloud/large"))).StatusCode);
            Assert.Single(model.Calls);
            var request = new AiDraftRequest(board, "Возврат", ExpectedMode: Expected.Subscription);
            var draft = await Post<AiDraftResponse>(client, Specs, request);
            Assert.Equal(AgentMode.Subscription, model.Calls.Last().Mode);
            Assert.DoesNotContain("DOC-LOCAL", model.Calls.Last().Question);
            await Change(db => db.TaskItems.Single(t => t.BoardId == board).Rename("Другой заголовок"));
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Specs + "/save",
                new AiSaveRequest(board, draft.DraftToken))).StatusCode);
            await Change(db => db.Boards.Single(b => b.Id == board).SetVisibility(BoardVisibility.Private));
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Specs, request)).StatusCode);
            Assert.Equal(2, model.Calls.Count);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Revoke_CreateTask_Or_Project_Access_After_Review_Prevents_All_Writes()
    {
        await using var server = Server(new Model());
        var board = (await Project("AIPERM", b => b.SetVisibility(BoardVisibility.Private))).Id;
        var member = User.Create("ai.spec", "ai.spec@example.com", "QA", "Spec");
        member.MarkActive();
        var set = PermissionSet.Create("AI spec tests", null, ProjectRole.Member,
            [ProjectPermission.RunAgent, ProjectPermission.CreateTask]);
        await Change(db => db.AddRange(member, set,
            BoardMember.Create(board, member.Id, set.BaseRole, ApiFixture.BootstrapId, set.Id)));
        using var author = Client(server, member.Id);
        using var admin = Client(server);
        var spec = await Version(author, board);
        var path = $"{Specs}/{spec.Id}";
        var plan = await Post<AiPlanResponse>(author, path + "/decompose", new AiPlanRequest(board));
        var apply = new AiApplyRequest(board, 1, plan.PlanId, ["parent"], Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{path}?boardId={board}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync(path + "/apply", apply)).StatusCode);
        var diagram = new AiDiagramRequest(board);
        using var otherActor = await admin.PostAsJsonAsync(path + "/diagram", diagram);
        Assert.Equal(HttpStatusCode.NotFound, otherActor.StatusCode);
        await Change(db => db.PermissionSets.Single(s => s.Id == set.Id)
            .Update(set.Name, null, [ProjectPermission.RunAgent]));
        await Post<AiDiagramResponse>(author, path + "/diagram", diagram);
        Assert.Equal(HttpStatusCode.Forbidden, (await author.PostAsJsonAsync(path + "/apply", apply)).StatusCode);
        await Change(db => db.BoardMembers.Remove(db.BoardMembers.Single(m => m.BoardId == board)));
        using var revoked = await author.PostAsJsonAsync(path + "/diagram", diagram);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await author.PostAsJsonAsync(path + "/apply", apply)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await author.GetAsync($"{path}?boardId={board}")).StatusCode);
        await using var scope = api.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowDbContext>();
        Assert.Single(await db.TaskItems.Where(t => t.BoardId == board).ToListAsync());
        Assert.False(await db.AiPlanApplications.AnyAsync(a => a.BoardId == board));
    }

    [Fact]
    public async Task Diagram_Rejects_Invalid_Keys_References_Duplicates_Labels_And_Oversized_Graphs()
    {
        var model = new Model();
        await using var server = Server(model);
        using var client = Client(server);
        var board = (await Project("AIGRAPH")).Id;
        var saved = await Version(client, board);
        var a = new AiDiagramNode("a", "Старт");
        var b = new AiDiagramNode("b", "Финиш");
        var edge = new AiDiagramEdge("a", "b", null);
        var nodes = Enumerable.Range(1, 13).Select(i => new AiDiagramNode($"n{i}", "Шаг")).ToArray();
        var edges = nodes.Take(5).SelectMany(n => nodes.Take(5).Select(m => new AiDiagramEdge(n.Id, m.Id, null)));
        foreach (var invalid in new AiDiagramResponse[]
        {
            new([a], [edge with { To = "a" }]), new([a, b], []), new([a, b, a], [edge]),
            new([a, b, new("bad id", "Шаг")], [edge]), new([a, b], [edge, edge]),
            new([a, b], [edge with { To = "missing" }]),
            new([a, b with { Label = "<script>" }], [edge]),
            new([a, b], [edge with { Label = new string('x', 49) }]),
            new([a, b, .. nodes], [edge]), new(nodes.Take(5).ToArray(), edges.Take(21).ToArray())
        })
        {
            model.Override = JsonSerializer.Serialize(invalid);
            using var result = await client.PostAsJsonAsync($"{Specs}/{saved.Id}/diagram", new AiDiagramRequest(board));
            Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        }
    }

    [Fact]
    public async Task Model_Text_Cannot_Add_Extra_Section_Anchors()
    {
        var model = new Model
        {
            Override = """{"title":"Заказ","sections":[{"heading":"Сроки","text":"### Не заголовок","sources":[1]}],"remarks":[]}"""
        };
        await using var server = Server(model);
        using var client = Client(server);
        var board = (await Project("AIMARK")).Id;
        var draft = await Post<AiDraftResponse>(client, Specs, new AiDraftRequest(board, "Возврат"));
        var html = Flow.Client.Markdown.FlowMarkdown.ToHtml(draft.Markdown, forAgentResponse: true, specSections: true);
        Assert.Contains("section-2", html);
        Assert.Contains("Не заголовок", html);
        Assert.DoesNotContain("section-3", html);
    }

    [Fact]
    public async Task Unknown_References_And_Invalid_Plan_Items_Cannot_Be_Persisted()
    {
        var model = new Model();
        await using var server = Server(model);
        using var client = Client(server);
        var board = (await Project("AIBAD")).Id;
        var spec = await Version(client, board);
        model.Override = """{"title":"Test","sections":[{"heading":"X","text":"Y","sources":[42]}],"remarks":[]}""";
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync(Specs, new AiDraftRequest(board, "Возврат"))).StatusCode);
        model.Override = """{"items":[{"key":"x","title":"Y","description":"Z","section":2,"type":3,"parentKey":"x"}]}""";
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync($"{Specs}/{spec.Id}/decompose", new AiPlanRequest(board))).StatusCode);
        await using var scope = api.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<FlowDbContext>().AiPlans.AnyAsync(p => p.SpecId == spec.Id));
    }
}
