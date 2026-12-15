using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Flow.Application.Abstractions;
using Flow.Domain.Entities;
using Flow.Infrastructure.OpenCode;
using Flow.Infrastructure.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Flow.Infrastructure.Tests;

public sealed class OpenCodeClientTests
{
    [Theory]
    [InlineData("model")]
    [InlineData("variant")]
    [InlineData("allow")]
    [InlineData("agent")]
    public async Task Mismatched_Session_Never_Receives_The_Prompt(string mismatch)
    {
        using var server = new Server { Mismatch = mismatch };
        await Assert.ThrowsAsync<HttpRequestException>(() => server.AskAsync(default));
        Assert.Equal(["/api/session"], server.Requests);
    }

    [Fact]
    public async Task Newer_V2_Without_Wait_Polls_Instead_Of_Replaying_The_Prompt()
    {
        using var server = new Server { Poll = true };
        var answer = await server.AskAsync(default);
        Assert.Equal("done", answer.Text);
        Assert.False(server.SentModel.TryGetProperty("variant", out _));
        Assert.Single(server.Requests, path => path.EndsWith("/prompt", StringComparison.Ordinal));
        Assert.Equal(2, server.Requests.Count(path => path == "/api/session/test"));
    }

    [Theory]
    [InlineData(AgentMode.Subscription, "openai", "gpt-6-astra", "high")]
    [InlineData(AgentMode.Subscription, "openai", "gpt-6-luna", "none")]
    [InlineData(AgentMode.Local, "lmstudio", "qwen/qwen3-30b-a3b:Q4", "low")]
    [InlineData(AgentMode.Local, "lmstudio", "qwen/qwen3-coder-30b", null)]
    public async Task Sends_Only_The_Chosen_Model_And_Optional_Variant(AgentMode mode, string provider, string id, string? variant)
    {
        using var server = new Server { Poll = true, EchoSelection = true };
        var result = await server.AskAsync(default, request: new("Test", mode, $"{provider}/{id}", variant));
        Assert.Equal("done", result.Text);
        Assert.Equal(provider, server.SentModel.GetProperty("providerID").GetString());
        Assert.Equal(id, server.SentModel.GetProperty("id").GetString());
        if (variant is null) Assert.False(server.SentModel.TryGetProperty("variant", out _));
        else Assert.Equal(variant, server.SentModel.GetProperty("variant").GetString());
    }

    [Fact]
    public async Task Older_Server_That_Ignores_Variant_Does_Not_Receive_Prompt()
    {
        using var server = new Server();
        await Assert.ThrowsAsync<HttpRequestException>(() => server.AskAsync(default,
            request: new("Test", AgentMode.Local, "lmstudio/qwen3.6-35b-a3b", "high")));
        Assert.Equal(["/api/session"], server.Requests);
    }

    [Theory]
    [InlineData(AgentMode.Local, "openai/gpt-6-astra")]
    [InlineData(AgentMode.Local, "lmstudio-alias/model")]
    [InlineData(AgentMode.Subscription, "lmstudio/offline")]
    [InlineData(AgentMode.Subscription, "OpenAI/gpt-6-astra")]
    public async Task Refuses_Provider_Changes_Before_Contacting_OpenCode(AgentMode mode, string model)
    {
        using var server = new Server();
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.AskAsync(default,
            request: new("private", mode, model)));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Server_Down_Returns_Actionable_Error_Without_Private_Data()
    {
        using var server = new Server { Offline = true };
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => server.AskAsync(default));
        Assert.Contains("opencode serve", exception.Message);
        Assert.DoesNotContain("private", exception.Message);
        Assert.Equal(["/api/session"], server.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupts_Only_The_Running_Session_On_Cancellation_Or_Timeout(bool cancelByCaller)
    {
        using var server = new Server();
        using var caller = new CancellationTokenSource();
        var answer = server.AskAsync(caller.Token, cancelByCaller ? 30 : 1);
        await server.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancelByCaller)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(() => answer);
        }
        Assert.Equal(["/api/session", "/api/session/test/prompt", "/api/session/test/wait",
            "/api/session/test/interrupt"], server.Requests);
    }

    private sealed class Server : HttpMessageHandler, IHttpClientFactory
    {
        public bool Offline { get; init; }
        public bool Poll { get; init; }
        public string? Mismatch { get; init; }
        public bool EchoSelection { get; init; }
        public JsonElement SentModel { get; private set; }
        public List<string> Requests { get; } = [];
        public TaskCompletionSource WaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<OpenCodeAnswer> AskAsync(CancellationToken token, int timeout = 30, FlowAgentRequest? request = null) =>
            new OpenCodeClient(this, new OpenCodeOptions
                {
                    TimeoutSeconds = timeout, SubscriptionProviderId = "openai", SubscriptionModelId = "default"
                },
                new RepositoryWorkspaceOptions(), NullLogger<OpenCodeClient>.Instance)
                .AskAsync(request ?? new FlowAgentRequest("Test", AgentMode.Local), token);

        public HttpClient CreateClient(string name) =>
            new(this, disposeHandler: false) { BaseAddress = new Uri("http://opencode.invalid/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            if (Offline) throw new HttpRequestException("private");
            static HttpResponseMessage Result(object data) => new() { Content = JsonContent.Create(new { data }) };
            if (path == "/api/session")
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                SentModel = body.GetProperty("model");
                object model = EchoSelection ? SentModel : new
                {
                    providerID = Mismatch == "model" ? "other" : "lmstudio", id = "qwen3.6-35b-a3b",
                    variant = Mismatch == "variant" ? "low" : null
                };
                return Result(new
                {
                    id = "test", agent = Mismatch == "agent" ? "build" : "plan",
                    model,
                    permissions = new[] { new { action = "*", resource = "*", effect = Mismatch == "allow" ? "allow" : "deny" } }
                });
            }
            if (path == "/api/session/test")
                return Result(new { id = "test", outcome = Requests.Count(r => r == path) == 1 ? null : "succeeded" });
            if (path == "/api/session/test/message")
                return Result(new[] { new { content = new[] { new { type = "text", text = "done" } } } });
            if (path.EndsWith("/wait", StringComparison.Ordinal))
            {
                if (Poll) return new HttpResponseMessage(HttpStatusCode.NotFound);
                WaitStarted.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
