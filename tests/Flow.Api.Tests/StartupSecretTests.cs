using Flow.Api.Bootstrap;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Flow.Api.Tests;

public sealed class StartupSecretTests
{
    [Theory]
    [InlineData("", "a-unique-agent-value")]
    [InlineData("admin", "a-unique-agent-value")]
    [InlineData("a-unique-bootstrap-value", "flow-opencode-local")]
    [InlineData("a-unique-bootstrap-value", "")]
    [InlineData("same-value-not-allowed", "same-value-not-allowed")]
    public void Invalid_production_credentials_are_rejected_without_leaking_values(string owner, string agent)
    {
        var error = Assert.Throws<InvalidOperationException>(() => StartupSecrets.Validate(Config(owner, agent)));
        foreach (var value in new[] { owner, agent }.Where(v => v.Length > 0))
            Assert.DoesNotContain(value, error.Message);
    }

    [Fact]
    public void Accepts_distinct_secrets_and_ignores_disabled_services()
    {
        StartupSecrets.Validate(Config("a-unique-bootstrap-value", "a-unique-agent-value"));
        var disabled = Config("", "");
        disabled["OpenCode:Enabled"] = "false";
        disabled["Bootstrap:Enabled"] = "false";
        StartupSecrets.Validate(disabled);
    }

    private static IConfiguration Config(string owner, string agent) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bootstrap:Password"] = owner,
            ["OpenCode:Password"] = agent
        }).Build();
}
