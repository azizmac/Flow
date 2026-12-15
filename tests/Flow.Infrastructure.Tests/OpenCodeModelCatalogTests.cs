using System.Net;
using System.Text;
using System.Text.Json;
using Flow.Infrastructure.OpenCode;
using Flow.Infrastructure.Repositories;
using Flow.Shared.Contracts.Agents;
using Xunit;

namespace Flow.Infrastructure.Tests;

public sealed class OpenCodeModelCatalogTests
{
    [Fact]
    public async Task V2_Uses_Only_Enabled_Chat_Models_And_Their_Own_Variants_From_Configured_Providers()
    {
        using var server = new Server
        {
            Json = """
                {"location":{"directory":"private"},"data":[
                  {"providerID":"openai","id":"gpt-6-astra","modelID":"provider-alias","enabled":true,"type":"chat",
                   "status":"active","settings":{"private":true},"headers":{"private":"x"},
                   "variants":[{"id":"low"},{"id":"high","body":{"private":true}},{"id":"high"},{"id":"bad id"},null]},
                  {"providerID":"lmstudio","id":"qwen/30b:Q4","enabled":true,"status":"active","variants":[]},
                  {"providerID":"openai","id":"gpt-6-luna","enabled":true,"status":"active","variants":[{"id":"none"}]},
                  {"providerID":"openai","id":"gpt-6-astra","enabled":true,"status":"active","variants":[]},
                  {"providerID":"other","id":"unconfigured","enabled":true,"status":"active"},
                  {"providerID":"lmstudio","id":"disabled","enabled":false,"status":"active"},
                  {"providerID":"lmstudio","id":"deprecated","enabled":true,"status":"deprecated"},
                  {"providerID":"openai","id":"embed","type":"embedding","enabled":true,"status":"active"},
                  {"providerID":"openai","id":"bad id","enabled":true,"status":"active"},
                  {"providerID":"openai","id":"missing-enabled","status":"active"},null
                ]}
                """
        };
        var catalog = server.Catalog();
        var result = await catalog.GetAsync(default);
        Assert.False(result.IsFallback);
        Assert.Equal("/api/model?types=chat&location%5Bdirectory%5D=%2Fwork%20%26%20test", server.RequestUri!.PathAndQuery);
        Assert.Collection(result.Models,
            item =>
            {
                Assert.Equal(AgentMode.Local, item.Mode);
                Assert.Equal("lmstudio/qwen/30b:Q4", item.Model);
                Assert.Empty(item.Variants);
            },
            item =>
            {
                Assert.Equal(AgentMode.Subscription, item.Mode);
                Assert.Equal("openai/gpt-6-astra", item.Model);
                Assert.Equal(["low", "high"], item.Variants);
            },
            item => Assert.Equal(["none"], item.Variants));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(result));

        server.Json = """{"data":[]}""";
        var empty = await catalog.GetAsync(default);
        Assert.False(empty.IsFallback);
        Assert.Empty(empty.Models);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task Failure_Exposes_Only_Configured_Defaults_Without_Variants(HttpStatusCode status, string body)
    {
        using var server = new Server { Status = status, Json = body };
        var result = await server.Catalog().GetAsync(default);
        Assert.True(result.IsFallback);
        Assert.Equal(["lmstudio/local", "openai/default"], result.Models.Select(m => m.Model));
        Assert.All(result.Models, m => Assert.Empty(m.Variants));
    }

    [Fact]
    public async Task Oversized_Catalog_Falls_Back_Even_With_Valid_Json()
    {
        using var server = new Server { Json = """{"data":[]}""" + new string(' ', 4 * 1024 * 1024) };
        var result = await server.Catalog().GetAsync(default);
        Assert.True(result.IsFallback);
        Assert.Equal(["lmstudio/local", "openai/default"], result.Models.Select(m => m.Model));
    }

    [Fact]
    public async Task Disabled_Connection_Does_Not_Contact_Server()
    {
        using var server = new Server();
        var result = await server.Catalog(enabled: false).GetAsync(default);
        Assert.Empty(result.Models);
        Assert.Null(server.RequestUri);
    }

    [Fact]
    public async Task Cancellation_Propagates_While_Catalog_Timeout_Uses_Defaults()
    {
        using var server = new Server { Wait = true };
        using var caller = new CancellationTokenSource();
        var catalog = server.Catalog();
        var pending = catalog.GetAsync(caller.Token);
        await server.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var fallback = await catalog.GetAsync(default);
        Assert.True(fallback.IsFallback);
        Assert.Equal(2, fallback.Models.Count);
    }

    private sealed class Server : HttpMessageHandler, IHttpClientFactory
    {
        public Uri? RequestUri { get; private set; }
        public string Json { get; set; } = "{}";
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public bool Wait { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public OpenCodeModelCatalog Catalog(bool enabled = true) => new(this, new OpenCodeOptions
        {
            Enabled = enabled, ModelId = "local", SubscriptionProviderId = "openai",
            SubscriptionModelId = "default", TimeoutSeconds = 1
        }, new RepositoryWorkspaceOptions { AgentWorkspaceRoot = "/work & test" });

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OpenCodeClient.HttpClientName, name);
            return new(this, disposeHandler: false) { BaseAddress = new Uri("http://opencode.invalid/") };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            RequestUri = request.RequestUri;
            Started.TrySetResult();
            if (Wait) await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(Status) { Content = new StringContent(Json, Encoding.UTF8, "application/json") };
        }
    }
}
