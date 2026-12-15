using System.Text.Json;
using Flow.Application.Features.Ai;
using Flow.Shared.Contracts.Agents;
using Flow.Shared.Contracts.Ai;
using Xunit;

namespace Flow.Application.Tests.Features.Ai;

public sealed class SkillMatcherTests
{
    [Theory]
    [InlineData("Составь ТЗ", "spec")]
    [InlineData("Визуализируй схему в draw.io", "diagram")]
    [InlineData("Нужна декомпозиция эпика", "plan")]
    [InlineData("Напиши тест-кейсы", "test")]
    [InlineData("Подготовь требования и диаграмму", "diagram,spec")]
    [InlineData("Какие задачи назначены мне?", "")]
    public void Trigger_Requires_All_Words_Of_An_Alternative(string question, string expected) =>
        Assert.Equal(expected, string.Join(",", SkillMatcher.Match(question, SkillMatcher.Examples)));

    [Fact]
    public void Chat_Contract_Accepts_Named_And_Numeric_Mode()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var mode in new[] { "1", "\"Subscription\"" })
        {
            var json = $$"""{"boardId":"{{Guid.NewGuid()}}","message":"test","expectedMode":{{mode}}}""";
            Assert.Equal(AgentMode.Subscription, JsonSerializer.Deserialize<AiChatRequest>(json, options)!.ExpectedMode);
        }
    }
}
