using Flow.Client.Markdown;
using Xunit;

namespace Flow.Api.Tests;

public sealed class SpecMarkupTests
{
    [Fact]
    public void Task_links_count_the_title_and_section_headings_only()
    {
        const string text = "# Заказ\n\n## Приём\n\n    # Пример\n\n## Проверка";
        var html = FlowMarkdown.ToHtml(text, forAgentResponse: true, specSections: true);

        Assert.Contains("<h1 id=\"section-1\" tabindex=\"-1\">Заказ</h1>", html);
        Assert.Contains("<h2 id=\"section-2\" tabindex=\"-1\">Приём</h2>", html);
        Assert.Contains("<h2 id=\"section-3\" tabindex=\"-1\">Проверка</h2>", html);
        Assert.DoesNotContain("section-4", html);
        Assert.DoesNotContain("section-", FlowMarkdown.ToHtml(text, forAgentResponse: true));
    }

    [Fact]
    public void Agent_sections_do_not_enable_html_images_or_custom_anchors()
    {
        const string text = "# ТЗ {#spoof}\n\n<img src='data:,'>\n\n![вложение](https://example.invalid/a)";
        var html = FlowMarkdown.ToHtml(text, forAgentResponse: true, specSections: true);

        Assert.Contains("id=\"section-1\"", html);
        Assert.DoesNotContain("id=\"spoof\"", html);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("https://example.invalid", html);
    }
}
